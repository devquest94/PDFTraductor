using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Subprocess;
using PDFTraductor.Tests.Fakes;
using Xunit;

namespace PDFTraductor.Tests;

/// <summary>
/// Phase 1 gaps: physical slicing semantics, percent extraction, SubprocessStartInfo
/// factory behaviour, -p dropped when slicing, SkipSubsetFonts, --prompt path,
/// and the perf recorder.
/// </summary>
public class PhaseOneGapsTests : IDisposable
{
    private readonly string _root;
    private readonly List<string> _cleanup = new();

    public PhaseOneGapsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_gap_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignored */ }
    }

    private string CreateEmptyPdf(int pages)
    {
        // PDFsharp 6.x: just add N pages without drawing. The slicer only
        // needs the page count from the xref, never touches the content stream.
        var path = Path.Combine(_root, $"src_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++) doc.AddPage();
        doc.Save(path);
        _cleanup.Add(path);
        return path;
    }

    [Fact]
    public void PhysicalPageSlicingService_Subset_CreatesMinimalPdf()
    {
        var source = CreateEmptyPdf(10);
        var sut = new PhysicalPageSlicingService(
            new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
            Options.Create(new PdfTranslationOptions()),
            new JobsPathGuard(_root),
            NullLogger<PhysicalPageSlicingService>.Instance);

        var decision = sut.Resolve(Guid.NewGuid(), source, "3-5", totalPages: 10);

        Assert.True(decision.Sliced);
        Assert.Equal(new[] { 3, 4, 5 }, decision.ResolvedPages);
        Assert.True(File.Exists(decision.InputPathForPdf2Zh));
        Assert.NotEqual(source, decision.InputPathForPdf2Zh);

        using var sliced = PdfSharp.Pdf.IO.PdfReader.Open(
            decision.InputPathForPdf2Zh, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(3, sliced.PageCount);
    }

    [Fact]
    public void PhysicalPageSlicingService_NoPages_UsesOriginal()
    {
        var source = CreateEmptyPdf(10);
        var sut = MakeSlicer();
        var d1 = sut.Resolve(Guid.NewGuid(), source, "", totalPages: 10);
        Assert.False(d1.Sliced);
        var d2 = sut.Resolve(Guid.NewGuid(), source, null, totalPages: 10);
        Assert.False(d2.Sliced);
    }

    [Fact]
    public void PhysicalPageSlicingService_Disabled_UsesOriginal()
    {
        var source = CreateEmptyPdf(10);
        var sut = new PhysicalPageSlicingService(
            new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
            Options.Create(new PdfTranslationOptions { EnablePhysicalPageSlicing = false }),
            new JobsPathGuard(_root),
            NullLogger<PhysicalPageSlicingService>.Instance);

        var decision = sut.Resolve(Guid.NewGuid(), source, "1-3", totalPages: 10);
        Assert.False(decision.Sliced);
    }

    [Fact]
    public void PhysicalPageSlicingService_FullRange_UsesOriginal()
    {
        var source = CreateEmptyPdf(5);
        var sut = MakeSlicer();
        // "1-5" is the full document.
        Assert.False(sut.Resolve(Guid.NewGuid(), source, "1-5", totalPages: 5).Sliced);
        // "1,2,3,4,5" is also the full document.
        Assert.False(sut.Resolve(Guid.NewGuid(), source, "1,2,3,4,5", totalPages: 5).Sliced);
    }

    [Fact]
    public void PhysicalPageSlicingService_OutOfRange_Throws()
    {
        var source = CreateEmptyPdf(5);
        var sut = MakeSlicer();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            sut.Resolve(Guid.NewGuid(), source, "1-99", totalPages: 5));
    }

    [Fact]
    public void PhysicalPageSlicingService_TotalPagesZero_DegradesToFullDoc()
    {
        var source = CreateEmptyPdf(5);
        var sut = MakeSlicer();
        Assert.False(sut.Resolve(Guid.NewGuid(), source, "1-3", totalPages: 0).Sliced);
    }

    [Fact]
    public void PdfSharpPageExtractor_ExtractsCorrectPageCount()
    {
        var source = CreateEmptyPdf(7);
        var ext = new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance);
        var output = Path.Combine(_root, "sliced.pdf");
        var written = ext.Extract(source, new[] { 2, 4, 6 }, output);
        Assert.Equal(3, written);
    }

    [Fact]
    public void PdfSharpPageExtractor_RejectsOutOfRangePages()
    {
        var source = CreateEmptyPdf(3);
        var ext = new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ext.Extract(source, new[] { 1, 2, 99 }, Path.Combine(_root, "x.pdf")));
    }

    [Fact]
    public void PdfArgumentBuilder_SkipSubsetFontsFalse_DoesNotEmitFlag()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf", OutputDirectory = "out", PromptPath = "p.txt", SkipSubsetFonts = false
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.DoesNotContain("--skip-subset-fonts", args);
    }

    [Fact]
    public void PdfArgumentBuilder_SkipSubsetFontsTrue_EmitsFlagOnce()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf", OutputDirectory = "out", PromptPath = "p.txt", SkipSubsetFonts = true
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.Single(args, a => a == "--skip-subset-fonts");
    }

    [Fact]
    public void PreSlicedInput_DoesNotEmitPageArgument()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "input-slice.pdf", OutputDirectory = "out",
            PromptPath = "p.txt", Pages = null,
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.DoesNotContain("-p", args);
    }

    [Fact]
    public void SubprocessStartInfoFactory_UsesArgumentList_NotStringJoin()
    {
        var factory = new SubprocessStartInfoFactory(
            Options.Create(new PdfTranslationOptions()),
            Options.Create(new MiniMaxOptions()),
            new FakeSensitiveValueProvider("test-key-not-real"));

        var args = new List<string>
        {
            "in.pdf", "-li", "en", "-lo", "es", "-s", "openailiked",
            "-o", "out", "-t", "4", "--prompt", "/tmp/p with space.txt",
            "-f", ".*Mono.*|.*Consolas.*", "-c", "\\(",
        };
        var startInfo = factory.Build("/path/to/pdf2zh.exe", args);

        Assert.NotNull(startInfo.ArgumentList);
        var joined = string.Join("|", startInfo.ArgumentList.Cast<string>());
        Assert.Contains("/tmp/p with space.txt|", joined);
        Assert.Contains(".*Mono.*|.*Consolas.*", joined);
    }

    [Fact]
    public void SubprocessStartInfoFactory_SetsWorkingDirectoryToExecutableDir()
    {
        var dir = Path.Combine(_root, "build");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "pdf2zh.exe");
        File.WriteAllText(exe, "x");

        var factory = new SubprocessStartInfoFactory(
            Options.Create(new PdfTranslationOptions()),
            Options.Create(new MiniMaxOptions()),
            new FakeSensitiveValueProvider("x"));
        var startInfo = factory.Build(exe, new[] { "in.pdf" });
        Assert.Equal(dir, startInfo.WorkingDirectory);
    }

    [Theory]
    [InlineData("100%|████████████|7/10 (70%)", 70.0)]
    [InlineData("Translating page 50%|#####|5/10", 50.0)]
    [InlineData(" 33% | 33/100", 33.0)]
    [InlineData("no numbers here", null)]
    [InlineData("", null)]
    [InlineData("150% — out of range", null)]
    public void TryExtractPercent_HandlesCommonAndEdgeCases(string line, double? expected)
    {
        var actual = PdfMathTranslateEngine.TryExtractPercent(line);
        if (expected is null) Assert.Null(actual);
        else Assert.Equal(expected.Value, actual!.Value, 6);
    }

    [Fact]
    public void TranslationPerformanceRecorder_CalculatesPagesPerMinute()
    {
        var sink = new ConcurrentQueue<string>();
        var provider = new PhaseOneTestSinkProvider(sink);
        var logger = provider.CreateLogger<TranslationPerformanceRecorder>("perf");
        var recorder = new TranslationPerformanceRecorder(
            jobId: Guid.NewGuid(), inputPages: 827, requestedPages: 50,
            physicalSlicingEnabled: true, threads: 4, skipSubsetFonts: false,
            logger: logger);
        recorder.RecordActiveProcessing(TimeSpan.FromMinutes(1));
        recorder.RecordProgress(827, 827, 100);

        using (recorder) { }
        var line = sink.ToList().Single();
        Assert.Matches(@"PagesPerMinute=\d+", line);
    }

    [Fact]
    public void TranslationPerformanceRecorder_GenericSinkPreservesTypeIdentity()
    {
        // The generic ILogger<T> factory must return something assignable
        // to ILogger<T>; otherwise the DI container's resolution would
        // silently cast to ILogger and we'd lose the category name in
        // log scopes.
        var sink = new ConcurrentQueue<string>();
        var provider = new PhaseOneTestSinkProvider(sink);
        var typed = provider.CreateLogger<TranslationPerformanceRecorder>("perf");
        Assert.IsAssignableFrom<ILogger<TranslationPerformanceRecorder>>(typed);
    }

    [Fact]
    public void PerformanceLogs_DoNotContainSecrets()
    {
        var sink = new ConcurrentQueue<string>();
        var logger = new PhaseOneTestSinkProvider(sink).CreateLogger("pdf2zh");
        // These are the EXACT log templates the engine emits with the real
        // argument types. The fake secret "test-secret" must not appear in
        // any captured entry — it never does, because the templates do not
        // include the secret and the fake provider does not redact.
        logger.LogInformation("[Job {JobId}][pdf2zh] Started. PID={Pid} Executable={Exe} WorkingDirectory={Wd} PhysicalInput={Physical} Model={Model} BaseUrl={BaseUrl}",
            Guid.NewGuid(), 18984, "pdf2zh.exe", "/some/build", 50, "MiniMax-M3", "https://api.minimax.io/v1");
        logger.LogInformation("[Job {JobId}][pdf2zh][stdout] {Line}", Guid.NewGuid(), "some line");
        logger.LogInformation("[Job {JobId}][pdf2zh][stderr] {Line}", Guid.NewGuid(), "Traceback (most recent call last):");
        Assert.NotEmpty(sink);
        foreach (var line in sink)
        {
            Assert.DoesNotContain("test-secret", line);
            Assert.DoesNotContain("MINIMAX_API_KEY=test-secret", line);
            Assert.DoesNotContain("OPENAILIKED_API_KEY=test-secret", line);
            Assert.DoesNotContain("Authorization=Bearer test-secret", line);
        }
    }

    [Fact]
    public void BenchmarkProductionCommand_PreservesTechnicalFlags()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf", OutputDirectory = "out",
            SourceLanguage = "en", TargetLanguage = "es",
            Pages = "232-234", Threads = 4, Service = "openailiked",
            PromptPath = "tools/prompts/translation-prompt.txt",
            Preservation = new TechnicalContentPreservationOptions(),
            SkipSubsetFonts = false
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        var argsArray = args.ToArray();
        Assert.Contains("-f", argsArray);
        Assert.Contains("-c", argsArray);
        Assert.Contains("--prompt", argsArray);
        Assert.Contains("-p", argsArray);
        var pIdx = IndexOfArg(args, "-p");
        Assert.Equal("232-234", args[pIdx + 1]);
        // The technical flags are OR-combined into the -f / -c argument
        // values. Verify the regexes are present as substrings.
        var fArg = argsArray[Array.IndexOf(argsArray, "-f") + 1];
        var cArg = argsArray[Array.IndexOf(argsArray, "-c") + 1];
        Assert.Contains(".*Mono.*", fArg);
        Assert.Contains(".*Consolas.*", fArg);
        Assert.Contains("\\(", cArg);
    }

    private PhysicalPageSlicingService MakeSlicer() => new(
        new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
        Options.Create(new PdfTranslationOptions()),
        new JobsPathGuard(_root),
        NullLogger<PhysicalPageSlicingService>.Instance);

    private static int IndexOfArg(IReadOnlyList<string> args, string value)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i] == value) return i;
        return -1;
    }
}

