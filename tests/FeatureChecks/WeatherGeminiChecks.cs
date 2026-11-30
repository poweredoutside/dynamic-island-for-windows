using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using DynamicIslandWin.Services;

internal static class WeatherGeminiChecks
{
    internal static async Task<int> RunAsync()
    {
        using var handler = new GeocodingResponses();
        using var client = new HttpClient(handler);
        var city = await WeatherGeocoding.FindAsync(client, "Великий Новгород", "en", CancellationToken.None);
        Require(city is { Name: "Великий Новгород", Latitude: 58.52131, Longitude: 31.27104 } &&
            handler.Languages.SequenceEqual(["en", "ru"]), "Cyrillic lookup retries in Russian after an English miss");
        handler.Languages.Clear();
        Require(await WeatherGeocoding.FindAsync(client, "Unknown", "en", CancellationToken.None) == null &&
            handler.Languages.SequenceEqual(["en"]), "A missing English name does not repeat the same request");

        string target = "OC Dynamic Island test/" + Guid.NewGuid().ToString("N");
        string path = Path.Combine(Path.GetTempPath(), "island-gemini-test-" + Guid.NewGuid().ToString("N"));
        var store = new GeminiKeyStore(target, path);
        const string sample = "test-gemini-key";
        try
        {
            File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(sample), null, DataProtectionScope.CurrentUser));
            Require(store.ReadSavedKey() == sample && !File.Exists(path), "A legacy key migrates into Credential Manager");
            Require(new GeminiKeyStore(target, path).ReadSavedKey() == sample, "The saved key survives a fresh store instance");
            store.WriteSavedKey(" updated-test-key ");
            Require(store.ReadSavedKey() == "updated-test-key", "Saving replaces the stored key");
            store.WriteSavedKey("");
            Require(store.ReadSavedKey() == null, "Explicit removal clears the persisted key");
        }
        finally { store.WriteSavedKey(""); }
        Console.WriteLine("PASS: weather language fallback and Gemini key migration, persistence, replacement and deletion.");
        return 0;
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class GeocodingResponses : HttpMessageHandler
    {
        internal List<string> Languages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            string language = query.Split('&').Single(part => part.StartsWith("language="))[9..];
            Languages.Add(language);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(language == "ru"
                    ? """{"results":[{"name":"Великий Новгород","latitude":58.52131,"longitude":31.27104}]}"""
                    : """{"generationtime_ms":0.1}""")
            });
        }
    }
}
