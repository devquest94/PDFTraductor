using Microsoft.Extensions.Logging;
using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services.Chunking;

public sealed class ChunkWorkerPool : IChunkWorkerPool
{
    private readonly ILogger<ChunkWorkerPool> _logger;

    public ChunkWorkerPool(ILogger<ChunkWorkerPool> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<int> RunAsync(
        IReadOnlyList<TranslationChunk> chunks,
        Func<TranslationChunk, CancellationToken, Task<ChunkExecutionResult>> executor,
        int maxParallel,
        CancellationToken ct)
    {
        if (chunks is null) throw new ArgumentNullException(nameof(chunks));
        if (executor is null) throw new ArgumentNullException(nameof(executor));
        if (chunks.Count == 0) return 0;

        var effectiveParallel = Math.Max(1, maxParallel);
        using var semaphore = new SemaphoreSlim(effectiveParallel, effectiveParallel);
        var fatalSeen = 0;
        var executedCount = 0;

        var tasks = new Task[chunks.Count];
        for (var i = 0; i < chunks.Count; i++)
        {
            var capturedChunk = chunks[i];
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    if (Volatile.Read(ref fatalSeen) != 0 || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    var result = await executor(capturedChunk, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref executedCount);
                    if (result.Outcome == ChunkExecutionOutcome.Fatal)
                    {
                        Interlocked.Exchange(ref fatalSeen, 1);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "ChunkWorkerPool.WorkerFailure Chunk={Chunk}",
                        capturedChunk.ChunkIndex);
                    Interlocked.Exchange(ref fatalSeen, 1);
                }
                finally
                {
                    semaphore.Release();
                }
            }, CancellationToken.None);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }

        return Volatile.Read(ref executedCount);
    }
}
