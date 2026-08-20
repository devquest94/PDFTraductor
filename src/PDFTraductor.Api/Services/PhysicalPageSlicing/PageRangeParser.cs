using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PDFTraductor.Api.Services.PhysicalPageSlicing;

/// <summary>
/// Parses the user-facing <c>pages</c> string (the same format pdf2zh
/// accepts for <c>-p</c>) into a sorted, deduplicated set of 1-based page
/// numbers. Supported forms:
///
///   "1-10"        — single inclusive range
///   "1,3,5"       — comma-separated list of single pages
///   "1-10,20-30"  — combinations of ranges and singletons
///   "" / null      — caller signals "translate the whole document"
///
/// The parser normalises, sorts ascending and removes duplicates so the
/// downstream physical-slicing logic can iterate deterministically.
/// </summary>
public static partial class PageRangeParser
{
    private static readonly Regex RangeTokenRegex = RangeTokenRegexFactory();

    [GeneratedRegex(@"^\s*(\d+)\s*-\s*(\d+)\s*$|^\s*(\d+)\s*$", RegexOptions.Compiled)]
    private static partial Regex RangeTokenRegexFactory();

    public static IReadOnlyList<int> Parse(string? pages)
    {
        if (string.IsNullOrWhiteSpace(pages))
        {
            return Array.Empty<int>();
        }

        var pagesSet = new SortedSet<int>();
        var tokens = pages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var token in tokens)
        {
            var match = RangeTokenRegexFactory().Match(token);
            if (!match.Success)
            {
                throw new FormatException(
                    $"Invalid page range token '{token}'. Expected forms: 'N', 'N-M'.");
            }

            if (match.Groups[1].Success)
            {
                var start = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                var end = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
                if (start <= 0 || end <= 0)
                {
                    throw new FormatException($"Page numbers must be >= 1, got {start}-{end}.");
                }
                if (start > end)
                {
                    (start, end) = (end, start);
                }
                for (var p = start; p <= end; p++)
                {
                    pagesSet.Add(p);
                }
            }
            else
            {
                var single = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
                if (single <= 0)
                {
                    throw new FormatException($"Page numbers must be >= 1, got {single}.");
                }
                pagesSet.Add(single);
            }
        }

        return pagesSet.ToArray();
    }

    /// <summary>
    /// Renders a sorted page list as a compact pdf2zh-compatible pages string,
    /// collapsing consecutive runs into ranges to keep the CLI argument small
    /// when logging. <c>1,2,3,4</c> → <c>1-4</c>; <c>1,2,3,5</c> → <c>1-3,5</c>.
    /// </summary>
    public static string Format(IReadOnlyList<int> pages)
    {
        if (pages is null || pages.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var start = pages[0];
        var prev = start;
        for (var i = 1; i < pages.Count; i++)
        {
            var p = pages[i];
            if (p == prev + 1)
            {
                prev = p;
                continue;
            }

            AppendRange(sb, start, prev);
            start = p;
            prev = p;
        }
        AppendRange(sb, start, prev);
        return sb.ToString();

        static void AppendRange(StringBuilder sb, int s, int e)
        {
            if (sb.Length > 0) sb.Append(',');
            if (s == e) sb.Append(s.ToString(CultureInfo.InvariantCulture));
            else sb.Append(s.ToString(CultureInfo.InvariantCulture)).Append('-').Append(e.ToString(CultureInfo.InvariantCulture));
        }
    }
}
