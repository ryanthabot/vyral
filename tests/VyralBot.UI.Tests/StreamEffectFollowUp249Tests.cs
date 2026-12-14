using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #249 — held follow-up from the PR #245 review: #216 sanitized the
/// Hue client's failure strings, but <see cref="WebhookLightsClient"/> and
/// <see cref="LightsServiceAdapter"/> still echoed raw exception text into
/// failure results that reach Discord replies, workflow errors and logs.
///
/// Webhook (same sanitization as Hue, #216): transport failures collapse to
/// a generic reason, a numeric HTTP status is kept, and a server-supplied
/// error description is preserved only after scrubbing. Adapter: an
/// unexpected throw is scrubbed the same way (credentials / URLs / paths /
/// control chars stripped) while benign text passes through unchanged.
/// </summary>
public class StreamEffectFollowUp249Tests
{
    private const string WebhookToken = "WEBHOOKSECRET99";
    private const string WebhookUrl =
        "https://user:s3cr3tpass@example.com:8443/lights?token=WEBHOOKSECRET99&apikey=WEBHOOKSECRET99#frag";

    // Control chars are built with (char) casts so this source file stays
    // plain text (a literal NUL in a string literal would not compile clean).
    private static readonly string ControlChars = new[] { (char)0, (char)1, (char)0x1F, (char)0x7F }
        .Aggregate("", (s, c) => s + c);

    // Credential-bearing transport message, shaped like what HttpClient
    // produces around a failing webhook request URI (token in the query,
    // user-info in the authority).
    private static readonly string SecretMessage =
        "An error occurred while sending the request to " + WebhookUrl + " " +
        "opening C:\\Users\\streamer\\AppData\\Roaming\\VyralBot\\profiles\\stream.db " +
        "with Bearer BEARERTOKEN123 password=hunter2" + ControlChars;

