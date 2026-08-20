using System.Text.RegularExpressions;

namespace PDFTraductor.Api.Services.Concurrency;

public enum ProviderLoadSignalKind
{
    None,
    RateLimit,
    Overloaded,
    Server5xx
}

public interface IProviderLoadSignalClassifier
{
    ProviderLoadSignalKind Classify(string line);
}

public sealed class ProviderLoadSignalClassifier : IProviderLoadSignalClassifier
{
    private static readonly Regex Server5xxRegex =
        new(@"\b5\d{2}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public ProviderLoadSignalKind Classify(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return ProviderLoadSignalKind.None;
        }

        if (ContainsToken(line, "429")
            || line.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || line.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return ProviderLoadSignalKind.RateLimit;
        }

        if (ContainsToken(line, "529")
            || line.Contains("overloaded_error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("server cluster is currently under high load", StringComparison.OrdinalIgnoreCase))
        {
            return ProviderLoadSignalKind.Overloaded;
        }

        if (Server5xxRegex.IsMatch(line))
        {
            return ProviderLoadSignalKind.Server5xx;
        }

        return ProviderLoadSignalKind.None;
    }

    private static bool ContainsToken(string line, string token)
    {
        if (line.Length < token.Length)
        {
            return false;
        }

        var idx = line.IndexOf(token, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var before = idx == 0 ? ' ' : line[idx - 1];
            var afterIdx = idx + token.Length;
            var after = afterIdx >= line.Length ? ' ' : line[afterIdx];
            if (!IsDigit(before) && !IsDigit(after))
            {
                return true;
            }
            idx = line.IndexOf(token, afterIdx, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';
}
