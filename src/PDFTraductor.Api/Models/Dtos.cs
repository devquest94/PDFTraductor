namespace PDFTraductor.Api.Models;

public sealed class TranslationResponse
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string? Error { get; set; }
}

public sealed class TranslationJobView
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = string.Empty;
    public string TargetLanguage { get; set; } = string.Empty;
    public string? Pages { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? OutputFileName { get; set; }
    public string? Error { get; set; }

    public bool? ChunkingEnabled { get; set; }
    public int? ChunkSizePages { get; set; }
    public int? TotalChunks { get; set; }
    public int CompletedChunks { get; set; }
    public int FailedChunks { get; set; }
    public int CancelledChunks { get; set; }
    public int? CurrentChunk { get; set; }
    public int? RequestedPages { get; set; }
    public int CompletedPages { get; set; }
    public double OverallProgressPercent { get; set; }
    public long ActiveProcessingElapsedMs { get; set; }
    public long MergeElapsedMs { get; set; }
    public long SliceElapsedMs { get; set; }
    public int RetriedChunks { get; set; }
    public bool ChunkingApplied { get; set; }
    public int PhysicalSlicesCreated { get; set; }
}