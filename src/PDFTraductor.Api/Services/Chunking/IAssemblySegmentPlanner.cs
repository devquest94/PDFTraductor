namespace PDFTraductor.Api.Services.Chunking;

public abstract record TranslationSegment
{
    public required PageRange Range { get; init; }

    public int OriginalStartPage => Range.Start;

    public int OriginalEndPage => Range.End;

    public int PageCount => Range.Count;
}

public sealed record TranslatedSegment : TranslationSegment
{
}

public sealed record OriginalPassthroughSegment : TranslationSegment
{
}

public interface IAssemblySegmentPlanner
{
    IReadOnlyList<TranslationSegment> Plan(
        IReadOnlyList<PageRange> preservedRanges,
        IReadOnlyList<int>? requestedPages,
        int totalPages,
        int chunkSizePages);

    IReadOnlyList<PageRange> BuildTranslatedChunkPlan(
        IReadOnlyList<TranslationSegment> segments,
        int chunkSizePages);
}
