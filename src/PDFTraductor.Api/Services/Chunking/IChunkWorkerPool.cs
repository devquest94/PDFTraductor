using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services.Chunking;

public interface IChunkWorkerPool
{
    Task<int> RunAsync(
        IReadOnlyList<TranslationChunk> chunks,
        Func<TranslationChunk, CancellationToken, Task<ChunkExecutionResult>> executor,
        int maxParallel,
        CancellationToken ct);
}
