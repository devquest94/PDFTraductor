using PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Tests;

public class PageRangeParserTests
{
    [Theory]
    [InlineData("1-10", new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 })]
    [InlineData("5", new[] { 5 })]
    [InlineData("1,3,5", new[] { 1, 3, 5 })]
    [InlineData("1-3,7-9", new[] { 1, 2, 3, 7, 8, 9 })]
    [InlineData("10-5", new[] { 5, 6, 7, 8, 9, 10 })]
    [InlineData("  3 , 1-2  ", new[] { 1, 2, 3 })]
    public void Parse_ReturnsExpectedSortedDedupPages(string input, int[] expected)
    {
        var actual = PageRangeParser.Parse(input);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Parse_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Empty(PageRangeParser.Parse(null!));
        Assert.Empty(PageRangeParser.Parse(""));
        Assert.Empty(PageRangeParser.Parse("   "));
    }

    [Fact]
    public void Parse_DuplicatePagesAreDeduped()
    {
        var actual = PageRangeParser.Parse("1,1,1,2,2,3");
        Assert.Equal(new[] { 1, 2, 3 }, actual);
    }

    [Fact]
    public void Parse_InvalidTokenThrows()
    {
        Assert.Throws<FormatException>(() => PageRangeParser.Parse("abc"));
        Assert.Throws<FormatException>(() => PageRangeParser.Parse("1-a"));
        Assert.Throws<FormatException>(() => PageRangeParser.Parse("0"));
        Assert.Throws<FormatException>(() => PageRangeParser.Parse("-3"));
    }

    [Fact]
    public void Format_CompressesContiguousRuns()
    {
        Assert.Equal("1-5", PageRangeParser.Format(new[] { 1, 2, 3, 4, 5 }));
        Assert.Equal("1,3,5", PageRangeParser.Format(new[] { 1, 3, 5 }));
        Assert.Equal("1-3,5,7-9", PageRangeParser.Format(new[] { 1, 2, 3, 5, 7, 8, 9 }));
    }

    [Fact]
    public void Format_EmptyOrNullReturnsEmpty()
    {
        Assert.Equal(string.Empty, PageRangeParser.Format(null!));
        Assert.Equal(string.Empty, PageRangeParser.Format(Array.Empty<int>()));
    }

    [Fact]
    public void RoundTrip_ParseThenFormat_ProducesStableRepresentation()
    {
        var pages = new[] { 1, 3, 5, 7, 9, 11, 13, 15 };
        var formatted = PageRangeParser.Format(pages);
        var reparsed = PageRangeParser.Parse(formatted);
        Assert.Equal(pages, reparsed);
    }
}
