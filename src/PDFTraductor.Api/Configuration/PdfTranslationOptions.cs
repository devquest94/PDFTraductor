namespace PDFTraductor.Api.Configuration;

public sealed class PdfTranslationOptions
{
    public const string SectionName = "PdfTranslation";

    public string Pdf2ZhExecutable { get; set; } = "tools/pdf2zh/build/pdf2zh.exe";

    public string InputDirectory { get; set; } = "data/input";

    public string JobsDirectory { get; set; } = "data/jobs";

    public string OutputDirectory { get; set; } = "data/output";

    public string PromptPath { get; set; } = "tools/prompts/translation-prompt.txt";

    public string GlossaryPath { get; set; } = "tools/prompts/technical-glossary.txt";

    public int MaxPdfSizeMB { get; set; } = 500;

    public int Threads { get; set; } = 4;

    public int ProcessTimeoutMinutes { get; set; } = 120;

    public int QueueCapacity { get; set; } = 16;

    public string TranslationService { get; set; } = "openailiked";

    public int ProgressHeartbeatSeconds { get; set; } = 10;

    public bool StreamPdf2ZhOutputToConsole { get; set; } = true;

    public int MaxCapturedStdoutLines { get; set; } = 200;

    public int MaxCapturedStderrLines { get; set; } = 300;

    /// <summary>
    /// When true, a job requesting a strict subset of pages is processed
    /// against a minimal PDF containing only those pages (structural copy
    /// via PDFsharp; no rasterization). pdf2zh then receives a smaller
    /// document and produces a smaller output. When false, pdf2zh
    /// receives the full document and the <c>-p</c> argument is used
    /// (legacy behaviour).
    /// </summary>
    public bool EnablePhysicalPageSlicing { get; set; } = true;

    /// <summary>
    /// Passes <c>--skip-subset-fonts</c> to pdf2zh, which avoids the
    /// font-subsetting pass and can substantially reduce wall-clock
    /// time at the cost of larger output files. Disabled by default
    /// because most users want the smaller, subset-embedded outputs.
    /// </summary>
    public bool SkipSubsetFonts { get; set; } = false;

    /// <summary>
    /// Maximum number of pdf2zh subprocesses that may run in parallel for
    /// the same job. Always clamped to 1 in this MVP because parallel
    /// pdf2zh invocations can quickly oversubscribe CPU and RAM.
    /// </summary>
    public int MaxConcurrentPdf2ZhProcesses { get; set; } = 1;

    public ChunkingOptions Chunking { get; set; } = new();

    public int ChunkSizePages
    {
        get => Chunking.ChunkSizePages;
        set => Chunking.ChunkSizePages = value;
    }

    public int MaxConcurrentTranslationChunks
    {
        get => Chunking.MaxConcurrentChunks;
        set => Chunking.MaxConcurrentChunks = value;
    }

    public void Validate()
    {
        if (Threads < 1)
        {
            throw new InvalidOperationException("PdfTranslation:Threads must be >= 1.");
        }
        if (MaxConcurrentPdf2ZhProcesses < 1)
        {
            throw new InvalidOperationException("PdfTranslation:MaxConcurrentPdf2ZhProcesses must be >= 1.");
        }
        Chunking.Validate();
    }
}
