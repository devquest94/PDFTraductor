using System.Text.Json.Serialization;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Preflight;

namespace PDFTraductor.Api.Models;

public sealed class JobRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public JobStatus Status { get; set; } = JobStatus.Queued;

    public string OriginalFileName { get; set; } = string.Empty;

    public string SourceLanguage { get; set; } = "en";

    public string TargetLanguage { get; set; } = "es";

    public string? Pages { get; set; }

    public string InputFilePath { get; set; } = string.Empty;

    public string? OutputFileName { get; set; }

    public string? OutputFilePath { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public string? Error { get; set; }

    [JsonIgnore]
    public string? StatusDetail { get; set; }

    public int? DocumentPageCount { get; set; }

    public string? DocumentSha256 { get; set; }

    public long? DocumentBytes { get; set; }

    public IReadOnlyList<PageRange>? ChunkPlan { get; set; }

    public int? TotalChunks { get; set; }

    public int CompletedChunks { get; set; }

    public int FailedChunks { get; set; }

    public int CancelledChunks { get; set; }

    public DateTime? ChunksUpdatedAt { get; set; }

    public TranslationChunkProgress? Progress { get; set; }

    public JobConfigSnapshot? ConfigSnapshot { get; set; }

    public string? ComposedPromptPath { get; set; }

    public int? RequestedPages { get; set; }

    public int CompletedPages { get; set; }

    public int? CurrentChunk { get; set; }

    public double OverallProgressPercent { get; set; }

    public bool ChunkingApplied { get; set; }

    public int PhysicalSlicesCreated { get; set; }

    public long ActiveProcessingElapsedMs { get; set; }

    public long MergeElapsedMs { get; set; }

    public long SliceElapsedMs { get; set; }

    public int RetriedChunks { get; set; }

    public long TranslationElapsedMs { get; set; }

    public double? AveragePagesPerMinute { get; set; }

    public double? AverageChunkPagesPerMinute { get; set; }

    public int MaxObservedCompletedPages { get; set; }

    public int MaxObservedConcurrentChunks { get; set; }

    public int MaxObservedPdf2ZhProcesses { get; set; }

    public double? EffectivePagesPerMinute { get; set; }

    public int Provider429Count { get; set; }

    public int Provider529Count { get; set; }

    public int Provider5xxCount { get; set; }

    public int ProviderOverloadEvents { get; set; }

    public int ProviderRateLimitEvents { get; set; }

    public int ProviderCooldownCount { get; set; }

    public DateTime? LastOverloadAtUtc { get; set; }

    public PdfPreflightReport? PreflightReport { get; set; }
}

public sealed class TranslationChunkProgress
{
    public int Total { get; set; }

    public int Completed { get; set; }

    public int Failed { get; set; }

    public int Cancelled { get; set; }

    public int Running { get; set; }

    public int Pending { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class JobConfigSnapshot
{
    public string TranslationService { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public string SourceLanguage { get; set; } = string.Empty;

    public string TargetLanguage { get; set; } = string.Empty;

    public bool ChunkingEnabled { get; set; }

    public int ChunkSizePages { get; set; }

    public int MaxConcurrentChunks { get; set; }

    public int MaxChunkAttempts { get; set; }

    public int RetryBaseDelaySeconds { get; set; }

    public bool ResumeIncompleteJobs { get; set; }

    public bool DeleteChunkInputsAfterSuccess { get; set; }

    public bool DeleteChunkOutputsAfterMerge { get; set; }

    public int Threads { get; set; }

    public bool SkipSubsetFonts { get; set; }

    public string PromptPath { get; set; } = string.Empty;

    public string? PromptHash { get; set; }

    public string? BasePromptSha256 { get; set; }

    public string? GlossarySha256 { get; set; }

    public string? ComposedPromptSha256 { get; set; }

    public long? PromptCharacters { get; set; }

    public long? PromptUtf8Bytes { get; set; }

    public bool PreservationEnabled { get; set; }

    public int PreservationTechnicalPatternCount { get; set; }

    public int PreservationFormulaPatternCount { get; set; }

    public int PreservationCharacterPatternCount { get; set; }

    public int PreserveOriginalPageRangesCount { get; set; }
}
