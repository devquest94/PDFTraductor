namespace PDFTraductor.Api.Services.Concurrency;

public interface ITranslationResourceGovernor
{
    int Capacity { get; }
    int Available { get; }
    int InFlight { get; }

    ITranslationResourceLease Acquire(CancellationToken cancellationToken);

    ValueTask<ITranslationResourceLease> AcquireAsync(CancellationToken cancellationToken);

    bool TryAcquire(out ITranslationResourceLease? lease);
}

public interface ITranslationResourceLease : IDisposable, IAsyncDisposable
{
}
