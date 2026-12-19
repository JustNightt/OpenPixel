using System;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    // HTTP for flaky Wi-Fi: a short connect timeout so a dead link fails fast
    // instead of eating the whole request timeout, pooled connections recycled
    // so DNS is re-resolved after the network changes, and a few retries with
    // backoff for drops, timeouts and 5xx answers.
    internal static class ResilientHttp
    {
        public static HttpClient Create(TimeSpan timeout) =>
            new(new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(8),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                AutomaticDecompression = DecompressionMethods.All,
                ConnectCallback = ConnectIPv4FirstAsync
            })
            { Timeout = timeout };

        // .NET tries addresses in DNS order, which puts IPv6 first. On networks that hand out
        // IPv6 (or NAT64) addresses with no working IPv6 route, every connect then pays for a
        // failed IPv6 attempt. Try IPv4 first, each address with its own short timeout, and
        // fall back to IPv6 so IPv6-only networks still work.
        private static async ValueTask<System.IO.Stream> ConnectIPv4FirstAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
        {
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
            var ordered = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Concat(addrs.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6))
                .ToArray();
            Exception last = null;
            foreach (IPAddress addr in ordered)
            {
                var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    using var perAddr = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perAddr.CancelAfter(TimeSpan.FromSeconds(4));
                    await socket.ConnectAsync(new IPEndPoint(addr, ctx.DnsEndPoint.Port), perAddr.Token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    socket.Dispose();
                    last = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw new HttpRequestException($"Could not connect to {ctx.DnsEndPoint.Host}.", last);
        }

        // buildRequest runs once per attempt because a request cannot be sent twice.
        public static async Task<HttpResponseMessage> SendAsync(HttpClient http, Func<HttpRequestMessage> buildRequest, int attempts = 3)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using HttpRequestMessage request = buildRequest();
                    HttpResponseMessage response = await http.SendAsync(request).ConfigureAwait(false);
                    if (attempt >= attempts || !IsTransientStatus(response.StatusCode)) return response;
                    response.Dispose();
                }
                catch (Exception ex) when (attempt < attempts && IsTransient(ex)) { }
                await Task.Delay(attempt * 1500 + Random.Shared.Next(500)).ConfigureAwait(false);
            }
        }

        // No caller passes a cancellation token, so a cancelled task here is the HttpClient timeout.
        public static bool IsTransient(Exception ex) => ex is HttpRequestException || ex is TaskCanceledException;

        private static bool IsTransientStatus(HttpStatusCode code) =>
            code == HttpStatusCode.RequestTimeout || (int)code >= 500;

        public static string Describe(Exception ex, string service) => ex switch
        {
            TaskCanceledException => service + " did not answer in time. The connection looks slow; retrying shortly.",
            HttpRequestException => "Can't reach " + service + " right now. Check your internet; retrying shortly.",
            _ => ex.Message
        };
    }
}
