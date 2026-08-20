using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class ChunkPlannerTests
{
    [Fact]
    public void PageRange_CountIsInclusive()
    {
        var range = new PageRange(232, 434);
        Assert.Equal(203, range.Count);
    }

    [Fact]
    public void PageRange_SingletonCountIsOne()
    {
        var range = new PageRange(7, 7);
        Assert.Equal(1, range.Count);
    }

    [Fact]
    public void PageRange_ContainsPage()
    {
        var range = new PageRange(232, 434);
        Assert.True(range.Contains(232));
        Assert.True(range.Contains(434));
        Assert.True(range.Contains(300));
        Assert.False(range.Contains(231));
        Assert.False(range.Contains(435));
    }

    [Fact]
    public void PageRange_ToStringIsCompact()
    {
        Assert.Equal("5", new PageRange(5, 5).ToString());
        Assert.Equal("1-10", new PageRange(1, 10).ToString());
    }

    [Fact]
    public void Plan_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Empty(ChunkPlanner.Plan((string?)null, 50));
        Assert.Empty(ChunkPlanner.Plan(string.Empty, 50));
        Assert.Empty(ChunkPlanner.Plan(Array.Empty<int>(), 50));
    }

    [Fact]
    public void Plan_ConstructorRejectsInvalidChunkSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ChunkPlanner.Plan("1-10", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChunkPlanner.Plan("1-10", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChunkPlanner.Plan(new[] { 1, 2, 3 }, 0));
    }

    [Fact]
    public void Plan_827Pages_50PerChunk_Produces17ChunksWithLastPartial()
    {
        var pages = Enumerable.Range(1, 827).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Equal(17, chunks.Count);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(new PageRange(51, 100), chunks[1]);
        Assert.Equal(new PageRange(751, 800), chunks[15]);
        Assert.Equal(new PageRange(801, 827), chunks[16]);
        Assert.Equal(27, chunks[16].Count);
        Assert.Equal(827, chunks[16].End);
        AssertCoverAllPages(chunks, pages);
    }

    [Fact]
    public void Plan_200Pages_50PerChunk_ProducesExactly4FullChunks()
    {
        var pages = Enumerable.Range(1, 200).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Equal(4, chunks.Count);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(new PageRange(51, 100), chunks[1]);
        Assert.Equal(new PageRange(101, 150), chunks[2]);
        Assert.Equal(new PageRange(151, 200), chunks[3]);
        AssertCoverAllPages(chunks, pages);
    }

    [Fact]
    public void Plan_201Pages_50PerChunk_Produces4FullAndOneSingleton()
    {
        var pages = Enumerable.Range(1, 201).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Equal(5, chunks.Count);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(new PageRange(51, 100), chunks[1]);
        Assert.Equal(new PageRange(101, 150), chunks[2]);
        Assert.Equal(new PageRange(151, 200), chunks[3]);
        Assert.Equal(new PageRange(201, 201), chunks[4]);
        AssertCoverAllPages(chunks, pages);
    }

    [Fact]
    public void Plan_49Pages_50PerChunk_ProducesSingleChunkOf49()
    {
        var pages = Enumerable.Range(1, 49).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Single(chunks);
        Assert.Equal(new PageRange(1, 49), chunks[0]);
        Assert.Equal(49, chunks[0].Count);
    }

    [Fact]
    public void Plan_50Pages_50PerChunk_ProducesSingleExactChunk()
    {
        var pages = Enumerable.Range(1, 50).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Single(chunks);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(50, chunks[0].Count);
    }

    [Fact]
    public void Plan_51Pages_50PerChunk_ProducesFullChunkAndSingleton()
    {
        var pages = Enumerable.Range(1, 51).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(new PageRange(51, 51), chunks[1]);
        AssertCoverAllPages(chunks, pages);
    }

    [Fact]
    public void Plan_232to434_203Pages_50PerChunk_ProducesFiveChunks()
    {
        var pages = Enumerable.Range(232, 203).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);

        Assert.Equal(5, chunks.Count);
        Assert.Equal(new PageRange(232, 281), chunks[0]);
        Assert.Equal(new PageRange(282, 331), chunks[1]);
        Assert.Equal(new PageRange(332, 381), chunks[2]);
        Assert.Equal(new PageRange(382, 431), chunks[3]);
        Assert.Equal(new PageRange(432, 434), chunks[4]);
        Assert.Equal(3, chunks[4].Count);
        AssertCoverAllPages(chunks, pages);
    }

    [Fact]
    public void Plan_SparsePages_PreservesGapsAsSeparateRuns()
    {
        var pages = new[] { 1, 2, 3, 100, 101, 102, 200 };
        var chunks = ChunkPlanner.Plan(pages, 2);

        Assert.Equal(
            new[]
            {
                new PageRange(1, 2),
                new PageRange(3, 3),
                new PageRange(100, 101),
                new PageRange(102, 102),
                new PageRange(200, 200),
            },
            chunks);
    }

    [Fact]
    public void Plan_SingletonPageYieldsSingletonChunk()
    {
        var chunks = ChunkPlanner.Plan(new[] { 42 }, 50);
        Assert.Single(chunks);
        Assert.Equal(new PageRange(42, 42), chunks[0]);
    }

    [Fact]
    public void Plan_NonContiguousInputs_BecomeSeparateRuns()
    {
        var pages = new[] { 1, 3, 5 };
        var chunks = ChunkPlanner.Plan(pages, 2);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(new PageRange(1, 1), chunks[0]);
        Assert.Equal(new PageRange(3, 3), chunks[1]);
        Assert.Equal(new PageRange(5, 5), chunks[2]);
    }

    [Fact]
    public void Plan_FromPageRangeParserString_ProducesSameAsPlanFromList()
    {
        var fromList = ChunkPlanner.Plan(Enumerable.Range(232, 203).ToArray(), 50);
        var fromString = ChunkPlanner.Plan("232-434", 50);
        Assert.Equal(fromList, fromString);
    }

    [Fact]
    public void PlanAllPages_TotalPagesZero_ReturnsEmpty()
    {
        Assert.Empty(ChunkPlanner.PlanAllPages(0, 50));
        Assert.Empty(ChunkPlanner.PlanAllPages(-1, 50));
    }

    [Fact]
    public void PlanAllPages_ProducesContiguousChunks()
    {
        var chunks = ChunkPlanner.PlanAllPages(120, 50);
        Assert.Equal(3, chunks.Count);
        Assert.Equal(new PageRange(1, 50), chunks[0]);
        Assert.Equal(new PageRange(51, 100), chunks[1]);
        Assert.Equal(new PageRange(101, 120), chunks[2]);
    }

    [Fact]
    public void Plan_DeterministicAcrossInvocations()
    {
        var pages = Enumerable.Range(1, 827).ToArray();
        var a = ChunkPlanner.Plan(pages, 50);
        var b = ChunkPlanner.Plan(pages, 50);
        var c = ChunkPlanner.Plan(pages, 50);
        Assert.Equal(a, b);
        Assert.Equal(b, c);
    }

    [Fact]
    public void Plan_NoChunkEverExceedsChunkSize()
    {
        var pages = Enumerable.Range(1, 827).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);
        Assert.All(chunks, c => Assert.True(c.Count <= 50, $"Chunk {c} exceeds 50 pages."));
    }

    [Fact]
    public void Plan_ChunksAreContiguousAndNonOverlapping()
    {
        var pages = Enumerable.Range(1, 827).ToArray();
        var chunks = ChunkPlanner.Plan(pages, 50);
        for (var i = 1; i < chunks.Count; i++)
        {
            Assert.Equal(chunks[i - 1].End + 1, chunks[i].Start);
        }
    }

    [Fact]
    public void FixedSizeChunkStrategy_StillProducesExpectedChunks()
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
    public void FixedSizeChunkStrategy_ExposesRangeProperty()
    {
        var sut = new FixedSizeChunkStrategy(3);
        var chunks = sut.Plan(new[] { 1, 2, 3, 4, 5, 6, 7 }, 7);
        Assert.Equal(new PageRange(1, 3), chunks[0].Range);
        Assert.Equal(new PageRange(7, 7), chunks[2].Range);
    }

    private static void AssertCoverAllPages(IReadOnlyList<PageRange> chunks, IReadOnlyList<int> pages)
    {
        var covered = new List<int>();
        foreach (var c in chunks)
        {
            for (var p = c.Start; p <= c.End; p++)
            {
                covered.Add(p);
            }
        }
        Assert.Equal(pages, covered);
    }
}
