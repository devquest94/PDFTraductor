using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Subprocess;

namespace PDFTraductor.Benchmarks;

/// <summary>
/// Standalone performance harness for PDFTraductor. Operates in DRY-RUN
/// mode by default: it loads the input PDF, runs physical pre-slicing,
/// builds the EXACT same <see cref="ProcessStartInfo"/> the production
/// engine uses, and emits a <see cref="TranslationBenchmarkResult"/>
/// JSONL row. CpuTime/PeakRAM/OutputSize/PagesPerMinute are NOT measured
/// in dry-run because no subprocess was actually spawned. Pass
/// <c>--execute</c> to also start pdf2zh and measure end-to-end
/// CpuTime + PeakRAM + OutputSize + PagesPerMinute.
///
/// Secrets are read from the SAME User Secrets store that
/// PDFTraductor.Api uses (via the <c>UserSecretsIdAttribute</c> on the
/// API's entry assembly), so no env-var copying is needed.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var opts = CliOptions.Parse(args);
        if (opts.Help)
        {
            PrintUsage();
            return 0;
        }
        if (string.IsNullOrEmpty(opts.InputPdf))
        {
            Console.Error.WriteLine("ERROR: --input is required.");
            PrintUsage();
            return 2;
        }
        if (!File.Exists(opts.InputPdf))
        {
            Console.Error.WriteLine($"ERROR: input PDF not found: {opts.InputPdf}");
            return 2;
        }

        var host = BuildHost(opts);
        await host.StartAsync();
        try
        {
            var result = await RunScenarioAsync(host.Services, opts);
            PrintResult(result);
            await AppendBenchmarkLog(opts.BenchmarkLogPath, result);
            return result.Success ? 0 : 1;
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static IHost BuildHost(CliOptions opts)
    {
        var builder = Host.CreateDefaultBuilder();
        builder.ConfigureAppConfiguration(cfg =>
        {
            // Resolve User Secrets via the [UserSecretsId] attribute on the
            // API assembly. This way the bench reads from the same store as
            // the API without hardcoding the GUID, which would have to be
            // kept in sync if the API's UserSecretsId ever changes.
            cfg.AddUserSecrets(typeof(MiniMaxOptions).Assembly, optional: true, reloadOnChange: false);
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PdfTranslation:Pdf2ZhExecutable"] = opts.Pdf2ZhExecutable,
                ["PdfTranslation:EnablePhysicalPageSlicing"] = opts.PreSlice.ToString(),
                ["PdfTranslation:SkipSubsetFonts"] = opts.SkipSubsetFonts.ToString(),
                ["PdfTranslation:MaxPdfSizeMB"] = "5000",
                ["PdfTranslation:Threads"] = "4",
                ["PdfTranslation:ProcessTimeoutMinutes"] = "120",
                ["PdfTranslation:StreamPdf2ZhOutputToConsole"] = "false",
                ["PdfTranslation:MaxCapturedStdoutLines"] = "0",
                ["PdfTranslation:MaxCapturedStderrLines"] = "0",
                ["Performance:EnablePerformanceMetrics"] = "false",
                ["MiniMax:BaseUrl"] = "https://api.minimax.io/v1",
                ["MiniMax:DefaultModel"] = "MiniMax-M3",
                ["TechnicalContentPreservation:Enabled"] = "true",
                ["TechnicalContentPreservation:PreserveTechnicalContent"] = "true",
                ["TechnicalContentPreservation:PreserveFormulas"] = "true"
            });
        });
        builder.ConfigureServices((ctx, services) =>
        {
            services.AddOptions<PdfTranslationOptions>().Bind(ctx.Configuration.GetSection(PdfTranslationOptions.SectionName));
            services.AddOptions<MiniMaxOptions>().Bind(ctx.Configuration.GetSection(MiniMaxOptions.SectionName));
            services.AddOptions<TechnicalContentPreservationOptions>().Bind(ctx.Configuration.GetSection(TechnicalContentPreservationOptions.SectionName));
            services.AddOptions<PerformanceOptions>().Bind(ctx.Configuration.GetSection(PerformanceOptions.SectionName));
            services.AddSingleton<ISensitiveValueProvider, EnvironmentSensitiveValueProvider>();
            services.AddSingleton<IPdfArgumentBuilder, PdfArgumentBuilder>();
            services.AddSingleton<IPdf2ZhExecutableResolver, Pdf2ZhExecutableResolver>();
            services.AddSingleton<IPdfPageExtractor, PdfSharpPageExtractor>();
            services.AddSingleton<PhysicalPageSlicingService>();
            services.AddSingleton<ISubprocessStartInfoFactory, SubprocessStartInfoFactory>();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        });
        return builder.Build();
    }

    private static async Task<TranslationBenchmarkResult> RunScenarioAsync(IServiceProvider sp, CliOptions opts)
    {
        var secrets = sp.GetRequiredService<ISensitiveValueProvider>();
        var slicingService = sp.GetRequiredService<PhysicalPageSlicingService>();
        var argumentBuilder = sp.GetRequiredService<IPdfArgumentBuilder>();
        var executableResolver = sp.GetRequiredService<IPdf2ZhExecutableResolver>();
        var subprocessFactory = sp.GetRequiredService<ISubprocessStartInfoFactory>();
        var pdfOptions = sp.GetRequiredService<IOptions<PdfTranslationOptions>>().Value;
        var envReader = BuildEnvReader(secrets);

        var totalInputPages = TryGetPdfPageCount(opts.InputPdf!) ?? 0;
        var requestedPages = ParseRequestedPageCount(opts.Pages);

        var result = new TranslationBenchmarkResult
        {
            ScenarioName = opts.ScenarioName,
            InputPages = totalInputPages,
            RequestedPages = requestedPages,
            PhysicalSlicingEnabled = opts.PreSlice,
        };

        var sw = Stopwatch.StartNew();
        PhysicalSlicingDecision slicing;
        try
        {
            slicing = slicingService.Resolve(Guid.NewGuid(), opts.InputPdf!, opts.Pages, totalInputPages);
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.ElapsedMs = (long)sw.Elapsed.TotalMilliseconds;
            result.ExecutionMode = "DryRun";
            result.Success = false;
            result.FailureReason = ex.Message;
            return result;
        }

        result.PhysicalInputPages = slicing.Sliced ? slicing.ResolvedPages.Count : totalInputPages;
        result.PhysicalSlicingApplied = slicing.Sliced;
        result.ElapsedMs = (long)sw.Elapsed.TotalMilliseconds;

        var executablePath = pdfOptions.Pdf2ZhExecutable;
        if (opts.Execute)
        {
            var resolution = executableResolver.Resolve();
            if (!resolution.Found || resolution.ResolvedPath is null)
            {
                result.ExecutionMode = "Real";
                result.ElapsedMs = (long)sw.Elapsed.TotalMilliseconds;
                result.Success = false;
                result.FailureReason = "pdf2zh executable could not be resolved: " + resolution.Explanation;
                return result;
            }
            executablePath = resolution.ResolvedPath;
        }

        var command = BuildBenchmarkCommand(
            opts,
            slicing,
            pdfOptions,
            argumentBuilder,
            subprocessFactory,
            executablePath,
            envReader);
        var fields = command.Fields;
        var startInfo = command.StartInfo;
        result.SkipSubsetFonts = fields.SkipSubsetFonts;
        result.Threads = fields.Threads;
        result.IgnoreTranslationCache = fields.IgnoreTranslationCache;
        Console.WriteLine($"[args] {argumentBuilder.ComposeCommandLine(startInfo.ArgumentList.ToArray())}");

        if (!opts.Execute)
        {
            result.ExecutionMode = "DryRun";
            result.PagesPerMinute = null;
            result.CpuTimeMs = 0;
            result.PeakWorkingSetMb = 0;
            result.OutputSizeBytes = 0;
            result.Success = true;
            result.FailureReason = null;
            result.ConfigurationSnapshot =
                $"PreSlice={result.PhysicalSlicingEnabled};PhysicalSlicingApplied={result.PhysicalSlicingApplied};SkipSubsetFonts={fields.SkipSubsetFonts};IgnoreCache={fields.IgnoreTranslationCache};Threads={fields.Threads};DryRun=true;Exe={Path.GetFileName(pdfOptions.Pdf2ZhExecutable)}";
            return result;
        }

        result.ExecutionMode = "Real";
        Directory.CreateDirectory(fields.OutputDirectory!);

        var processSw = Stopwatch.StartNew();
        using var process = Process.Start(startInfo)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        var peakRss = process.PeakWorkingSet64;
        var totalCpu = process.TotalProcessorTime;
        processSw.Stop();

        result.ExitCode = process.ExitCode;
        result.CpuTimeMs = (long)totalCpu.TotalMilliseconds;
        result.PeakWorkingSetMb = (long)(peakRss / (1024 * 1024));
        result.ElapsedMs = (long)processSw.Elapsed.TotalMilliseconds;

        // Find the translated output the same way the engine does: a PDF in
        // OutputDirectory whose name (sans extension) matches the input
        // base name, or *-mono.pdf if the base name is unknown.
        var inputBaseName = Path.GetFileNameWithoutExtension(opts.InputPdf!);
        var monoPath = PdfMathTranslateEngine.FindMonoPdf(fields.OutputDirectory!, inputBaseName);
        if (process.ExitCode == 0 && monoPath is not null)
        {
            try
            {
                result.OutputSizeBytes = new FileInfo(monoPath).Length;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"WARN: could not read output size: {ex.Message}");
                result.OutputSizeBytes = 0;
            }
            result.Success = true;
            if (result.RequestedPages > 0)
            {
                result.PagesPerMinute = result.RequestedPages / Math.Max(processSw.Elapsed.TotalMinutes, 0.0001);
            }
        }
        else
        {
            result.Success = false;
            result.OutputSizeBytes = 0;
            result.PagesPerMinute = null;
            result.FailureReason = process.ExitCode == 0
                ? "pdf2zh exited successfully but translated output was not found in '" + fields.OutputDirectory + "'."
                : $"pdf2zh exited with code {process.ExitCode}.";
        }

        result.ConfigurationSnapshot =
            $"PreSlice={result.PhysicalSlicingEnabled};PhysicalSlicingApplied={result.PhysicalSlicingApplied};SkipSubsetFonts={fields.SkipSubsetFonts};IgnoreCache={fields.IgnoreTranslationCache};Threads={fields.Threads};Exe={Path.GetFileName(pdfOptions.Pdf2ZhExecutable)}";
        return result;
    }

    internal static (TranslationRequestFields Fields, ProcessStartInfo StartInfo) BuildBenchmarkCommand(
        CliOptions opts,
        PhysicalSlicingDecision slicing,
        PdfTranslationOptions pdfOptions,
        IPdfArgumentBuilder argumentBuilder,
        ISubprocessStartInfoFactory subprocessFactory,
        string executablePath,
        Func<string, string?> environmentReader)
    {
        var fields = new TranslationRequestFields
        {
            InputPath = slicing.InputPathForPdf2Zh,
            OutputDirectory = Path.Combine(opts.JobsRoot, "bench-" + Guid.NewGuid().ToString("N"), "out"),
            SourceLanguage = "en",
            TargetLanguage = "es",
            Pages = slicing.RemovePageArgument ? null : opts.Pages,
            Threads = pdfOptions.Threads,
            Service = pdfOptions.TranslationService,
            PromptPath = ResolveBenchPromptPath(opts),
            Preservation = new TechnicalContentPreservationOptions(),
            SkipSubsetFonts = opts.SkipSubsetFonts,
            IgnoreTranslationCache = opts.IgnoreCache
        };
        var arguments = argumentBuilder.BuildArguments(fields);
        var startInfo = subprocessFactory.Build(executablePath, arguments, environmentReader);
        return (fields, startInfo);
    }

    private static Func<string, string?> BuildEnvReader(ISensitiveValueProvider secrets)
    {
        var keep = new[] { "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "TMP", "TEMP", "USERPROFILE", "HOME" };
        return key => keep.Contains(key) ? Environment.GetEnvironmentVariable(key) : secrets.GetMiniMaxModel() is { } m && key == "MINIMAX_MODEL" ? m : null;
    }

    private static int? TryGetPdfPageCount(string path)
    {
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch
        {
            return null;
        }
    }

    private static int ParseRequestedPageCount(string? pages)
    {
        if (string.IsNullOrWhiteSpace(pages)) return 0;
        try { return PageRangeParser.Parse(pages).Count; } catch { return 0; }
    }

    private static string ResolveBenchPromptPath(CliOptions opts)
    {
        if (!string.IsNullOrEmpty(opts.PromptPathOverride)) return opts.PromptPathOverride!;
        // Default: walk up to find the repo root (where PDFTraductor.slnx
        // lives), then resolve tools/prompts/translation-prompt.txt.
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PDFTraductor.slnx")))
        {
            dir = dir.Parent;
        }
        var repoRoot = dir?.FullName ?? Directory.GetCurrentDirectory();
        return Path.Combine(repoRoot, "tools", "prompts", "translation-prompt.txt");
    }

    private static void PrintResult(TranslationBenchmarkResult r)
    {
        Console.WriteLine();
        Console.WriteLine("=== benchmark result ===");
        Console.WriteLine($"  Scenario            = {r.ScenarioName}");
        Console.WriteLine($"  ExecutionMode      = {r.ExecutionMode}");
        Console.WriteLine($"  Input pages         = {r.InputPages}");
        Console.WriteLine($"  Requested pages     = {r.RequestedPages}");
        Console.WriteLine($"  Physical pages      = {r.PhysicalInputPages}");
        Console.WriteLine($"  Pre-slice enabled   = {r.PhysicalSlicingEnabled}");
        Console.WriteLine($"  Pre-slice applied   = {r.PhysicalSlicingApplied}");
        Console.WriteLine($"  Skip subset         = {r.SkipSubsetFonts}");
        Console.WriteLine($"  Ignore cache        = {r.IgnoreTranslationCache}");
        Console.WriteLine($"  Cache mode          = {r.CacheMode}");
        Console.WriteLine($"  Threads             = {r.Threads}");
        Console.WriteLine($"  Elapsed             = {r.ElapsedMs} ms");
        Console.WriteLine($"  CPU time            = {r.CpuTimeMs} ms");
        Console.WriteLine($"  Peak RAM            = {r.PeakWorkingSetMb} MB");
        Console.WriteLine($"  Output size         = {r.OutputSizeBytes} bytes");
        Console.WriteLine($"  Exit code           = {r.ExitCode}");
        Console.WriteLine($"  Success             = {r.Success}");
        Console.WriteLine($"  Pages / minute      = {(r.PagesPerMinute is { } ppm ? ppm.ToString("F2") : "<not applicable>")}");
        Console.WriteLine($"  Config              = {r.ConfigurationSnapshot}");
        if (!string.IsNullOrEmpty(r.FailureReason))
        {
            Console.WriteLine($"  Failure reason      = {r.FailureReason}");
        }
    }

    private static async Task AppendBenchmarkLog(string? path, TranslationBenchmarkResult r)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = false });
            await File.AppendAllTextAsync(path, json + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"WARN: could not append to benchmark log '{path}': {ex.Message}");
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  dotnet run --project tools/PDFTraductor.Benchmarks -- \\");
        Console.WriteLine("    --input <pdf> --scenario <name> [--pages 1-10] [--execute]");
        Console.WriteLine();
        Console.WriteLine("Required:");
        Console.WriteLine("  --input <pdf>             Path to the PDF to benchmark.");
        Console.WriteLine("  --scenario <name>         Human-friendly scenario name (e.g. BASELINE, B, C).");
        Console.WriteLine();
        Console.WriteLine("Optional:");
        Console.WriteLine("  --pages <range>           Page range (default: full document).");
        Console.WriteLine("  --pre-slice true|false    Default: true.");
        Console.WriteLine("  --skip-subset-fonts       Flag, no value.");
        Console.WriteLine("  --ignore-cache            Default. Pass --ignore-cache to force pdf2zh to");
        Console.WriteLine("                           bypass its translation cache (A/B/C controlled).");
        Console.WriteLine("  --keep-cache              Optional. Re-enables the production cache (warm run).");
        Console.WriteLine("  --execute                 Run real pdf2zh (uses tokens).");
        Console.WriteLine("  --pdf2zh <path>           Default: tools/pdf2zh/build/pdf2zh.exe");
        Console.WriteLine("  --jobs-root <dir>         Default: data/jobs");
        Console.WriteLine("  --log <path>              Append JSON line (default: data/performance/translation-benchmarks.jsonl)");
        Console.WriteLine("  --repo <dir>               Repo root for --prompt path. Default: 2 levels up from the binary.");
        Console.WriteLine("  --input-pages <n>          Override input page count (otherwise derived from the file).");
        Console.WriteLine("  --help                    Show this help.");
        Console.WriteLine();
        Console.WriteLine("Secrets:");
        Console.WriteLine("  The bench reads MiniMax:ApiKey from the SAME .NET User Secrets");
        Console.WriteLine("  store used by PDFTraductor.Api (resolved via [UserSecretsId] on");
        Console.WriteLine("  typeof(MiniMaxOptions).Assembly). No env-var copying is needed.");
    }
}

