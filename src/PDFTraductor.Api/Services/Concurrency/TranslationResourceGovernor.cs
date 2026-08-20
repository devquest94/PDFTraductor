using System.Threading;

namespace PDFTraductor.Api.Services.Concurrency;

public sealed class TranslationResourceGovernor : ITranslationResourceGovernor, IDisposable
{
    private readonly SemaphoreSlim _semaphore;
    private int _capacity;
    private int _disposed;

    public TranslationResourceGovernor(int maxConcurrent)
    {
        if (maxConcurrent < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrent),
                "maxConcurrent must be >= 1.");
        }

        _capacity = maxConcurrent;
        _semaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    public int Capacity => Volatile.Read(ref _capacity);

    public int Available
    {
        get
        {
            ThrowIfDisposed();
            return Math.Max(0, _semaphore.CurrentCount);
        }
    }

    public int InFlight
    {
        get
        {
            ThrowIfDisposed();
            return Math.Max(0, Capacity - Available);
        }
    }

    public ITranslationResourceLease Acquire(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        try
        {
            _semaphore.Wait(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(TranslationResourceGovernor));
        }

        return new Lease(this);
    }

    public async ValueTask<ITranslationResourceLease> AcquireAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        try
        {
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(TranslationResourceGovernor));
        }

        ThrowIfDisposed();
        return new Lease(this);
    }

    public bool TryAcquire(out ITranslationResourceLease? lease)
    {
        ThrowIfDisposed();
        if (_semaphore.Wait(0))
        {
            lease = new Lease(this);
            return true;
        }

        lease = null;
        return false;
    }

    private void Release()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _semaphore.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _semaphore.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TranslationResourceGovernor));
        }
    }

    private sealed class Lease : ITranslationResourceLease
    {
        private readonly TranslationResourceGovernor _owner;
        private int _released;

        internal Lease(TranslationResourceGovernor owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
