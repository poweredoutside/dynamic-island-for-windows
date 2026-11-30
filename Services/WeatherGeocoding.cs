using System.Net.Http;
using System.Text.Json;

namespace DynamicIslandWin.Services;

internal static class WeatherGeocoding
{
    internal sealed record Location(string Name, double Latitude, double Longitude);

    internal static async Task<Location?> FindAsync(HttpClient http, string city, string language, CancellationToken cancellation)
    {
        // The provider may index the same place under different names for different languages.
        string queryLanguage = city.Any(c => c is >= '\u0400' and <= '\u052F') ? "ru" : "en";
        foreach (string candidate in new[] { language, queryLanguage, "en" }.Distinct())
        {
            string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language={candidate}&format=json";
            using var reply = JsonDocument.Parse(await http.GetStringAsync(url, cancellation).ConfigureAwait(false));
            if (!reply.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                continue;

            var place = results[0];
            return new(place.GetProperty("name").GetString() ?? city, place.GetProperty("latitude").GetDouble(),
                place.GetProperty("longitude").GetDouble());
        }
        return null;
    }
}
