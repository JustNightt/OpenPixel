using System;
using System.Net;
using System.Net.Http;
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
                AutomaticDecompression = DecompressionMethods.All
            })
            { Timeout = timeout };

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
