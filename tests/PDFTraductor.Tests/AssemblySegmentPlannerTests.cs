using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class AssemblySegmentPlannerTests
{
    [Fact]
    public void Plan_NoPreservedRanges_AllTranslated()
    {
        var planner = new AssemblySegmentPlanner();
        var segments = planner.Plan(
            Array.Empty<PageRange>(),
            null,
            100,
            50);

        Assert.Equal(2, segments.Count);
        Assert.All(segments, s => Assert.IsType<TranslatedSegment>(s));
        Assert.Equal(new PageRange(1, 50), segments[0].Range);
        Assert.Equal(new PageRange(51, 100), segments[1].Range);
    }

    [Fact]
    public void Plan_OnePreservedRange_TranslatesRest()
    {
        var planner = new AssemblySegmentPlanner();
        var preserved = new[] { new PageRange(8, 12) };
        var segments = planner.Plan(preserved, null, 100, 50);

        Assert.Equal(4, segments.Count);
        Assert.IsType<TranslatedSegment>(segments[0]);
        Assert.Equal(new PageRange(1, 7), segments[0].Range);
        Assert.IsType<OriginalPassthroughSegment>(segments[1]);
        Assert.Equal(new PageRange(8, 12), segments[1].Range);
        Assert.IsType<TranslatedSegment>(segments[2]);
        Assert.Equal(new PageRange(13, 62), segments[2].Range);
        Assert.IsType<TranslatedSegment>(segments[3]);
        Assert.Equal(new PageRange(63, 100), segments[3].Range);
    }

    [Fact]
    public void Plan_PreservedRanges_KeepsOrderingByOriginalStartPage()
    {
        var planner = new AssemblySegmentPlanner();
        var preserved = new[] { new PageRange(80, 90), new PageRange(8, 12) };
        var segments = planner.Plan(preserved, null, 100, 50);

        Assert.Equal(6, segments.Count);
        Assert.Equal(new PageRange(1, 7), segments[0].Range);
        Assert.IsType<OriginalPassthroughSegment>(segments[1]);
        Assert.Equal(new PageRange(8, 12), segments[1].Range);
        Assert.Equal(new PageRange(13, 62), segments[2].Range);
        Assert.Equal(new PageRange(63, 79), segments[3].Range);
        Assert.IsType<OriginalPassthroughSegment>(segments[4]);
        Assert.Equal(new PageRange(80, 90), segments[4].Range);
        Assert.Equal(new PageRange(91, 100), segments[5].Range);
    }

    [Fact]
    public void Plan_RequestedPagesSubset_IntersectsPreserved()
    {
        var planner = new AssemblySegmentPlanner();
        var preserved = new[] { new PageRange(8, 12), new PageRange(808, 827) };
        var requested = Enumerable.Range(1, 100).ToArray();
        var segments = planner.Plan(preserved, requested, 1000, 50);

        Assert.Equal(4, segments.Count);
        Assert.IsType<TranslatedSegment>(segments[0]);
        Assert.Equal(new PageRange(1, 7), segments[0].Range);
        Assert.IsType<OriginalPassthroughSegment>(segments[1]);
        Assert.Equal(new PageRange(8, 12), segments[1].Range);
        Assert.IsType<TranslatedSegment>(segments[2]);
        Assert.Equal(new PageRange(13, 62), segments[2].Range);
        Assert.IsType<TranslatedSegment>(segments[3]);
        Assert.Equal(new PageRange(63, 100), segments[3].Range);
    }

    [Fact]
    public void Plan_EmptyPreservedRanges_FallsBackToFullTranslation()
    {
        var planner = new AssemblySegmentPlanner();
        var segments = planner.Plan(
            Array.Empty<PageRange>(),
            null,
            10,
            50);

        Assert.Single(segments);
        Assert.IsType<TranslatedSegment>(segments[0]);
        Assert.Equal(new PageRange(1, 10), segments[0].Range);
    }

    [Fact]
    public void Plan_InvalidChunkSize_Throws()
    {
        var planner = new AssemblySegmentPlanner();
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Plan(
            Array.Empty<PageRange>(),
            null,
            100,
            0));
    }

    [Fact]
    public void Plan_TotalPagesZero_ReturnsEmpty()
    {
        var planner = new AssemblySegmentPlanner();
        var segments = planner.Plan(
            Array.Empty<PageRange>(),
            null,
            0,
            50);
        Assert.Empty(segments);
    }

    [Fact]
    public void BuildTranslatedChunkPlan_OnlyTranslatedSegments()
    {
        var planner = new AssemblySegmentPlanner();
        var segments = new TranslationSegment[]
        {
            new TranslatedSegment { Range = new PageRange(1, 7) },
            new OriginalPassthroughSegment { Range = new PageRange(8, 12) },
            new TranslatedSegment { Range = new PageRange(13, 19) },
        };
        var plan = planner.BuildTranslatedChunkPlan(segments, 5);
        Assert.Equal(4, plan.Count);
        Assert.Equal(new PageRange(1, 5), plan[0]);
        Assert.Equal(new PageRange(6, 7), plan[1]);
        Assert.Equal(new PageRange(13, 17), plan[2]);
        Assert.Equal(new PageRange(18, 19), plan[3]);
    }

    [Fact]
    public void BuildTranslatedChunkPlan_EmptySegments_ReturnsEmpty()
    {
        var planner = new AssemblySegmentPlanner();
        var plan = planner.BuildTranslatedChunkPlan(Array.Empty<TranslationSegment>(), 50);
        Assert.Empty(plan);
    }
}
