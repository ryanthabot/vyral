using VyralBot.Core.Services.Security;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Shared chat/log-safe scrubbing for lights failure text (issues
/// #216/#249): the single point every lights provider/adapter echo routes
/// through, so Hue bridge descriptions, webhook server-body descriptions
/// and unexpected adapter throws are scrubbed identically instead of
/// ad-hoc per call site.
/// </summary>
internal static class LightsFailureSanitizer
{
    /// <summary>
    /// Scrubs one server-supplied (or exception-carried) free-text
    /// description for display: <see cref="ReasonPhraseScrubber.Scrub"/>
    /// strips control chars, URL user-info/query/fragment and
    /// credential-shaped assignments, but leaves "scheme://host/path"
    /// tokens (whose path may carry a credential) and local filesystem
    /// paths intact — those tokens are dropped whole. Benign text
    /// ("unauthorized user", "device offline", "no route to bridge")
    /// passes through unchanged.
    /// </summary>
    public static string ScrubDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return string.Empty;

        var scrubbed = ReasonPhraseScrubber.Scrub(description);
        var tokens = scrubbed
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !token.Contains("://", StringComparison.Ordinal)
                && !token.Contains('/', StringComparison.Ordinal)
                && !token.Contains('\\', StringComparison.Ordinal));
        return string.Join(" ", tokens);
    }

    /// <summary>
    /// Final belt for a built failure reason: strips any configured
    /// secret (bridge IP/app key, webhook URL/token) verbatim if it ever
    /// appears in the scrubbed text, then collapses whitespace.
    /// </summary>
    public static string StripSecrets(string text, params string?[] secrets)
    {
        var reason = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrWhiteSpace(secret))
                reason = reason.Replace(secret, string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        return string.Join(" ", reason.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
