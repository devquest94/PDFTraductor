namespace PDFTraductor.Api.Services.Concurrency;

public interface IProviderLoadCoordinator
{
    TimeSpan CooldownRemaining { get; }
    bool ShouldPauseNewChunks { get; }
    int Provider429Count { get; }
    int Provider529Count { get; }
    int Provider5xxCount { get; }
    int ProviderOverloadEvents { get; }
    int ProviderRateLimitEvents { get; }
    int ProviderCooldownCount { get; }
    DateTime? LastOverloadAtUtc { get; }

    bool Report(ProviderLoadSignalKind kind, DateTime utcNow);
    void Reset();
}

public sealed class ProviderLoadCoordinator : IProviderLoadCoordinator
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cooldown;

    private long _429Count;
    private long _529Count;
    private long _5xxCount;
    private long _overloadEvents;
    private long _rateLimitEvents;
    private long _cooldownCount;
    private DateTime? _lastOverloadAtUtc;
    private DateTime? _cooldownUntilUtc;

    public ProviderLoadCoordinator(TimeProvider timeProvider, TimeSpan? cooldown = null)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (cooldown is { } c && c < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldown), "Cooldown must be non-negative.");
        }
        _cooldown = cooldown ?? DefaultCooldown;
    }

    public TimeSpan CooldownRemaining
    {
        get
        {
            if (_cooldownUntilUtc is null)
            {
                return TimeSpan.Zero;
            }
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var remaining = _cooldownUntilUtc.Value - nowUtc;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public bool ShouldPauseNewChunks => CooldownRemaining > TimeSpan.Zero;

    public int Provider429Count => (int)Volatile.Read(ref _429Count);
    public int Provider529Count => (int)Volatile.Read(ref _529Count);
    public int Provider5xxCount => (int)Volatile.Read(ref _5xxCount);
    public int ProviderOverloadEvents => (int)Volatile.Read(ref _overloadEvents);
    public int ProviderRateLimitEvents => (int)Volatile.Read(ref _rateLimitEvents);
    public int ProviderCooldownCount => (int)Volatile.Read(ref _cooldownCount);
    public DateTime? LastOverloadAtUtc => _lastOverloadAtUtc;

    public bool Report(ProviderLoadSignalKind kind, DateTime utcNow)
    {
        switch (kind)
        {
            case ProviderLoadSignalKind.RateLimit:
                Interlocked.Increment(ref _429Count);
                Interlocked.Increment(ref _rateLimitEvents);
                return ApplyRateLimitCooldown(utcNow);
            case ProviderLoadSignalKind.Overloaded:
                Interlocked.Increment(ref _529Count);
                Interlocked.Increment(ref _overloadEvents);
                _lastOverloadAtUtc = utcNow;
                return ApplyOverloadCooldown(utcNow);
            case ProviderLoadSignalKind.Server5xx:
                Interlocked.Increment(ref _5xxCount);
                return false;
            default:
                return false;
        }
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _429Count, 0);
        Interlocked.Exchange(ref _529Count, 0);
        Interlocked.Exchange(ref _5xxCount, 0);
        Interlocked.Exchange(ref _overloadEvents, 0);
        Interlocked.Exchange(ref _rateLimitEvents, 0);
        Interlocked.Exchange(ref _cooldownCount, 0);
        _lastOverloadAtUtc = null;
        _cooldownUntilUtc = null;
    }

    private bool ApplyOverloadCooldown(DateTime utcNow)
    {
        return ApplyCooldown(utcNow);
    }

    private bool ApplyRateLimitCooldown(DateTime utcNow)
    {
        return ApplyCooldown(utcNow);
    }

    private bool ApplyCooldown(DateTime utcNow)
    {
        var newUntil = utcNow + _cooldown;
        var prev = _cooldownUntilUtc;
        if (prev is null || prev.Value <= utcNow)
        {
            Interlocked.Increment(ref _cooldownCount);
            _cooldownUntilUtc = newUntil;
            return true;
        }

        if (newUntil > prev.Value)
        {
            _cooldownUntilUtc = newUntil;
        }
        return false;
    }
}