    private static void AssertNoSecretMaterial(string text)
    {
        Assert.DoesNotContain("s3cr3tpass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TOPSECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain(WebhookToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain("BEARERTOKEN123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", text, StringComparison.Ordinal);
        Assert.DoesNotContain("streamer", text, StringComparison.Ordinal);
        Assert.DoesNotContain("stream.db", text, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("://", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\\', text);
        Assert.DoesNotContain((char)0, text);
        Assert.DoesNotContain((char)1, text);
        Assert.DoesNotContain((char)0x1F, text);
        Assert.DoesNotContain((char)0x7F, text);
    }

    private static WebhookLightsClient WebhookClient(HttpMessageHandler handler) =>
        new(() => Task.FromResult((WebhookUrl, (string?)WebhookToken)), handler);

    private static HttpResponseMessage ErrorResponse(HttpStatusCode status, string body, string contentType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private static string ErrorJson(string description) =>
        JsonSerializer.Serialize(new { error = description });

    // ── webhook: transport failures collapse to the generic reason ───────

    [Fact]
    public async Task Webhook_Flash_TransportFailureWithSecretMaterial_RepliesSanitizedGeneric()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException(SecretMessage));
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Webhook light flash failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Webhook_SetPower_TransportFailureWithSecretMaterial_RepliesSanitizedGeneric()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException(SecretMessage));
        var client = WebhookClient(handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Webhook light switch failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Webhook_Flash_HttpStatusExceptionWithSecretMaterial_KeepsNumericOnly()
    {
        var handler = new RecordingHandler((_, _) =>
            throw new HttpRequestException(SecretMessage, null, HttpStatusCode.Unauthorized));
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Webhook light flash failed", result, StringComparison.Ordinal);
        Assert.Contains("401", result, StringComparison.Ordinal);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    // ── webhook: server-body descriptions preserved only scrubbed ────────

    [Fact]
    public async Task Webhook_Flash_NonSuccessBodyDescription_PreservedBenign()
    {
        var handler = new RecordingHandler((_, _) =>
            ErrorResponse(HttpStatusCode.InternalServerError, ErrorJson("device offline")));
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.Contains("device offline", result, StringComparison.Ordinal);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Webhook_SetPower_NonSuccessBodyWithSecrets_PreservedScrubbed()
    {
        var hostileDescription =
            "upstream failed https://user:s3cr3tpass@example.com/lights?token=TOPSECRET " +
            "C:\\Users\\streamer\\secret.db Bearer BEARERTOKEN123 password=hunter2 " +
            WebhookToken + ControlChars;
        var handler = new RecordingHandler((_, _) =>
            ErrorResponse(HttpStatusCode.BadGateway, ErrorJson(hostileDescription)));
        var client = WebhookClient(handler);

        var result = await client.SetPowerAsync(false);

        Assert.StartsWith("❌", result);
        Assert.Contains("Webhook light switch failed", result, StringComparison.Ordinal);
        Assert.Contains("502", result, StringComparison.Ordinal);
        // The benign part of the server's own description survives…
        Assert.Contains("upstream failed", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights off.", result, StringComparison.Ordinal);
        // …with every credential-bearing fragment stripped from it.
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Webhook_Flash_NonSuccessPlainTextBody_BenignPreserved()
    {
        var handler = new RecordingHandler((_, _) =>
            ErrorResponse(HttpStatusCode.ServiceUnavailable, "service unavailable, try again later", "text/plain"));
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("503", result, StringComparison.Ordinal);
        Assert.Contains("service unavailable", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Webhook_Flash_NonSuccessHostileReasonPhrase_StatusOnlyNoLeak()
    {
        // ReasonPhrase is server-supplied free text: it must never be echoed
        // (only the numeric status and any scrubbed body description may).
        var handler = new RecordingHandler((_, _) =>
        {
            var response = ErrorResponse(HttpStatusCode.Unauthorized, ErrorJson("device offline"));
            response.ReasonPhrase = "Bearer TOPSECRET token=TOPSECRET";
            return response;
        });
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("401", result, StringComparison.Ordinal);
        Assert.Contains("device offline", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    // ── adapter: unexpected throws scrubbed, benign text unchanged ───────

    [Fact]
    public async Task Adapter_Flash_CredentialBearingThrow_ScrubbedWithBenignPreserved()
    {
        var adapter = new LightsServiceAdapter(
            new ThrowingLightsClient(new InvalidOperationException(SecretMessage)));

        var result = await adapter.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.False(result.Success);
        Assert.Contains("Lights flash failed", result.Message, StringComparison.Ordinal);
        // Benign words of the unexpected exception survive scrubbing.
        Assert.Contains("An error occurred", result.Message, StringComparison.Ordinal);
        AssertNoSecretMaterial(result.Message);
    }

    [Fact]
    public async Task Adapter_SetPower_CredentialBearingThrow_ScrubbedWithBenignPreserved()
    {
        var adapter = new LightsServiceAdapter(
            new ThrowingLightsClient(new HttpRequestException(SecretMessage)));

        var result = await adapter.SetPowerAsync(true);

        Assert.False(result.Success);
        Assert.Contains("Lights power switch failed", result.Message, StringComparison.Ordinal);
        Assert.Contains("An error occurred", result.Message, StringComparison.Ordinal);
        AssertNoSecretMaterial(result.Message);
    }

    [Fact]
    public async Task Adapter_ThrowingHttpStatusException_KeepsNumericAndScrubs()
    {
        var adapter = new LightsServiceAdapter(
            new ThrowingLightsClient(new HttpRequestException(SecretMessage, null, HttpStatusCode.Unauthorized)));

        var flash = await adapter.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        var power = await adapter.SetPowerAsync(true);

        Assert.False(flash.Success);
        Assert.Contains("401", flash.Message, StringComparison.Ordinal);
        AssertNoSecretMaterial(flash.Message);
        Assert.False(power.Success);
        Assert.Contains("401", power.Message, StringComparison.Ordinal);
        AssertNoSecretMaterial(power.Message);
    }

    [Fact]
    public async Task Adapter_BenignThrow_Unchanged()
    {
        var adapter = new LightsServiceAdapter(
            new ThrowingLightsClient(new InvalidOperationException("no route to bridge")));

        var flash = await adapter.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        var power = await adapter.SetPowerAsync(false);

        Assert.False(flash.Success);
        Assert.Equal("Lights flash failed: no route to bridge", flash.Message);
        Assert.False(power.Success);
        Assert.Equal("Lights power switch failed: no route to bridge", power.Message);
    }

    [Fact]
    public async Task Adapter_ThrowThatScrubsToEmpty_FallsBackToGeneric()
    {
        var adapter = new LightsServiceAdapter(new ThrowingLightsClient(
            new InvalidOperationException("Bearer BEARERTOKEN123 password=hunter2 https://example.com/secret")));

        var result = await adapter.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.False(result.Success);
        Assert.Contains("Lights flash failed", result.Message, StringComparison.Ordinal);
        Assert.Contains("could not complete", result.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result.Message);
    }

    // ── whole-tree audit: no raw exception-message echo left in Lights ───

    [Fact]
    public void EveryLightsExceptionMessageEchoInSrc_IsScrubbed()
    {
        var root = FindRepoRoot();
        Assert.True(root is not null, "could not locate repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var lightsDir = Path.Combine(root!, "VyralBot", "src", "VyralBot.Integrations", "Lights");
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(lightsDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
                continue;

            var text = File.ReadAllText(file);
            // Statement-level pin (stronger than a same-line keyword check):
            // every "ex.Message"-style echo must sit inside a statement that
            // routes through the scrubber, however the call is laid out.
            foreach (Match match in Regex.Matches(text, @"\w+\.Message\b"))
            {
                int start = text.LastIndexOfAny(new[] { ';', '{', '}' }, match.Index);
                int end = text.IndexOf(';', match.Index);
                var statement = text[(start + 1)..(end >= 0 ? end : text.Length)];
                if (!statement.Contains("Scrub", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(
                        $"{Path.GetRelativePath(root!, file)}: ...{statement.Trim().ReplaceLineEndings(" ")}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "raw exception-message echo(es) in Lights not routed through scrubbing:\n" +
            string.Join("\n", violations));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName, "VyralBot/src/VyralBot.Integrations/Lights/WebhookLightsClient.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    /// <summary>ILightsClient double whose flash/power always throw the configured exception.</summary>
    private sealed class ThrowingLightsClient(Exception exception) : ILightsClient
    {
        public Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false) =>
            throw exception;

        public Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false) =>
            throw exception;

        public Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<LightInfo>());
    }
}
