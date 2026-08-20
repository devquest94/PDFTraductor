using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class ChunkingStrategyTests
{
    [Fact]
    public void NoChunkingStrategy_ReturnsSingleChunkCoveringAllPages()
    {
        var sut = new NoChunkingStrategy();
        var chunks = sut.Plan(new[] { 3, 5, 7, 9 }, 100);

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].Index);
        Assert.Equal(new[] { 3, 5, 7, 9 }, chunks[0].PageNumbers);
        Assert.Equal(3, chunks[0].StartPage);
        Assert.Equal(9, chunks[0].EndPage);
    }

    [Fact]
    public void NoChunkingStrategy_EmptyPages_ReturnsPlaceholderChunk()
    {
        var sut = new NoChunkingStrategy();
        var chunks = sut.Plan(Array.Empty<int>(), 50);

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].PageCount);
        Assert.Equal(1, chunks[0].StartPage);
    }

    [Fact]
    public void FixedSizeChunkStrategy_SplitsAtChunkSize()
    {
        var sut = new FixedSizeChunkStrategy(3);
        var chunks = sut.Plan(new[] { 1, 2, 3, 4, 5, 6, 7 }, 7);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("1-3", $"{chunks[0].StartPage}-{chunks[0].EndPage}");
        Assert.Equal("4-6", $"{chunks[1].StartPage}-{chunks[1].EndPage}");
        Assert.Equal(new[] { 7 }, chunks[2].PageNumbers);
        Assert.Equal(0, chunks[0].Index);
        Assert.Equal(1, chunks[1].Index);
        Assert.Equal(2, chunks[2].Index);
    }

    [Fact]
    public void FixedSizeChunkStrategy_DoesNotSplitWhenSmallerThanChunkSize()
    {
        var sut = new FixedSizeChunkStrategy(10);
        var chunks = sut.Plan(new[] { 1, 2, 3 }, 3);

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].Index);
        Assert.Equal(new[] { 1, 2, 3 }, chunks[0].PageNumbers);
    }

    [Fact]
    public void FixedSizeChunkStrategy_ConstructorRejectsZeroOrNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedSizeChunkStrategy(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedSizeChunkStrategy(-1));
    }
}
