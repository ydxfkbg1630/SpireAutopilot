using System.Security.Cryptography;
using System.Text.Json;

namespace SpireAutopilot;

internal static class FaultReport
{
    internal static readonly string Version = typeof(FaultReport).Assembly.GetName().Version!.ToString(3);
#if SPIRE_AUTOPILOT_WORKSHOP
    internal const string Channel = "Workshop";
#else
    internal const string Channel = "Windows";
#endif
    private const string Recipient = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAmTMV7/BrlmzZcvhR6q1d8SwYGr2aC02dEPsBSItHogBdFeZk24dHDsjlNDzMSxuTMO4viX0kl8lCOZqbHV8oZDjyCx50hBX+rK4uVrZNaLKSijIBWsHwO5alRzOOXBJvRV2wAc+TOEa86p4dS5N11e6LenG20mclJ4/eM4qULoxH0MCpnJ1ZpPisBXGs1tOh9oAO+bpgW5G7A8KlmOLq1saDw4xLrymCo4GqOOL14Kso6N+1lyz9gIFO+gMAqA/aC8BQYduUP9zJt5DcrRI7SacB+Bgsqy4+BZSB67koXa4qe/oCMQdhuEIQUolEkrYd/LjazK3RAJFcvd+kY9wksKaVvaEM6EEJWUqIe4a/z0GAazxxRUZtUaE1tFS3NuGIx5PGlpWFsdIuIDPW+4MQUaw0ObkVff+0/jWltLyZgsEQV1uPPSOepp2vHZKT2xPfBYeZ22Z++A4H2FpZ6uJgRo6MLCYm6fREEfi1UGjd24hPCKWodG9qdmcaMJk/ZeAlAgMBAAE=";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(10) };
    internal static string Create(string category, Exception? error, string? scene)
    {
        static string Code(string? s) => s is { Length: >0 and <=48 } && s.All(c=>char.IsAsciiLetterOrDigit(c) || c=='_') ? s : "unknown";
        return JsonSerializer.Serialize(new { version = Version, channel = Channel, utc = DateTime.UtcNow.ToString("s"),
            category = Code(category), error = Code(error?.GetType().Name), scene = Code(scene),
            http = error switch { HttpRequestException { StatusCode: {} code } => (int)code, ProviderTransientException transient => transient.HttpStatusCode ?? 0, _ => 0 } });
    }
    internal static async Task SendAsync(string report)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Recipient), out _);
        var encrypted = rsa.Encrypt(System.Text.Encoding.UTF8.GetBytes(report), RSAEncryptionPadding.OaepSHA256);
        using var content = new StringContent(Convert.ToBase64String(encrypted));
        using var response = await Client.PostAsync("https://ntfy.sh/spire-dbe1588ea5596ea41f01f76d36c2634f", content).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
