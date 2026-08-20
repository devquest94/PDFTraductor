namespace PDFTraductor.Api.Services.Chunking;

public sealed class AssemblySegmentPlanner : IAssemblySegmentPlanner
{
    public IReadOnlyList<TranslationSegment> Plan(
        IReadOnlyList<PageRange> preservedRanges,
        IReadOnlyList<int>? requestedPages,
        int totalPages,
        int chunkSizePages)
    {
        if (totalPages < 1)
        {
            return Array.Empty<TranslationSegment>();
        }

        if (chunkSizePages < ChunkPlanner.MinChunkSizePages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSizePages),
                chunkSizePages,
                $"Chunk size must be >= {ChunkPlanner.MinChunkSizePages}.");
        }

        var preserved = new PreservedPageRangePlanner().Normalize(preservedRanges, requestedPages, totalPages);
        var preservedSet = BuildPreservedSet(preserved);

        var pagesToTranslate = new List<int>();
        if (requestedPages is null || requestedPages.Count == 0)
        {
            for (var p = 1; p <= totalPages; p++)
            {
                if (!preservedSet.Contains(p))
                {
                    pagesToTranslate.Add(p);
                }
            }
        }
        else
        {
            foreach (var p in requestedPages)
            {
                if (!preservedSet.Contains(p))
                {
                    pagesToTranslate.Add(p);
                }
            }
        }

        var translatedChunks = ChunkPlanner.Plan(pagesToTranslate, chunkSizePages);
        var preservedChunkList = preserved.ToList();

        var segments = new List<TranslationSegment>(translatedChunks.Count + preservedChunkList.Count);
        foreach (var range in translatedChunks)
        {
            segments.Add(new TranslatedSegment { Range = range });
        }
        foreach (var range in preservedChunkList)
        {
            segments.Add(new OriginalPassthroughSegment { Range = range });
        }

        segments.Sort((a, b) => a.OriginalStartPage.CompareTo(b.OriginalStartPage));
        return segments;
    }

    public IReadOnlyList<PageRange> BuildTranslatedChunkPlan(
        IReadOnlyList<TranslationSegment> segments,
        int chunkSizePages)
    {
        if (chunkSizePages < ChunkPlanner.MinChunkSizePages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(chunkSizePages),
                chunkSizePages,
                $"Chunk size must be >= {ChunkPlanner.MinChunkSizePages}.");
        }

        if (segments is null || segments.Count == 0)
        {
            return Array.Empty<PageRange>();
        }

        var translatedPages = new List<int>();
        foreach (var segment in segments)
        {
            if (segment is TranslatedSegment)
            {
                for (var p = segment.Range.Start; p <= segment.Range.End; p++)
                {
                    translatedPages.Add(p);
                }
            }
        }
        return ChunkPlanner.Plan(translatedPages, chunkSizePages);
    }

    private static HashSet<int> BuildPreservedSet(IReadOnlyList<PageRange> preserved)
    {
        var set = new HashSet<int>();
        foreach (var range in preserved)
        {
            for (var p = range.Start; p <= range.End; p++)
            {
                set.Add(p);
            }
        }
        return set;
    }
}
