using System.Collections.Concurrent;

namespace PDFTraductor.Api.Services.Concurrency;

public sealed record ProviderLoadEventSnapshot(
    int Provider429Count,
    int Provider529Count,
    int Provider5xxCount,
    int ProviderOverloadEvents,
    int ProviderRateLimitEvents,
    int ProviderCooldownCount,
    DateTime? LastOverloadAtUtc)
{
    public static ProviderLoadEventSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, null);
}

public interface IProviderLoadEventRecorder
{
    void RecordSignal(Guid jobId, ProviderLoadSignalKind kind, DateTime utcNow);
    ProviderLoadEventSnapshot GetSnapshot(Guid jobId);
    void Reset(Guid jobId);
}

public sealed class ProviderLoadEventRecorder : IProviderLoadEventRecorder
{
    private readonly ConcurrentDictionary<Guid, ProviderLoadEventState> _states = new();

    public void RecordSignal(Guid jobId, ProviderLoadSignalKind kind, DateTime utcNow)
    {
        var state = _states.GetOrAdd(jobId, _ => new ProviderLoadEventState());
        lock (state.SyncRoot)
        {
            switch (kind)
            {
                case ProviderLoadSignalKind.RateLimit:
                    Interlocked.Increment(ref state.Provider429Count);
                    Interlocked.Increment(ref state.ProviderRateLimitEvents);
                    Interlocked.Increment(ref state.ProviderCooldownCount);
                    state.LastOverloadAtUtc = utcNow;
                    break;
                case ProviderLoadSignalKind.Overloaded:
                    Interlocked.Increment(ref state.Provider529Count);
                    Interlocked.Increment(ref state.ProviderOverloadEvents);
                    Interlocked.Increment(ref state.ProviderCooldownCount);
                    state.LastOverloadAtUtc = utcNow;
                    break;
                case ProviderLoadSignalKind.Server5xx:
                    Interlocked.Increment(ref state.Provider5xxCount);
                    break;
            }
        }
    }

    public ProviderLoadEventSnapshot GetSnapshot(Guid jobId)
    {
        if (_states.TryGetValue(jobId, out var state))
        {
            lock (state.SyncRoot)
            {
                return new ProviderLoadEventSnapshot(
                    state.Provider429Count,
                    state.Provider529Count,
                    state.Provider5xxCount,
                    state.ProviderOverloadEvents,
                    state.ProviderRateLimitEvents,
                    state.ProviderCooldownCount,
                    state.LastOverloadAtUtc);
            }
        }
        return ProviderLoadEventSnapshot.Empty;
    }

    public void Reset(Guid jobId)
    {
        _states.TryRemove(jobId, out _);
    }

    private sealed class ProviderLoadEventState
    {
        public readonly object SyncRoot = new();
        public int Provider429Count;
        public int Provider529Count;
        public int Provider5xxCount;
        public int ProviderOverloadEvents;
        public int ProviderRateLimitEvents;
        public int ProviderCooldownCount;
        public DateTime? LastOverloadAtUtc;
    }
}
