namespace PDFTraductor.Api.Services;

/// <summary>
/// Result of a single translation run, suitable for JSONL benchmark
/// persistence. Holds ONLY summary metrics; no secret, no full process
/// environment, no input/output PDF contents.
/// </summary>
public sealed class TranslationBenchmarkResult
{
    public string ScenarioName { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public Guid? JobId { get; set; }

    /// <summary>
    /// "DryRun" when only the slicing + argument construction path was
    /// measured; "Real" when pdf2zh was actually spawned. The bench marks
    /// itself as DryRun unless `--execute` is passed.
    /// </summary>
    public string ExecutionMode { get; set; } = "DryRun";

    public int InputPages { get; set; }
    public int RequestedPages { get; set; }
    public int PhysicalInputPages { get; set; }

    /// <summary>
    /// Configured value of <c>PdfTranslation:EnablePhysicalPageSlicing</c>.
    /// </summary>
    public bool PhysicalSlicingEnabled { get; set; }

    /// <summary>
    /// Whether the engine actually produced a sliced PDF for this run.
    /// Distinct from <see cref="PhysicalSlicingEnabled"/>: when the user
    /// requests a full-document range or an empty range, the slicer returns
    /// <c>Sliced=false</c> even though slicing is enabled.
    /// </summary>
    public bool PhysicalSlicingApplied { get; set; }

    public bool SkipSubsetFonts { get; set; }

    /// <summary>
    /// Whether the bench passed <c>--ignore-cache</c> to pdf2zh. Always
    /// true for the A/B/C controlled-comparison matrix so cached
    /// translations cannot contaminate the measurement.
    /// </summary>
    public bool IgnoreTranslationCache { get; set; }

    /// <summary>
    /// "Ignored" when <c>--ignore-cache</c> was passed (controlled);
    /// "Enabled" when the engine's production cache was used (realistic
    /// warm runs). Always <c>"Ignored"</c> for the A/B/C comparison.
    /// </summary>
    public string CacheMode => IgnoreTranslationCache ? "Ignored" : "Enabled";

    public int Threads { get; set; }
    public long ElapsedMs { get; set; }
    public long CpuTimeMs { get; set; }
    public long PeakWorkingSetMb { get; set; }
    public long OutputSizeBytes { get; set; }
    public int ExitCode { get; set; }
    public bool Success { get; set; }

    /// <summary>
    /// Pages-per-minute throughput. <c>null</c> in DryRun mode because
    /// no actual translation happened; the engine never produced a real
    /// output. Reading this field in a benchmark JSONL row is a strong
    /// signal that the run was a real translation, not a dry-run.
    /// </summary>
    public double? PagesPerMinute { get; set; }

    public string? ConfigurationSnapshot { get; set; }
    public string? FailureReason { get; set; }
}
