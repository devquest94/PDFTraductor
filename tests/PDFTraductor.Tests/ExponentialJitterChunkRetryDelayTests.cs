using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class ExponentialJitterChunkRetryDelayTests
{
    [Fact]
    public void Constructor_RejectsNegativeBase()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExponentialJitterChunkRetryDelay(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void ComputeDelay_AttemptOne_AroundBaseWithJitterFloor()
    {
        var sut = new ExponentialJitterChunkRetryDelay(
            TimeSpan.FromSeconds(2),
            maxDelay: TimeSpan.FromMinutes(2),
            randomSource: () => 0.0);
        var delay = sut.ComputeDelay(1);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), delay);
    }

    [Fact]
    public void ComputeDelay_DoublesExponentially()
    {
        var sut = new ExponentialJitterChunkRetryDelay(
            TimeSpan.FromSeconds(1),
            maxDelay: TimeSpan.FromMinutes(5),
            randomSource: () => 1.0);
        var first = sut.ComputeDelay(1);
        var second = sut.ComputeDelay(2);
        var third = sut.ComputeDelay(3);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), first);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), second);
        Assert.Equal(TimeSpan.FromMilliseconds(4000), third);
    }

    [Fact]
    public void ComputeDelay_CappedAtMaxDelay()
    {
        var sut = new ExponentialJitterChunkRetryDelay(
            TimeSpan.FromSeconds(1),
            maxDelay: TimeSpan.FromSeconds(2),
            randomSource: () => 1.0);
        var huge = sut.ComputeDelay(20);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), huge);
    }

    [Fact]
    public async Task WaitAsync_InvokesSleeper_WithComputedDelay()
    {
        var captured = new List<TimeSpan>();
        var deterministicRandom = 0.75;
        var sut = new ExponentialJitterChunkRetryDelay(
            TimeSpan.FromSeconds(2),
            maxDelay: TimeSpan.FromMinutes(2),
            randomSource: () => deterministicRandom,
            sleeper: (delay, _) =>
            {
                captured.Add(delay);
                return Task.CompletedTask;
            });
        await sut.WaitAsync(1, CancellationToken.None);
        Assert.Single(captured);
        var expected = TimeSpan.FromMilliseconds(2000 * (0.5 + deterministicRandom * 0.5));
        Assert.Equal(expected, captured[0]);
    }

    [Fact]
    public async Task WaitAsync_ZeroDelay_SkipsSleeper()
    {
        var called = false;
        var sut = new ExponentialJitterChunkRetryDelay(
            TimeSpan.Zero,
            sleeper: (_, _) =>
            {
                called = true;
                return Task.CompletedTask;
            });
        await sut.WaitAsync(1, CancellationToken.None);
        Assert.False(called);
    }
}
