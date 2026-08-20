using PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Api.Services.Chunking;

public readonly record struct PageRange(int Start, int End)
{
    public int Count => End - Start + 1;

    public bool Contains(int page) => page >= Start && page <= End;

    public override string ToString() => Start == End
        ? Start.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : $"{Start.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{End.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

public static class ChunkPlanner
{
    public const int MinChunkSizePages = 1;

    public static IReadOnlyList<PageRange> Plan(string? pages, int chunkSize)
    {
        if (chunkSize < MinChunkSizePages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize),
                chunkSize,
                $"Chunk size must be >= {MinChunkSizePages}.");
        }

        var parsed = PageRangeParser.Parse(pages);
        return Plan(parsed, chunkSize);
    }

    public static IReadOnlyList<PageRange> Plan(IReadOnlyList<int> sortedPages, int chunkSize)
    {
        if (chunkSize < MinChunkSizePages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize),
                chunkSize,
                $"Chunk size must be >= {MinChunkSizePages}.");
        }

        if (sortedPages is null || sortedPages.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        var chunks = new List<PageRange>();
        var runStart = sortedPages[0];
        var runEnd = sortedPages[0];
        for (var i = 1; i < sortedPages.Count; i++)
        {
            var p = sortedPages[i];
            if (p == runEnd + 1)
            {
                runEnd = p;
                continue;
            }

            AppendRun(chunks, runStart, runEnd, chunkSize);
            runStart = p;
            runEnd = p;
        }
        AppendRun(chunks, runStart, runEnd, chunkSize);
        return chunks;
    }

    public static IReadOnlyList<PageRange> PlanAllPages(int totalPages, int chunkSize)
    {
        if (chunkSize < MinChunkSizePages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSize),
                chunkSize,
                $"Chunk size must be >= {MinChunkSizePages}.");
        }
        if (totalPages < 1)
        {
            return Array.Empty<PageRange>();
        }

        var chunks = new List<PageRange>();
        for (var start = 1; start <= totalPages; start += chunkSize)
        {
            var end = Math.Min(start + chunkSize - 1, totalPages);
            chunks.Add(new PageRange(start, end));
        }
        return chunks;
    }

    private static void AppendRun(List<PageRange> sink, int runStart, int runEnd, int chunkSize)
    {
        for (var start = runStart; start <= runEnd; start += chunkSize)
        {
            var end = Math.Min(start + chunkSize - 1, runEnd);
            sink.Add(new PageRange(start, end));
        }
    }
}
