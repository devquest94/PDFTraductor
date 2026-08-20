using System.Text.RegularExpressions;

namespace PDFTraductor.Api.Logging;

public sealed class SecretRedactor
{
    private const string Redacted = "[REDACTED]";

    private static readonly Regex AuthorizationPattern = new(
        @"(?i)(\bauthorization\s*[:=]\s*)(?:bearer\s+)?[^\s,;}\]\)""]+",
        RegexOptions.Compiled);

    private static readonly Regex KeyValuePattern = new(
        @"(?i)(\b(?:minimax_api_key|openailiked_api_key|api_key|apikey)\s*[:=]\s*)[^\s,;}\]\)""]+",
        RegexOptions.Compiled);

    private static readonly Regex SkKeyPattern = new(
        @"\bsk-[A-Za-z0-9_\-]{4,}",
        RegexOptions.Compiled);

    private static readonly Regex BearerPattern = new(
        @"(?i)\bbearer\s+[A-Za-z0-9._\-]+",
        RegexOptions.Compiled);

    public string Redact(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var current = input;
        current = AuthorizationPattern.Replace(current, m => $"{m.Groups[1].Value}{Redacted}");
        current = KeyValuePattern.Replace(current, m => $"{m.Groups[1].Value}{Redacted}");
        current = SkKeyPattern.Replace(current, Redacted);
        current = BearerPattern.Replace(current, "Bearer " + Redacted);

        return current;
    }
}
