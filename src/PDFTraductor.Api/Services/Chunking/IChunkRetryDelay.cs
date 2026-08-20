namespace PDFTraductor.Api.Services.Chunking;

public interface IChunkRetryDelay
{
    TimeSpan ComputeDelay(int attemptNumber);
    Task WaitAsync(int attemptNumber, CancellationToken cancellationToken);
}

public sealed class ExponentialJitterChunkRetryDelay : IChunkRetryDelay
{
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly Func<double> _randomSource;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleeper;

    public ExponentialJitterChunkRetryDelay(TimeSpan baseDelay, TimeSpan? maxDelay = null, Func<double>? randomSource = null, Func<TimeSpan, CancellationToken, Task>? sleeper = null)
    {
        if (baseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be non-negative.");
        }

        _baseDelay = baseDelay;
        _maxDelay = maxDelay ?? TimeSpan.FromMinutes(2);
        _randomSource = randomSource ?? DefaultRandomSource;
        _sleeper = sleeper ?? DefaultSleepAsync;
    }

    public TimeSpan ComputeDelay(int attemptNumber)
    {
        if (attemptNumber < 1)
        {
            attemptNumber = 1;
        }

        var exponential = _baseDelay.TotalMilliseconds * Math.Pow(2, attemptNumber - 1);
        var capped = Math.Min(exponential, _maxDelay.TotalMilliseconds);
        var jitterFactor = 0.5 + _randomSource() * 0.5;
        var jittered = capped * jitterFactor;
        if (jittered < 0) jittered = 0;
        return TimeSpan.FromMilliseconds(jittered);
    }

    public Task WaitAsync(int attemptNumber, CancellationToken cancellationToken)
    {
        var delay = ComputeDelay(attemptNumber);
        if (delay <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }
        return _sleeper(delay, cancellationToken);
    }

    private static double DefaultRandomSource() => Random.Shared.NextDouble();

    private static Task DefaultSleepAsync(TimeSpan delay, CancellationToken cancellationToken)
        => delay <= TimeSpan.Zero
            ? Task.CompletedTask
            : Task.Delay(delay, cancellationToken);
}