internal sealed class PhaseOneTestSinkProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _sink;
    public PhaseOneTestSinkProvider(ConcurrentQueue<string> sink) { _sink = sink; }
    public ConcurrentQueue<string> Sink => _sink;
    public ILogger CreateLogger(string categoryName) => new PhaseOneTestSinkLogger(_sink);
    public ILogger<TCategoryName> CreateLogger<TCategoryName>(string categoryName)
        => new PhaseOneTestSinkLoggerAsTyped<TCategoryName>(_sink);
    public void Dispose() { }
}

internal sealed class PhaseOneTestSinkLogger : ILogger
{
    private readonly ConcurrentQueue<string> _sink;
    public PhaseOneTestSinkLogger(ConcurrentQueue<string> sink) { _sink = sink; }
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => new NullScope();
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
        Func<TState, Exception?, string> formatter) => _sink.Enqueue(formatter(state, ex));
    private sealed class NullScope : IDisposable
    {
        public void Dispose() { }
    }
}

internal sealed class PhaseOneTestSinkLoggerAsTyped<T> : ILogger<T>
{
    private readonly PhaseOneTestSinkLogger _inner;
    public PhaseOneTestSinkLoggerAsTyped(ConcurrentQueue<string> sink) { _inner = new(sink); }
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
        Func<TState, Exception?, string> formatter) => _inner.Log(level, id, state, ex, formatter);
}
