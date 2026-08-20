using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services.Preservation;
using PDFTraductor.Api.Services.Progress;

namespace PDFTraductor.Api.Services;

public interface IPdfArgumentBuilder
{
    IReadOnlyList<string> BuildArguments(TranslationRequestFields fields);
    string ComposeCommandLine(IReadOnlyList<string> arguments);
}

public sealed class TranslationRequestFields
{
    public string InputPath { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = "en";
    public string TargetLanguage { get; set; } = "es";
    public string? Pages { get; set; }
    public int Threads { get; set; } = 4;
    public string Service { get; set; } = "openailiked";
    public string PromptPath { get; set; } = "tools/prompts/translation-prompt.txt";
    public TechnicalContentPreservationOptions? Preservation { get; set; }
    public bool SkipSubsetFonts { get; set; }
    /// <summary>
    /// When true, the engine emits <c>--ignore-cache</c> on the pdf2zh
    /// command line so cached translations are bypassed. Defaults to false
    /// (cache enabled) in production. Bench harness sets it to true on
    /// every A/B/C run so cache hits do not contaminate the comparison.
    /// </summary>
    public bool IgnoreTranslationCache { get; set; }
    /// <summary>
    /// When true, <see cref="InputPath"/> already points at a fully
    /// prepared (already-sliced) PDF and the engine MUST NOT pass
    /// <c>-p</c> to pdf2zh AND MUST NOT call PhysicalPageSlicingService
    /// (the input is already a minimal document containing exactly the
    /// pages to translate). This is the contract the chunked engine
    /// relies on for chunk-by-chunk execution.
    /// </summary>
    public bool PreparedInput { get; set; }
    /// <summary>
    /// When set on a prepared (already-sliced) input, overrides the
    /// physical input page count used by the performance recorder. The
    /// chunked engine sets this to the chunk's <see cref="Models.TranslationChunk.PageCount"/>
    /// so the report reflects the true size of the sliced PDF handed to
    /// pdf2zh (not the count of resolved pages, which is empty in the
    /// prepared path).
    /// </summary>
    public int? PhysicalInputPages { get; set; }
    /// <summary>
    /// Optional callback fired by the engine for every parsed progress
    /// sample coming from stdout/stderr. The reporter is invoked
    /// synchronously on the reader thread; receivers must be thread-safe.
    /// Exceptions thrown by the reporter are swallowed by the engine so
    /// the subprocess reader pipeline keeps draining. Non-serializable:
    /// never round-tripped through the json job store.
    /// </summary>
    [JsonIgnore]
    public Action<Pdf2ZhProgressSample>? ProgressReporter { get; set; }
    /// <summary>
    /// Optional rich context describing the role of the current call
    /// inside a chunked engine. <c>null</c> in the single-document fast
    /// path. The inner engine only reads this to enrich the heartbeat log
    /// line; it does not change process behaviour.
    /// </summary>
    [JsonIgnore]
    public ChunkProgressContext? ChunkContext { get; set; }
}

public sealed record ChunkProgressContext(
    int ChunkIndex,
    int TotalChunks,
    int RequestedPages,
    Func<int?>? CompletedPagesAccessor);

public sealed class PdfArgumentBuilder : IPdfArgumentBuilder
{
    private readonly IVCharProfileFactory _vcharProfileFactory;

    public PdfArgumentBuilder()
        : this(new VCharProfileFactory())
    {
    }

    public PdfArgumentBuilder(IVCharProfileFactory vcharProfileFactory)
    {
        _vcharProfileFactory = vcharProfileFactory ?? throw new ArgumentNullException(nameof(vcharProfileFactory));
    }

    public IReadOnlyList<string> BuildArguments(TranslationRequestFields fields)
    {
        if (fields is null)
        {
            throw new ArgumentNullException(nameof(fields));
        }

        if (string.IsNullOrWhiteSpace(fields.InputPath))
        {
            throw new ArgumentException("Input path is required.", nameof(fields));
        }

        if (string.IsNullOrWhiteSpace(fields.OutputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(fields));
        }

        if (string.IsNullOrWhiteSpace(fields.PromptPath))
        {
            throw new ArgumentException("Prompt path is required.", nameof(fields));
        }

        var args = new List<string>
        {
            fields.InputPath,
            "-li", fields.SourceLanguage,
            "-lo", fields.TargetLanguage,
            "-s", fields.Service,
            "-o", fields.OutputDirectory,
            "-t", fields.Threads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--prompt", fields.PromptPath
        };

        if (!string.IsNullOrWhiteSpace(fields.Pages))
        {
            args.Add("-p");
            args.Add(fields.Pages);
        }

        if (fields.SkipSubsetFonts)
        {
            args.Add("--skip-subset-fonts");
        }

        if (fields.IgnoreTranslationCache)
        {
            args.Add("--ignore-cache");
        }

        AppendPreservationFlags(args, fields.Preservation);

        return new ReadOnlyCollection<string>(args);
    }

    public string ComposeCommandLine(IReadOnlyList<string> arguments)
    {
        return string.Join(" ", arguments.Select(QuoteForLog));
    }

    private void AppendPreservationFlags(List<string> args, TechnicalContentPreservationOptions? preservation)
    {
        if (preservation is null || !preservation.Enabled)
        {
            return;
        }

        var technicalCombined = preservation.PreserveTechnicalContent
            ? CombinePatterns(preservation.PreservedTechnicalFontPatterns)
            : string.Empty;

        var formulaCombined = preservation.PreserveFormulas
            ? CombinePatterns(preservation.PreservedFormulaFontPatterns)
            : string.Empty;

        var fontArgument = string.IsNullOrEmpty(technicalCombined) && string.IsNullOrEmpty(formulaCombined)
            ? string.Empty
            : string.IsNullOrEmpty(technicalCombined)
                ? formulaCombined
                : string.IsNullOrEmpty(formulaCombined)
                    ? technicalCombined
                    : technicalCombined + "|" + formulaCombined;

        if (!string.IsNullOrEmpty(fontArgument))
        {
            args.Add("-f");
            args.Add(fontArgument);
        }

        if (preservation.PreserveFormulas)
        {
            var profileSet = _vcharProfileFactory.Create(preservation.VCharProfile, preservation.PreservedCharacterPatterns);
            var charCombined = CombinePatterns(profileSet.CharacterPatterns);
            if (!string.IsNullOrEmpty(charCombined))
            {
                args.Add("-c");
                args.Add(charCombined);
            }
        }
    }

    private static string CombinePatterns(IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return string.Empty;
        }

        // Deduplicate by exact string match (case-sensitive) so the resulting
        // OR-group sent to pdf2zh as a single -f/-c argument does not contain
        // repeated patterns. This is defensive: even if defaults and
        // configuration sources both end up populating the property and the
        // IConfiguration binder appends rather than replaces (which is the
        // current behavior for List<string>), the produced regex is always
        // well-formed.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new System.Text.StringBuilder();
        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (!seen.Add(pattern))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('|');
            }

            sb.Append(pattern);
        }

        return sb.ToString();
    }

    private static string QuoteForLog(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        if (value.Any(char.IsWhiteSpace) || value.Contains('"'))
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        return value;
    }
}
