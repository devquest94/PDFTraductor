using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class PreservedPageRangePlannerTests
{
    [Fact]
    public void Normalize_NullRanges_ReturnsEmpty()
    {
        var planner = new PreservedPageRangePlanner();
        var result = planner.Normalize(null!, null, 100);
        Assert.Empty(result);
    }

    [Fact]
    public void Normalize_EmptyRanges_ReturnsEmpty()
    {
        var planner = new PreservedPageRangePlanner();
        var result = planner.Normalize(Array.Empty<PageRange>(), null, 100);
        Assert.Empty(result);
    }

    [Fact]
    public void Normalize_OverlapsAreMerged()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(8, 12), new PageRange(10, 15) };
        var result = planner.Normalize(ranges, null, 100);
        Assert.Single(result);
        Assert.Equal(new PageRange(8, 15), result[0]);
    }

    [Fact]
    public void Normalize_AdjacentRangesAreMerged()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 5), new PageRange(6, 10) };
        var result = planner.Normalize(ranges, null, 20);
        Assert.Single(result);
        Assert.Equal(new PageRange(1, 10), result[0]);
    }

    [Fact]
    public void Normalize_DisjointRanges_StaySeparate()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 5), new PageRange(20, 25) };
        var result = planner.Normalize(ranges, null, 100);
        Assert.Equal(2, result.Count);
        Assert.Equal(new PageRange(1, 5), result[0]);
        Assert.Equal(new PageRange(20, 25), result[1]);
    }

    [Fact]
    public void Normalize_Unsorted_AreSortedAscending()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(20, 25), new PageRange(1, 5) };
        var result = planner.Normalize(ranges, null, 100);
        Assert.Equal(new PageRange(1, 5), result[0]);
        Assert.Equal(new PageRange(20, 25), result[1]);
    }

    [Fact]
    public void Normalize_Duplicates_AreDeduplicated()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 5), new PageRange(1, 5), new PageRange(3, 7) };
        var result = planner.Normalize(ranges, null, 100);
        Assert.Single(result);
        Assert.Equal(new PageRange(1, 7), result[0]);
    }

    [Fact]
    public void Normalize_IntersectsWithRequestedSubset()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 50), new PageRange(100, 200) };
        var requested = Enumerable.Range(1, 100).ToArray();
        var result = planner.Normalize(ranges, requested, 1000);
        Assert.Equal(2, result.Count);
        Assert.Equal(new PageRange(1, 50), result[0]);
        Assert.Equal(new PageRange(100, 100), result[1]);
    }

    [Fact]
    public void Normalize_IntersectsSpecificallyWithRequestedPages()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(8, 12), new PageRange(808, 827) };
        var requested = Enumerable.Range(1, 100).ToArray();
        var result = planner.Normalize(ranges, requested, 1000);
        Assert.Single(result);
        Assert.Equal(new PageRange(8, 12), result[0]);
    }

    [Fact]
    public void Normalize_EmptyRequestedPages_PreservesEverything()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 50), new PageRange(808, 827) };
        var result = planner.Normalize(ranges, null, 1000);
        Assert.Equal(2, result.Count);
        Assert.Equal(new PageRange(1, 50), result[0]);
        Assert.Equal(new PageRange(808, 827), result[1]);
    }

    [Fact]
    public void Normalize_NullRequestedPages_FallsBackToFullDocument()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 100) };
        var result = planner.Normalize(ranges, null, 100);
        Assert.Equal(new PageRange(1, 100), result[0]);
    }

    [Fact]
    public void Normalize_RangeExceedsTotalPages_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 200) };
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Normalize(ranges, null, 100));
    }

    [Fact]
    public void Normalize_RangeStartsBelowOne_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(0, 5) };
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Normalize(ranges, null, 100));
    }

    [Fact]
    public void Normalize_RequestedPageOutOfRange_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 5) };
        var requested = new[] { 1, 2, 3, 200 };
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Normalize(ranges, requested, 100));
    }

    [Fact]
    public void Normalize_TotalPagesZero_ReturnsEmpty()
    {
        var planner = new PreservedPageRangePlanner();
        var ranges = new[] { new PageRange(1, 5) };
        var result = planner.Normalize(ranges, null, 0);
        Assert.Empty(result);
    }

    [Fact]
    public void ParseAndNormalize_ParsesMultipleStringsAndMerges()
    {
        var planner = new PreservedPageRangePlanner();
        var entries = new List<string> { "8-12", "10-15" };
        var result = planner.ParseAndNormalize(entries, null, 100);
        Assert.Single(result);
        Assert.Equal(new PageRange(8, 15), result[0]);
    }

    [Fact]
    public void ParseAndNormalize_SkipsEmptyEntries()
    {
        var planner = new PreservedPageRangePlanner();
        var entries = new List<string> { "", "   ", "1-5" };
        var result = planner.ParseAndNormalize(entries, null, 100);
        Assert.Single(result);
        Assert.Equal(new PageRange(1, 5), result[0]);
    }

    [Fact]
    public void ParseAndNormalize_InvalidRange_Throws()
    {
        var planner = new PreservedPageRangePlanner();
        var entries = new List<string> { "1-5", "abc" };
        Assert.Throws<FormatException>(() => planner.ParseAndNormalize(entries, null, 100));
    }

    [Fact]
    public void ParseAndNormalize_NullOrEmpty_ReturnsEmpty()
    {
        var planner = new PreservedPageRangePlanner();
        Assert.Empty(planner.ParseAndNormalize(null, null, 100));
        Assert.Empty(planner.ParseAndNormalize(new List<string>(), null, 100));
    }

    [Fact]
    public void PreserveRanges_FamousBookExample_MatchesSpec()
    {
        var planner = new PreservedPageRangePlanner();
        var entries = new List<string> { "1", "8-12", "808-827" };

        var fullDoc = planner.ParseAndNormalize(entries, null, 827);
        Assert.Equal(3, fullDoc.Count);
        Assert.Equal(new PageRange(1, 1), fullDoc[0]);
        Assert.Equal(new PageRange(8, 12), fullDoc[1]);
        Assert.Equal(new PageRange(808, 827), fullDoc[2]);

        var subset = Enumerable.Range(1, 100).ToArray();
        var intersected = planner.ParseAndNormalize(entries, subset, 827);
        Assert.Equal(2, intersected.Count);
        Assert.Equal(new PageRange(1, 1), intersected[0]);
        Assert.Equal(new PageRange(8, 12), intersected[1]);
    }
}
