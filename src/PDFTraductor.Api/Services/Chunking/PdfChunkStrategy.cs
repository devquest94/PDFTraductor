namespace PDFTraductor.Api.Services.Chunking;

public sealed record PageChunk(int Index, IReadOnlyList<int> PageNumbers, int StartPage, int EndPage)
{
    public int PageCount => PageNumbers.Count;
    public PageRange Range => new(StartPage, EndPage);
    public override string ToString() => $"chunk-{Index:D4} pages={StartPage}-{EndPage} ({PageCount})";
}

public interface IPdfChunkStrategy
{
    /// <summary>
    /// Splits a sorted, deduplicated list of 1-based page numbers into one or
    /// more chunks. Implementations MUST return chunks whose page ranges are
    /// non-overlapping and cover the input entirely.
    /// </summary>
    IReadOnlyList<PageChunk> Plan(IReadOnlyList<int> sortedPageNumbers, int totalPages);
}

public sealed class NoChunkingStrategy : IPdfChunkStrategy
{
    public IReadOnlyList<PageChunk> Plan(IReadOnlyList<int> sortedPageNumbers, int totalPages)
    {
        if (sortedPageNumbers is null || sortedPageNumbers.Count == 0)
        {
            return new[] { new PageChunk(0, Array.Empty<int>(), 1, Math.Max(1, totalPages)) };
        }
        return new[]
        {
            new PageChunk(0, sortedPageNumbers, sortedPageNumbers[0], sortedPageNumbers[^1])
        };
    }
}

public sealed class FixedSizeChunkStrategy : IPdfChunkStrategy
{
    public FixedSizeChunkStrategy(int chunkSize)
    {
        if (chunkSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be >= 1.");
        }
        ChunkSize = chunkSize;
    }

    public int ChunkSize { get; }

    public IReadOnlyList<PageChunk> Plan(IReadOnlyList<int> sortedPageNumbers, int totalPages)
    {
        if (sortedPageNumbers is null || sortedPageNumbers.Count == 0)
        {
            return new[] { new PageChunk(0, Array.Empty<int>(), 1, Math.Max(1, totalPages)) };
        }

        var ranges = ChunkPlanner.Plan(sortedPageNumbers, ChunkSize);
        var chunks = new List<PageChunk>(ranges.Count);
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            var slice = new int[range.Count];
            for (var j = 0; j < slice.Length; j++)
            {
                slice[j] = range.Start + j;
            }
            chunks.Add(new PageChunk(i, slice, range.Start, range.End));
        }
        return chunks;
    }
}
