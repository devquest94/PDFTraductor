using System.Globalization;
using System.Text.RegularExpressions;

namespace PDFTraductor.Api.Services.Progress;

public static class Pdf2ZhProgressParser
{
    private static readonly Regex PercentRegex =
        new(@"(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);

    private static readonly Regex CountersRegex =
        new(@"\b(\d{1,9})\s*/\s*(\d{1,9})\b", RegexOptions.Compiled);

    public static bool TryParse(string line, out Pdf2ZhProgressSample sample)
    {
        sample = default;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        double? percent = TryExtractPercentCore(line, preferLast: true);
        long? current = null;
        long? total = null;

        var counterMatch = CountersRegex.Match(line);
        if (counterMatch.Success)
        {
            if (long.TryParse(counterMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c))
            {
                current = c;
            }

            if (long.TryParse(counterMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
            {
                total = t;
            }
        }

        if (percent is null && !current.HasValue && !total.HasValue)
        {
            return false;
        }

        sample = new Pdf2ZhProgressSample(percent, current, total);
        return true;
    }

    public static double? TryExtractPercent(string line)
    {
        return TryExtractPercentCore(line, preferLast: true);
    }

    internal static double? TryExtractPercentCore(string line, bool preferLast)
    {
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        var matches = PercentRegex.Matches(line);
        if (matches.Count == 0)
        {
            return null;
        }

        var pick = preferLast ? matches[matches.Count - 1] : matches[0];
        if (!double.TryParse(
                pick.Groups[1].Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value))
        {
            return null;
        }

        if (value < 0 || value > 100)
        {
            return null;
        }

        return value;
    }
}
