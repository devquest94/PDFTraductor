using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services.Chunking;

public sealed class JobAggregateMetrics
{
    private int _activeChunks;
    private int _maxActiveChunks;
    private int _activePdf2Zh;
    private int _maxActivePdf2Zh;

    public JobAggregateMetrics(int initialMaxConcurrentChunks = 0, int initialMaxPdf2ZhProcesses = 0)
    {
        if (initialMaxConcurrentChunks > 0) _maxActiveChunks = initialMaxConcurrentChunks;
        if (initialMaxPdf2ZhProcesses > 0) _maxActivePdf2Zh = initialMaxPdf2ZhProcesses;
    }

    public int ActiveChunks => Volatile.Read(ref _activeChunks);

    public int ActivePdf2ZhProcesses => Volatile.Read(ref _activePdf2Zh);

    public int MaxObservedConcurrentChunks => Volatile.Read(ref _maxActiveChunks);

    public int MaxObservedPdf2ZhProcesses => Volatile.Read(ref _maxActivePdf2Zh);

    public IDisposable TrackChunk()
    {
        var current = Interlocked.Increment(ref _activeChunks);
        UpdateMax(ref _maxActiveChunks, current);
        return new ChunkScope(this);
    }

    public IDisposable TrackPdf2ZhProcess()
    {
        var current = Interlocked.Increment(ref _activePdf2Zh);
        UpdateMax(ref _maxActivePdf2Zh, current);
        return new ProcessScope(this);
    }

    public void SyncToRecord(JobRecord job)
    {
        if (job is null) return;
        var chunks = Volatile.Read(ref _maxActiveChunks);
        if (chunks > job.MaxObservedConcurrentChunks)
        {
            job.MaxObservedConcurrentChunks = chunks;
        }
        var processes = Volatile.Read(ref _maxActivePdf2Zh);
        if (processes > job.MaxObservedPdf2ZhProcesses)
        {
            job.MaxObservedPdf2ZhProcesses = processes;
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int snapshot;
        do
        {
            snapshot = Volatile.Read(ref target);
            if (candidate <= snapshot) return;
        } while (Interlocked.CompareExchange(ref target, candidate, snapshot) != snapshot);
    }

    private sealed class ChunkScope : IDisposable
    {
        private readonly JobAggregateMetrics _owner;
        private int _disposed;

        internal ChunkScope(JobAggregateMetrics owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref _owner._activeChunks);
            }
        }
    }

    private sealed class ProcessScope : IDisposable
    {
        private readonly JobAggregateMetrics _owner;
        private int _disposed;

        internal ProcessScope(JobAggregateMetrics owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref _owner._activePdf2Zh);
            }
        }
    }
}