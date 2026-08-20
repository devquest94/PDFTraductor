using PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Api.Services.Chunking;

public sealed class PreservedPageRangePlanner
{
    public IReadOnlyList<PageRange> Normalize(
        IReadOnlyList<PageRange> preserveRanges,
        IReadOnlyList<int>? requestedPages,
        int totalPages)
    {
        if (totalPages < 1)
        {
            return Array.Empty<PageRange>();
        }

        if (preserveRanges is null || preserveRanges.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        var requestedSet = BuildRequestedSet(requestedPages, totalPages);

        var pages = new SortedSet<int>();
        foreach (var range in preserveRanges)
        {
            if (range.Start < 1 || range.End < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(preserveRanges),
                    $"Preserved page range {range} must start at >= 1.");
            }
            if (range.End > totalPages)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(preserveRanges),
                    $"Preserved page range {range} exceeds total pages {totalPages}.");
            }
            for (var p = range.Start; p <= range.End; p++)
            {
                if (requestedSet.Contains(p))
                {
                    pages.Add(p);
                }
            }
        }

        if (pages.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        return CollapseToRanges(pages);
    }

    public IReadOnlyList<PageRange> ParseAndNormalize(
        IReadOnlyList<string>? rawRanges,
        IReadOnlyList<int>? requestedPages,
        int totalPages)
    {
        if (rawRanges is null || rawRanges.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        var parsed = new List<PageRange>();
        foreach (var raw in rawRanges)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var pages = PageRangeParser.Parse(raw);
            parsed.AddRange(CollapseToRanges(pages));
        }

        return Normalize(parsed, requestedPages, totalPages);
    }

    private static HashSet<int> BuildRequestedSet(IReadOnlyList<int>? requestedPages, int totalPages)
    {
        if (requestedPages is null || requestedPages.Count == 0)
        {
            var all = new HashSet<int>(totalPages);
            for (var p = 1; p <= totalPages; p++)
            {
                all.Add(p);
            }
            return all;
        }

        var set = new HashSet<int>(requestedPages.Count);
        foreach (var p in requestedPages)
        {
            if (p < 1 || p > totalPages)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(requestedPages),
                    $"Requested page {p} is outside 1..{totalPages}.");
            }
            set.Add(p);
        }
        return set;
    }

    internal static IReadOnlyList<PageRange> CollapseToRanges(IEnumerable<int> sortedPages)
    {
        var materialised = sortedPages as IReadOnlyList<int> ?? sortedPages.ToArray();
        if (materialised.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        var ranges = new List<PageRange>();
        var runStart = materialised[0];
        var runEnd = runStart;
        for (var i = 1; i < materialised.Count; i++)
        {
            var p = materialised[i];
            if (p == runEnd + 1)
            {
                runEnd = p;
                continue;
            }
            ranges.Add(new PageRange(runStart, runEnd));
            runStart = p;
            runEnd = p;
        }
        ranges.Add(new PageRange(runStart, runEnd));
        return ranges;
    }
}
