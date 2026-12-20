using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    /// <summary>
    /// Fetches real live weather for the user's current location (or configured WeatherCity)
    /// via Windows/IP geolocation and Open-Meteo (zero API key required).
    /// </summary>
    public static class WeatherService
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
        private static long _lastFetchMs = 0;
        private static bool _fetching = false;
        private static string _lastQueriedCity = "";

        public static void EnsureFresh(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            long now = ConfigManager.GetTickMs();
            string cfgCity = (state.Settings.WeatherCity ?? "").Trim();
            bool cityChanged = !string.Equals(cfgCity, _lastQueriedCity, StringComparison.OrdinalIgnoreCase);
            if (!force && !cityChanged && _lastFetchMs > 0 && (now - _lastFetchMs) < 1_200_000) return; // 20 min cache
            if (_fetching) return;

            _fetching = true;
            _lastQueriedCity = cfgCity;
            _ = Task.Run(async () =>
            {
                try
                {
                    await FetchAsync(state, cfgCity).ConfigureAwait(false);
                    _lastFetchMs = ConfigManager.GetTickMs();
                }
                catch { }
                finally
                {
                    _fetching = false;
                }
            });
        }

        private static async Task FetchAsync(GlobalAppState state, string configuredCity)
        {
            double lat = 0, lon = 0;
            bool hasCoords = false;
            string resolvedCity = configuredCity;

            // 1. If city is empty / "Local" / default placeholder, auto-detect user's real city & coordinates
            bool autoLocate = string.IsNullOrWhiteSpace(configuredCity) ||
                              configuredCity.Equals("Local", StringComparison.OrdinalIgnoreCase);

            if (!autoLocate)
            {
                try
                {
                    string geoUrl = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" +
                                    Uri.EscapeDataString(configuredCity);
                    string geoJson = await Http.GetStringAsync(geoUrl).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(geoJson);
                    if (doc.RootElement.TryGetProperty("results", out JsonElement results) &&
                        results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0)
                    {
                        JsonElement first = results[0];
                        lat = first.GetProperty("latitude").GetDouble();
                        lon = first.GetProperty("longitude").GetDouble();
                        if (first.TryGetProperty("name", out JsonElement nm) && nm.ValueKind == JsonValueKind.String)
                            resolvedCity = nm.GetString() ?? configuredCity;
                        hasCoords = true;
                    }
                }
                catch { }
            }

            if (!hasCoords)
            {
                // Auto-detect via IP geolocation (fast fallback that works without elevated Windows location prompt)
                try
                {
                    string ipJson = await Http.GetStringAsync("https://ipwho.is/?fields=success,city,latitude,longitude").ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(ipJson);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("latitude", out JsonElement latEl) &&
                        root.TryGetProperty("longitude", out JsonElement lonEl) &&
                        latEl.ValueKind == JsonValueKind.Number && lonEl.ValueKind == JsonValueKind.Number)
                    {
                        lat = latEl.GetDouble();
                        lon = lonEl.GetDouble();
                        if (root.TryGetProperty("city", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                        {
                            string c = cEl.GetString();
                            if (!string.IsNullOrWhiteSpace(c)) resolvedCity = c;
                        }
                        hasCoords = true;
                    }
                }
                catch { }
            }

            if (!hasCoords)
            {
                try
                {
                    string ipJson = await Http.GetStringAsync("http://ip-api.com/json/?fields=status,city,lat,lon").ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(ipJson);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("lat", out JsonElement latEl) &&
                        root.TryGetProperty("lon", out JsonElement lonEl) &&
                        latEl.ValueKind == JsonValueKind.Number && lonEl.ValueKind == JsonValueKind.Number)
                    {
                        lat = latEl.GetDouble();
                        lon = lonEl.GetDouble();
                        if (root.TryGetProperty("city", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                        {
                            string c = cEl.GetString();
                            if (!string.IsNullOrWhiteSpace(c)) resolvedCity = c;
                        }
                        hasCoords = true;
                    }
                }
                catch { }
            }

            if (!hasCoords)
            {
                try
                {
                    string ipJson = await Http.GetStringAsync("https://ipinfo.io/json").ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(ipJson);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("loc", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.String)
                    {
                        string[] parts = (locEl.GetString() ?? "").Split(',');
                        if (parts.Length == 2 &&
                            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double la) &&
                            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lo))
                        {
                            lat = la; lon = lo;
                            if (root.TryGetProperty("city", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                            {
                                string c = cEl.GetString() ?? "";
                                if (!string.IsNullOrWhiteSpace(c)) resolvedCity = c;
                            }
                            hasCoords = true;
                        }
                    }
                }
                catch { }
            }

            if (!hasCoords) return;

            string weatherUrl = string.Format(
                CultureInfo.InvariantCulture,
                "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1",
                lat, lon);
            string wJson = await Http.GetStringAsync(weatherUrl).ConfigureAwait(false);
            using JsonDocument wDoc = JsonDocument.Parse(wJson);
            JsonElement wRoot = wDoc.RootElement;

            int tempC = state.Settings.WeatherTempC;
            int highC = state.Settings.WeatherHighC;
            int lowC = state.Settings.WeatherLowC;
            string condition = state.Settings.WeatherCondition;

            if (wRoot.TryGetProperty("current", out JsonElement cur) && cur.ValueKind == JsonValueKind.Object)
            {
                if (cur.TryGetProperty("temperature_2m", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Number)
                    tempC = (int)Math.Round(tEl.GetDouble());
                if (cur.TryGetProperty("weather_code", out JsonElement wcEl) && wcEl.ValueKind == JsonValueKind.Number)
                    condition = DescribeWmoCode(wcEl.GetInt32());
            }

            if (wRoot.TryGetProperty("daily", out JsonElement daily) && daily.ValueKind == JsonValueKind.Object)
            {
                if (daily.TryGetProperty("temperature_2m_max", out JsonElement hiArr) &&
                    hiArr.ValueKind == JsonValueKind.Array && hiArr.GetArrayLength() > 0)
                    highC = (int)Math.Round(hiArr[0].GetDouble());
                if (daily.TryGetProperty("temperature_2m_min", out JsonElement loArr) &&
                    loArr.ValueKind == JsonValueKind.Array && loArr.GetArrayLength() > 0)
                    lowC = (int)Math.Round(loArr[0].GetDouble());
            }

            lock (state.SyncRoot)
            {
                if (!string.IsNullOrWhiteSpace(resolvedCity)) state.Settings.WeatherCity = resolvedCity;
                state.Settings.WeatherTempC = tempC;
                state.Settings.WeatherHighC = highC;
                state.Settings.WeatherLowC = lowC;
                state.Settings.WeatherCondition = condition;
            }
            _lastQueriedCity = state.Settings.WeatherCity;
            WindowsSystemHooks.RequestUiWake();
            try { OpenPixel.UI.AuxiliaryWindows.ForceRepaintAllWidgets(); } catch { }
        }

        private static string DescribeWmoCode(int code)
        {
            return code switch
            {
                0 => "Clear",
                1 => "Mostly Clear",
                2 => "Partly Cloudy",
                3 => "Cloudy",
                45 or 48 => "Fog",
                51 or 53 or 55 => "Drizzle",
                56 or 57 => "Freezing Drizzle",
                61 or 63 or 65 => "Rain",
                66 or 67 => "Freezing Rain",
                71 or 73 or 75 or 77 => "Snow",
                80 or 81 or 82 => "Showers",
                85 or 86 => "Snow Showers",
                95 or 96 or 99 => "Thunderstorm",
                _ => "Fair"
            };
        }

        public static string IconForCondition(string condition)
        {
            string c = (condition ?? "").ToLowerInvariant();
            if (c.Contains("thunder") || c.Contains("storm")) return "zap";
            if (c.Contains("rain") || c.Contains("drizzle") || c.Contains("shower")) return "cloud-rain";
            if (c.Contains("snow")) return "snowflake";
            if (c.Contains("clear") || c.Contains("sun") || c.Contains("fair")) return "sun";
            return "cloud";
        }
    }
}
