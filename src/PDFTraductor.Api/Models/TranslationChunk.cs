using System.Text.Json.Serialization;
using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Api.Models;

public enum TranslationChunkStatus
{
    Pending,
    Preparing,
    Processing,
    Completed,
    Failed,
    Cancelled,
    OriginalPassthrough
}

public sealed class TranslationChunk
{
    public string Id { get; set; } = string.Empty;

    public int ChunkIndex { get; set; }

    [JsonIgnore]
    public int Index => ChunkIndex;

    public int OriginalStartPage { get; set; }

    public int OriginalEndPage { get; set; }

    public int PageCount => Math.Max(0, OriginalEndPage - OriginalStartPage + 1);

    [JsonIgnore]
    public PageRange PageRange => new(OriginalStartPage, OriginalEndPage);

    public TranslationChunkStatus Status { get; set; } = TranslationChunkStatus.Pending;

    public int AttemptCount { get; set; }

    [JsonIgnore]
    public int Attempts => AttemptCount;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public long ElapsedMs { get; set; }

    public string? InputPath { get; set; }

    public string? OutputPath { get; set; }

    public string? LastError { get; set; }

    [JsonIgnore]
    public string? Error => LastError;

    public int? ExitCode { get; set; }

    public int? PagesCompletedObserved { get; set; }

    public double? LastObservedPhaseProgress { get; set; }

    public long? OutputSizeBytes { get; set; }

    public long? PeakWorkingSetMb { get; set; }

    public long? CpuTimeMs { get; set; }

    public double? PagesPerMinute { get; set; }

    public long? InputBytes { get; set; }

    public int? OutputBytes { get; set; }

    [JsonIgnore]
    public TimeSpan? Duration => StartedAt.HasValue && CompletedAt.HasValue
        ? CompletedAt.Value - StartedAt.Value
        : null;

    [JsonIgnore]
    public bool IsTerminal => Status is TranslationChunkStatus.Completed
        or TranslationChunkStatus.Failed
        or TranslationChunkStatus.Cancelled
        or TranslationChunkStatus.OriginalPassthrough;
}
