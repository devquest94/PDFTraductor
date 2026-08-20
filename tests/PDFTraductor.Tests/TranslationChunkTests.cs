using PDFTraductor.Api.Models;

namespace PDFTraductor.Tests;

public class TranslationChunkTests
{
    [Fact]
    public void Defaults_StatusIsPending_NoAttempts_NoTimes()
    {
        var chunk = new TranslationChunk();
        Assert.Equal(TranslationChunkStatus.Pending, chunk.Status);
        Assert.Equal(0, chunk.AttemptCount);
        Assert.Null(chunk.StartedAt);
        Assert.Null(chunk.CompletedAt);
        Assert.Null(chunk.Duration);
        Assert.False(chunk.IsTerminal);
    }

    [Fact]
    public void Duration_IsComputedFromStartAndComplete()
    {
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var end = start.AddSeconds(7);
        var chunk = new TranslationChunk
        {
            StartedAt = start,
            CompletedAt = end
        };
        Assert.Equal(TimeSpan.FromSeconds(7), chunk.Duration);
    }

    [Fact]
    public void Duration_NullWhenTimesMissing()
    {
        var chunk = new TranslationChunk { StartedAt = DateTime.UtcNow };
        Assert.Null(chunk.Duration);

        chunk = new TranslationChunk { CompletedAt = DateTime.UtcNow };
        Assert.Null(chunk.Duration);
    }

    [Fact]
    public void IsTerminal_TrueForCompletedFailedCancelled()
    {
        Assert.True(new TranslationChunk { Status = TranslationChunkStatus.Completed }.IsTerminal);
        Assert.True(new TranslationChunk { Status = TranslationChunkStatus.Failed }.IsTerminal);
        Assert.True(new TranslationChunk { Status = TranslationChunkStatus.Cancelled }.IsTerminal);
    }

    [Fact]
    public void IsTerminal_FalseForPendingPreparingProcessing()
    {
        Assert.False(new TranslationChunk { Status = TranslationChunkStatus.Pending }.IsTerminal);
        Assert.False(new TranslationChunk { Status = TranslationChunkStatus.Preparing }.IsTerminal);
        Assert.False(new TranslationChunk { Status = TranslationChunkStatus.Processing }.IsTerminal);
    }

    [Fact]
    public void EnumValues_AreExposed()
    {
        Assert.Equal(0, (int)TranslationChunkStatus.Pending);
        Assert.Equal(1, (int)TranslationChunkStatus.Preparing);
        Assert.Equal(2, (int)TranslationChunkStatus.Processing);
        Assert.Equal(3, (int)TranslationChunkStatus.Completed);
        Assert.Equal(4, (int)TranslationChunkStatus.Failed);
        Assert.Equal(5, (int)TranslationChunkStatus.Cancelled);
    }

    [Fact]
    public void PageCount_IsInclusiveAndDerived()
    {
        var chunk = new TranslationChunk
        {
            OriginalStartPage = 232,
            OriginalEndPage = 281
        };
        Assert.Equal(50, chunk.PageCount);
        Assert.Equal(50, chunk.PageRange.Count);
        Assert.Equal(232, chunk.PageRange.Start);
        Assert.Equal(281, chunk.PageRange.End);
    }

    [Fact]
    public void Aliases_MapToPrimaryProperties()
    {
        var chunk = new TranslationChunk
        {
            ChunkIndex = 7,
            AttemptCount = 3,
            LastError = "boom",
            OriginalStartPage = 10,
            OriginalEndPage = 20
        };
        Assert.Equal(7, chunk.Index);
        Assert.Equal(3, chunk.Attempts);
        Assert.Equal("boom", chunk.Error);
        Assert.Equal(new PDFTraductor.Api.Services.Chunking.PageRange(10, 20), chunk.PageRange);
    }

    [Fact]
    public void ElapsedMs_IsDefaultZero()
    {
        var chunk = new TranslationChunk();
        Assert.Equal(0, chunk.ElapsedMs);
    }
}
