namespace PDFTraductor.Api.Services.Chunking;

public enum ChunkExecutionOutcome
{
    Completed,
    Skipped,
    Cancelled,
    Exhausted,
    Fatal
}

public sealed record ChunkExecutionResult(
    ChunkExecutionOutcome Outcome,
    string? OutputPath,
    string? ErrorDetail);
