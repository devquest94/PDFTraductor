using PDFTraductor.Api.Services.Concurrency;

namespace PDFTraductor.Tests;

public class TranslationResourceGovernorTests
{
    [Fact]
    public void Ctor_RejectsZeroOrNegativeCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationResourceGovernor(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationResourceGovernor(-1));
    }

    [Fact]
    public void Capacity_ReflectsConfiguredMax()
    {
        using var g = new TranslationResourceGovernor(3);
        Assert.Equal(3, g.Capacity);
        Assert.Equal(3, g.Available);
        Assert.Equal(0, g.InFlight);
    }

    [Fact]
    public void Acquire_DecreasesAvailable_DisposeRestoresIt()
    {
        using var g = new TranslationResourceGovernor(2);

        var lease = g.Acquire(CancellationToken.None);
        Assert.Equal(1, g.Available);
        Assert.Equal(1, g.InFlight);

        lease.Dispose();
        Assert.Equal(2, g.Available);
        Assert.Equal(0, g.InFlight);
    }

    [Fact]
    public async Task AcquireAsync_AllowsUpToCapacity_ThenBlocks()
    {
        using var g = new TranslationResourceGovernor(2);

        await using var l1 = await g.AcquireAsync(CancellationToken.None);
        await using var l2 = await g.AcquireAsync(CancellationToken.None);
        Assert.Equal(0, g.Available);
        Assert.Equal(2, g.InFlight);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var _ = await g.AcquireAsync(cts.Token);
        });

        Assert.Equal(0, g.Available);
    }

    [Fact]
    public async Task Acquire_BlocksUntilReleased_FromAnotherThread()
    {
        using var g = new TranslationResourceGovernor(1);
        using var first = g.Acquire(CancellationToken.None);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitTask = Task.Run(() =>
        {
            tcs.SetResult(true);
            using var second = g.Acquire(CancellationToken.None);
            return second is not null;
        });

        await tcs.Task;
        await Task.Delay(20);
        Assert.False(waitTask.IsCompleted, "Acquire should block until the first lease is disposed.");

        first.Dispose();
        var completed = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(waitTask, completed);
        Assert.True(await waitTask);
    }

    [Fact]
    public async Task AcquireAsync_ReleasesOnDispose_AsyncPath()
    {
        using var g = new TranslationResourceGovernor(1);

        var lease = await g.AcquireAsync(CancellationToken.None);
        Assert.Equal(0, g.Available);

        await lease.DisposeAsync();
        Assert.Equal(1, g.Available);

        await using var next = await g.AcquireAsync(CancellationToken.None);
        Assert.Equal(0, g.Available);
    }

    [Fact]
    public void Lease_DisposeIsIdempotent()
    {
        using var g = new TranslationResourceGovernor(1);
        var lease = g.Acquire(CancellationToken.None);
        Assert.Equal(0, g.Available);

        lease.Dispose();
        lease.Dispose();
        lease.Dispose();

        Assert.Equal(1, g.Available);
    }

    [Fact]
    public async Task Lease_DisposeAsyncIsIdempotent()
    {
        using var g = new TranslationResourceGovernor(1);
        var lease = await g.AcquireAsync(CancellationToken.None);
        Assert.Equal(0, g.Available);

        await lease.DisposeAsync();
        await lease.DisposeAsync();
        await lease.DisposeAsync();

        Assert.Equal(1, g.Available);
    }

    [Fact]
    public void TryAcquire_Succeeds_WhenCapacityAvailable_FailsWhenExhausted()
    {
        using var g = new TranslationResourceGovernor(1);

        Assert.True(g.TryAcquire(out var first));
        Assert.NotNull(first);

        Assert.False(g.TryAcquire(out var second));
        Assert.Null(second);

        first!.Dispose();
        Assert.True(g.TryAcquire(out var third));
        Assert.NotNull(third);
        third!.Dispose();
    }

    [Fact]
    public async Task AcquireAsync_Throws_WhenCancelledBeforeAcquired()
    {
        using var g = new TranslationResourceGovernor(1);
        using var held = g.Acquire(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var _ = await g.AcquireAsync(cts.Token);
        });

        Assert.Equal(0, g.Available);
    }

    [Fact]
    public void Acquire_Throws_WhenCancelledBeforeAcquired()
    {
        using var g = new TranslationResourceGovernor(1);
        using var held = g.Acquire(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            g.Acquire(cts.Token));

        Assert.Equal(0, g.Available);
    }

    [Fact]
    public async Task MaxConcurrentPdf2ZhProcesses_DrivesGovernorCapacity()
    {
        var options = new PDFTraductor.Api.Configuration.PdfTranslationOptions
        {
            MaxConcurrentPdf2ZhProcesses = 4
        };

        using var g = new TranslationResourceGovernor(options.MaxConcurrentPdf2ZhProcesses);
        Assert.Equal(4, g.Capacity);

        await using var l1 = await g.AcquireAsync(CancellationToken.None);
        await using var l2 = await g.AcquireAsync(CancellationToken.None);
        await using var l3 = await g.AcquireAsync(CancellationToken.None);
        await using var l4 = await g.AcquireAsync(CancellationToken.None);

        Assert.Equal(0, g.Available);
        Assert.Equal(4, g.InFlight);
    }

    [Fact]
    public void Dispose_DisposesSemaphore_AndMakesGovernorUnusable()
    {
        var g = new TranslationResourceGovernor(1);
        g.Dispose();

        Assert.Throws<ObjectDisposedException>(() => g.Acquire(CancellationToken.None));
        Assert.Throws<ObjectDisposedException>(() =>
        {
            g.TryAcquire(out _);
        });

        Assert.Throws<ObjectDisposedException>(() => _ = g.Available);
    }
}