internal sealed class CliOptions
{
    public string? InputPdf { get; set; }
    public string ScenarioName { get; set; } = "UNNAMED";
    public string? Pages { get; set; }
    public bool PreSlice { get; set; } = true;
    public bool SkipSubsetFonts { get; set; }
    /// <summary>
    /// When true, the bench sets
    /// <c>TranslationRequestFields.IgnoreTranslationCache = true</c>
    /// so pdf2zh is invoked with <c>--ignore-cache</c>. Required for a
    /// controlled A/B/C comparison that is not contaminated by previously
    /// cached translations.
    /// </summary>
    public bool IgnoreCache { get; set; } = true;
    public bool Execute { get; set; }
    public string Pdf2ZhExecutable { get; set; } = "tools/pdf2zh/build/pdf2zh.exe";
    public string JobsRoot { get; set; } = "data/jobs";
    public string? BenchmarkLogPath { get; set; } = "data/performance/translation-benchmarks.jsonl";
    public string? PromptPathOverride { get; set; }
    public int InputPdfTotalPages { get; set; }
    public int RequestedPageCount { get; set; }
    public bool Help { get; set; }

    public static CliOptions Parse(string[] args)
    {
        var opts = new CliOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "--input": opts.InputPdf = Next(); break;
                case "--scenario": opts.ScenarioName = Next() ?? opts.ScenarioName; break;
                case "--pages": opts.Pages = Next(); break;
                case "--pre-slice":
                    var v = Next();
                    opts.PreSlice = v is null || bool.Parse(v);
                    break;
                case "--skip-subset-fonts": opts.SkipSubsetFonts = true; break;
                case "--keep-cache": opts.IgnoreCache = false; break;
                case "--ignore-cache": opts.IgnoreCache = true; break;
                case "--execute": opts.Execute = true; break;
                case "--pdf2zh": opts.Pdf2ZhExecutable = Next() ?? opts.Pdf2ZhExecutable; break;
                case "--jobs-root": opts.JobsRoot = Next() ?? opts.JobsRoot; break;
                case "--log": opts.BenchmarkLogPath = Next(); break;
                case "--prompt": opts.PromptPathOverride = Next(); break;
                case "--input-pages":
                    if (int.TryParse(Next(), out var n)) opts.InputPdfTotalPages = n;
                    break;
                case "--help":
                case "-h": opts.Help = true; break;
            }
        }
        if (opts.Pages is not null)
        {
            try { opts.RequestedPageCount = PageRangeParser.Parse(opts.Pages).Count; } catch { /* ignored */ }
        }
        return opts;
    }
}
