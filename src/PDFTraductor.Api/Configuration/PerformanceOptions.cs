namespace PDFTraductor.Api.Configuration;

public sealed class PerformanceOptions
{
    public const string SectionName = "Performance";

    /// <summary>
    /// When true, the engine records per-phase timings and emits a final
    /// <c>[perf]</c> summary log line on disposal. Disable in environments
    /// where logging is expensive.
    /// </summary>
    public bool EnablePerformanceMetrics { get; set; } = true;

    /// <summary>
    /// Optional directory where benchmark results are appended as one JSON
    /// line per run. Created on first use. <c>null</c> disables persistence.
    /// </summary>
    public string? BenchmarkLogPath { get; set; } = "data/performance/translation-benchmarks.jsonl";
}
