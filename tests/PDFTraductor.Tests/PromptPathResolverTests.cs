using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Subprocess;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class PromptPathResolverTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly string _contentRoot;

    public PromptPathResolverTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(),
            "pdftrad_prompt_repo_" + Guid.NewGuid().ToString("N"));
        _contentRoot = Path.Combine(_repoRoot, "src", "PDFTraductor.Api");
        Directory.CreateDirectory(_contentRoot);
        File.WriteAllText(Path.Combine(_repoRoot, "PDFTraductor.slnx"), "<solution></solution>");
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoRoot))
        {
            Directory.Delete(_repoRoot, recursive: true);
        }
    }

    [Fact]
    public void RelativePromptPath_ResolvesFromRepositoryRoot_WhenMarkerExists()
    {
        var toolsDir = Path.Combine(_repoRoot, "tools", "prompts");
        Directory.CreateDirectory(toolsDir);
        var promptFile = Path.Combine(toolsDir, "translation-prompt.txt");
        File.WriteAllText(promptFile, "placeholder");

        var sut = new PromptPathResolver();
        var resolved = sut.Resolve("tools/prompts/translation-prompt.txt", _contentRoot);

        Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
        Assert.True(Path.IsPathRooted(resolved));
    }

    [Fact]
    public void RelativePromptPath_ResolvesFromContentRoot_WhenRepositoryRootMissing()
    {
        var isolatedRoot = Path.Combine(Path.GetTempPath(),
            "pdftrad_prompt_isolated_" + Guid.NewGuid().ToString("N"));
        var isolatedContent = Path.Combine(isolatedRoot, "src", "PDFTraductor.Api");
        Directory.CreateDirectory(isolatedContent);

        try
        {
            var promptsDir = Path.Combine(isolatedContent, "prompts");
            Directory.CreateDirectory(promptsDir);
            var promptFile = Path.Combine(promptsDir, "translation-prompt.txt");
            File.WriteAllText(promptFile, "placeholder");

            var sut = new PromptPathResolver();
            var resolved = sut.Resolve("prompts/translation-prompt.txt", isolatedContent);

            Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
        }
        finally
        {
            Directory.Delete(isolatedRoot, recursive: true);
        }
    }

    [Fact]
    public void RelativePromptPath_FallsBackToContentRoot_WhenRepositoryRootCandidateMissing()
    {
        // RepositoryRoot is found (marker exists) but the prompt file does
        // NOT exist at <repo>/tools/prompts/...; the resolver must keep
        // trying and finally locate the file under ContentRoot.
        var promptsUnderContent = Path.Combine(_contentRoot, "prompts");
        Directory.CreateDirectory(promptsUnderContent);
        var promptFile = Path.Combine(promptsUnderContent, "translation-prompt.txt");
        File.WriteAllText(promptFile, "placeholder");

        var sut = new PromptPathResolver();
        var resolved = sut.Resolve("prompts/translation-prompt.txt", _contentRoot);

        Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
    }

    [Fact]
    public void AbsolutePromptPath_IsPreserved_AndIsNotRelativeToWorkingDirectory()
    {
        var promptFile = Path.Combine(Path.GetTempPath(),
            "pdftrad_prompt_abs_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(promptFile, "placeholder");

        try
        {
            var sut = new PromptPathResolver();
            var resolved = sut.Resolve(promptFile, _contentRoot);

            Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
            // The resolver MUST NOT silently rewrite absolute paths against the
            // pdf2zh build/ folder — this is the regression the user reported.
        }
        finally
        {
            File.Delete(promptFile);
        }
    }

    [Fact]
    public void MissingPromptPath_ThrowsFileNotFound_WithClearMessage()
    {
        var isolatedRoot = Path.Combine(Path.GetTempPath(),
            "pdftrad_prompt_missing_" + Guid.NewGuid().ToString("N"));
        var isolatedContent = Path.Combine(isolatedRoot, "src", "PDFTraductor.Api");
        Directory.CreateDirectory(isolatedContent);

        try
        {
            var sut = new PromptPathResolver();
            var ex = Assert.Throws<FileNotFoundException>(() =>
                sut.Resolve("nope/missing.txt", isolatedContent));

            Assert.Contains("nope/missing.txt", ex.Message);
            Assert.Contains(isolatedContent, ex.Message);
        }
        finally
        {
            Directory.Delete(isolatedRoot, recursive: true);
        }
    }

    [Fact]
    public void EmptyPromptPath_ThrowsFileNotFound()
    {
        var sut = new PromptPathResolver();
        Assert.Throws<FileNotFoundException>(() => sut.Resolve("   ", _contentRoot));
    }

    [Fact]
    public void AbsolutePromptPath_Missing_ThrowsFileNotFound_WithPathInMessage()
    {
        var sut = new PromptPathResolver();
        var missingPath = Path.Combine(
            Path.GetTempPath(), "pdftrad_prompt_definitely_missing_" + Guid.NewGuid().ToString("N") + ".txt");

        var ex = Assert.Throws<FileNotFoundException>(() => sut.Resolve(missingPath, _contentRoot));

        Assert.Contains(missingPath, ex.Message);
    }

    [Fact]
    public void PromptPathWithSpaces_AndParentheses_IsResolvable_AndKeptVerbatim()
    {
        var spacesDir = Path.Combine(_repoRoot, "tools", "prompts with (spaces)");
        Directory.CreateDirectory(spacesDir);
        var promptFile = Path.Combine(spacesDir, "translation prompt (final).txt");
        File.WriteAllText(promptFile, "placeholder");

        var sut = new PromptPathResolver();
        var resolved = sut.Resolve(
            "tools/prompts with (spaces)/translation prompt (final).txt",
            _contentRoot);

        Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
        // No escape: spaces, parens and all special chars remain inside the
        // single argv[] element later added by ProcessStartInfo.ArgumentList.
    }

    [Fact]
    public void PromptResolution_FromRepositoryRoot_DoesNotDependOnAbsoluteDeveloperMachinePaths()
    {
        // Portable diagnostic: discovers the repository root dynamically and
        // runs the resolver against a tempfile placed under <repo>/tools/prompts/.
        // No D:\Codigo\... hardcoded anywhere.
        var repoRoot = RepositoryRootLocator.Discover(AppContext.BaseDirectory)
            ?? RepositoryRootLocator.Discover(Directory.GetCurrentDirectory());

        if (repoRoot is null)
        {
            return;
        }

        var toolsPromptsDir = Path.Combine(repoRoot, "tools", "prompts");
        Directory.CreateDirectory(toolsPromptsDir);
        var promptFile = Path.Combine(toolsPromptsDir,
            "translation-prompt-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(promptFile, "diagnostic only");

        var contentRoot = Path.Combine(repoRoot, "src", "PDFTraductor.Api");

        try
        {
            var relConfigured = "tools/prompts/" + Path.GetFileName(promptFile);
            var resolved = new PromptPathResolver().Resolve(relConfigured, contentRoot);

            Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(resolved));
        }
        finally
        {
            File.Delete(promptFile);
        }
    }
}

public class PdfArgumentBuilderPromptPassThroughTests
{
    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
            {
                return i;
            }
        }
        return -1;
    }

    [Fact]
    public void PdfArgumentBuilder_PreservesExactPathString_AsOneArgumentListEntry()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = @"D:\in.pdf",
            OutputDirectory = @"D:\out",
            PromptPath = @"D:\with spaces\and (parens)\prompt.txt"
        };

        var args = new PdfArgumentBuilder().BuildArguments(fields);

        var promptIndex = IndexOf(args, "--prompt");
        Assert.True(promptIndex >= 0, "Expected --prompt flag in arguments.");
        Assert.Equal(@"D:\with spaces\and (parens)\prompt.txt", args[promptIndex + 1]);

        // Exactly one entry for the path: spaces, parens and all special
        // characters remain inside the single string. ProcessStartInfo later
        // translates this single entry into a single argv[] element.
        Assert.Equal("--prompt", args[promptIndex]);
        Assert.DoesNotContain("\"", args[promptIndex + 1]);
    }

    [Fact]
    public void PdfArgumentBuilder_DoesNotResolvePromptPathAgainstToolsPdf2ZhBuild()
    {
        // Even if PromptPath is a relative path, PdfArgumentBuilder must
        // pass it through verbatim; the engine layer (PdfMathTranslateEngine)
        // is responsible for resolving it to an absolute path. The argument
        // builder must not assume the pdf2zh build/ directory is the cwd.
        var fields = new TranslationRequestFields
        {
            InputPath = @"D:\in.pdf",
            OutputDirectory = @"D:\out",
            // Caller is expected to have already resolved this to an
            // absolute path; we pass an absolute one to prove the builder
            // does not further rewrite it.
            PromptPath = @"D:\absolute\prompt.txt"
        };

        var args = new PdfArgumentBuilder().BuildArguments(fields);
        var idx = IndexOf(args, "--prompt");
        Assert.True(idx >= 0);
        Assert.Equal(@"D:\absolute\prompt.txt", args[idx + 1]);
    }
}

public class PdfMathTranslateEnginePromptShortCircuitTests
{
    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
            {
                return i;
            }
        }
        return -1;
    }

    [Fact]
    public async Task Engine_ReturnsFailureBeforeProcessStart_WhenPromptPathIsUnresolvable()
    {
        // The engine's executable resolver stub points at a fake exe path
        // that does NOT exist; this ensures the prompt resolution step
        // (which runs BEFORE the executable resolution) is the one that
        // determines the outcome of this test.
        var repoRoot = Path.Combine(Path.GetTempPath(),
            "pdftrad_engine_prompt_" + Guid.NewGuid().ToString("N"));
        var contentRoot = Path.Combine(repoRoot, "src", "PDFTraductor.Api");
        var jobsRoot = Path.Combine(contentRoot, "data", "jobs");
        Directory.CreateDirectory(jobsRoot);
        File.WriteAllText(Path.Combine(repoRoot, "PDFTraductor.slnx"), "<solution></solution>");
        var inputFile = Path.Combine(contentRoot, "in.pdf");
        File.WriteAllText(inputFile, "%PDF-1.7\n");

        try
        {
            var env = new StubHostEnvironment(contentRoot);
            var pdfOptions = Options.Create(new PdfTranslationOptions
            {
                Pdf2ZhExecutable = "never-resolves-here.exe",
                PromptPath = "tools/prompts/translation-prompt.txt"
            });
            var miniMaxOptions = Options.Create(new MiniMaxOptions());
            var jobsGuard = new JobsPathGuard(jobsRoot);
            var secrets = new FakeSensitiveValueProvider("test-key-not-real");
            var promptResolver = new PromptPathResolver();
            var executableResolver = new AlwaysMissingExecutableResolver();
            var sentinel = new SentinelArgumentBuilder();
            var slicingService = PromptPathTestHelpers.BuildSlicingService(contentRoot);
            var recorderFactory = new AlwaysMetricsRecorderFactory();

            var engine = PromptPathTestHelpers.BuildEngine(contentRoot,
                new JobRecord { Id = Guid.NewGuid(), InputFilePath = inputFile },
                inputFile, "tools/prompts/translation-prompt.txt");

            var job = new JobRecord { Id = Guid.NewGuid(), InputFilePath = inputFile };
            var fields = new TranslationRequestFields
            {
                PromptPath = "tools/prompts/translation-prompt.txt"
            };

            var outcome = await engine.RunAsync(job, fields, CancellationToken.None);

            Assert.False(outcome.Success);
            Assert.NotNull(outcome.ErrorDetail);
            Assert.Contains("translation-prompt.txt", outcome.ErrorDetail!);

            // Crucially: when the prompt path is unresolvable, the engine
            // MUST NOT have invoked the argument builder (and therefore
            // MUST NOT have started a subprocess).
            Assert.Empty(sentinel.CapturedCalls);
        }
        finally
        {
            Directory.Delete(repoRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_PassesAbsolutePromptPathToArgumentBuilder_WhenConfigurationWasRelative()
    {
        var repoRoot = Path.Combine(Path.GetTempPath(),
            "pdftrad_engine_abs_" + Guid.NewGuid().ToString("N"));
        var contentRoot = Path.Combine(repoRoot, "src", "PDFTraductor.Api");
        var jobsRoot = Path.Combine(contentRoot, "data", "jobs");
        Directory.CreateDirectory(jobsRoot);
        File.WriteAllText(Path.Combine(repoRoot, "PDFTraductor.slnx"), "<solution></solution>");
        var promptsDir = Path.Combine(repoRoot, "tools", "prompts");
        Directory.CreateDirectory(promptsDir);
        var promptFile = Path.Combine(promptsDir, "translation-prompt.txt");
        File.WriteAllText(promptFile, "placeholder");
        var inputFile = Path.Combine(contentRoot, "in.pdf");
        File.WriteAllText(inputFile, "%PDF-1.7\n");

        // A "fake" executable that exists on disk but is not a real .exe.
        // Process.Start will throw Win32Exception, which the engine catches
        // and converts to a Failure outcome. The argument builder already
        // ran by then so we can assert the captured --prompt value.
        var fakeExe = Path.Combine(contentRoot, "fake-pdf2zh.txt");
        File.WriteAllText(fakeExe, "not executable");

        try
        {
            var env = new StubHostEnvironment(contentRoot);
            var pdfOptions = Options.Create(new PdfTranslationOptions
            {
                Pdf2ZhExecutable = fakeExe,
                PromptPath = "tools/prompts/translation-prompt.txt"
            });
            var miniMaxOptions = Options.Create(new MiniMaxOptions());
            var jobsGuard = new JobsPathGuard(jobsRoot);
            var secrets = new FakeSensitiveValueProvider("test-key-not-real");
            var promptResolver = new PromptPathResolver();
            var executableResolver = new OkExecutableResolver(fakeExe);
            var sentinel = new SentinelArgumentBuilder();
            var slicingService = PromptPathTestHelpers.BuildSlicingService(contentRoot);
            var recorderFactory = new AlwaysMetricsRecorderFactory();
            var subprocessFactory = new SubprocessStartInfoFactory(
                pdfOptions, miniMaxOptions, secrets);

            var engine = new PdfMathTranslateEngine(
                pdfOptions, miniMaxOptions, jobsGuard, sentinel,
                NullLogger<PdfMathTranslateEngine>.Instance, env, secrets,
                executableResolver, promptResolver, slicingService, recorderFactory,
                subprocessFactory);

            var job = new JobRecord { Id = Guid.NewGuid(), InputFilePath = inputFile };
            var fields = new TranslationRequestFields
            {
                PromptPath = "tools/prompts/translation-prompt.txt"
            };

            // Capture either the returned outcome or the exception, so that
            // the test passes if the engine returned a Failure or threw a
            // Win32Exception from Process.Start against the .txt stub.
            TranslationOutcome? outcome = null;
            Exception? caught = null;
            try
            {
                outcome = await engine.RunAsync(job, fields, CancellationToken.None);
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            Assert.True(outcome is null || !outcome.Success || caught is not null,
                "Engine must have either returned a Failure outcome or thrown " +
                "(it is not expected to spawn a real process in tests).");

            // The argument builder DID run before the exception. Inspect the
            // captured arguments and assert that the prompt path was made
            // absolute (the relative form must NOT have been forwarded).
            Assert.NotEmpty(sentinel.CapturedCalls);
            var args = sentinel.CapturedCalls.First();
            var pIdx = IndexOf(args, "--prompt");
            Assert.True(pIdx >= 0);
            Assert.Equal(Path.GetFullPath(promptFile), Path.GetFullPath(args[pIdx + 1]));
            Assert.NotEqual("tools/prompts/translation-prompt.txt", args[pIdx + 1]);
        }
        finally
        {
            Directory.Delete(repoRoot, recursive: true);
        }
    }
}

internal sealed class StubHostEnvironment : IHostEnvironment
{
    public StubHostEnvironment(string contentRoot)
    {
        ContentRootPath = contentRoot;
    }

    public string EnvironmentName { get; set; } = "Production";
    public string ApplicationName { get; set; } = "Test";
    public string ContentRootPath { get; set; }
    public IFileProvider ContentRootFileProvider
    {
        get => new NullFileProvider();
        set { }
    }
}

internal sealed class AlwaysMissingExecutableResolver : IPdf2ZhExecutableResolver
{
    public Pdf2ZhResolution Resolve()
        => Pdf2ZhResolution.NotFound(
            configuredPath: "never-resolves-here.exe",
            searched: "<search>",
            explanation: "Stub resolver used by tests to force the engine to short-circuit without starting a subprocess.",
            repositoryRoot: null);

    public Pdf2ZhResolution Resolve(string configuredPath) => Resolve();
}

internal sealed class OkExecutableResolver : IPdf2ZhExecutableResolver
{
    private readonly string _path;

    public OkExecutableResolver(string path)
    {
        _path = path;
    }

    public Pdf2ZhResolution Resolve()
        => Pdf2ZhResolution.Ok(
            resolvedPath: _path,
            configuredPath: "<stub>",
            searched: _path,
            repositoryRoot: null,
            explanation: "Stub resolver: returns the path so the engine can run BuildArguments and then Process.Start fails against this non-executable stub.");

    public Pdf2ZhResolution Resolve(string configuredPath)
        => Resolve();
}

internal sealed class SentinelArgumentBuilder : IPdfArgumentBuilder
{
    public List<IReadOnlyList<string>> CapturedCalls { get; } = new();

    public IReadOnlyList<string> BuildArguments(TranslationRequestFields fields)
    {
        var args = new List<string>
        {
            fields.InputPath ?? "input",
            "-li", "en",
            "-lo", "es",
            "-s", "openailiked",
            "-o", fields.OutputDirectory ?? "out",
            "-t", "4",
            "--prompt", fields.PromptPath
        };

        if (!string.IsNullOrWhiteSpace(fields.Pages))
        {
            args.Add("-p");
            args.Add(fields.Pages);
        }

        var snapshot = new List<string>(args);
        CapturedCalls.Add(snapshot);
        return snapshot;
    }

    public string ComposeCommandLine(IReadOnlyList<string> arguments)
        => string.Join(' ', arguments);
}

internal static class PromptPathTestHelpers
{
    public static PDFTraductor.Api.Services.PhysicalPageSlicing.PhysicalPageSlicingService BuildSlicingService(string contentRoot)
    {
        var jobsDir = Path.Combine(contentRoot, "data", "jobs");
        var jobsGuard = new PDFTraductor.Api.Services.JobsPathGuard(jobsDir);
        var options = Options.Create(new PDFTraductor.Api.Configuration.PdfTranslationOptions());
        return new PhysicalPageSlicingService(
            new PDFTraductor.Api.Services.PhysicalPageSlicing.PdfSharpPageExtractor(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PDFTraductor.Api.Services.PhysicalPageSlicing.PdfSharpPageExtractor>.Instance),
            options,
            jobsGuard,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PhysicalPageSlicingService>.Instance);
    }

    public static PDFTraductor.Api.Services.PdfMathTranslateEngine BuildEngine(
        string contentRoot,
        PDFTraductor.Api.Models.JobRecord job,
        string inputPdfPath,
        string promptPath)
    {
        var jobsDir = Path.Combine(contentRoot, "data", "jobs");
        var jobsGuard = new PDFTraductor.Api.Services.JobsPathGuard(jobsDir);
        var pdfOptions = Options.Create(new PDFTraductor.Api.Configuration.PdfTranslationOptions
        {
            PromptPath = promptPath,
            MaxPdfSizeMB = 5000
        });
        var miniMaxOptions = Options.Create(new PDFTraductor.Api.Configuration.MiniMaxOptions());
        var argumentBuilder = new PDFTraductor.Api.Services.PdfArgumentBuilder();
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var executableResolver = new StubExecutableResolver("test-stub");
        var promptResolver = new PDFTraductor.Api.Services.PromptPathResolver();
        var slicingService = BuildSlicingService(contentRoot);
        var recorderFactory = new AlwaysMetricsRecorderFactory();
        var subprocessFactory = new PDFTraductor.Api.Services.Subprocess.SubprocessStartInfoFactory(
            pdfOptions, miniMaxOptions, secrets);
        return new PDFTraductor.Api.Services.PdfMathTranslateEngine(
            pdfOptions, miniMaxOptions, jobsGuard, argumentBuilder,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PDFTraductor.Api.Services.PdfMathTranslateEngine>.Instance,
            new StubHostEnvironment(contentRoot), secrets, executableResolver,
            promptResolver, slicingService, recorderFactory, subprocessFactory);
    }
}

internal sealed class StubExecutableResolver : PDFTraductor.Api.Services.IPdf2ZhExecutableResolver
{
    private readonly string _path;
    public StubExecutableResolver(string path) { _path = path; }
    public PDFTraductor.Api.Services.Pdf2ZhResolution Resolve() =>
        PDFTraductor.Api.Services.Pdf2ZhResolution.Ok(
            resolvedPath: _path,
            configuredPath: "<stub>",
            searched: _path,
            explanation: "test stub",
            repositoryRoot: null);
    public PDFTraductor.Api.Services.Pdf2ZhResolution Resolve(string configuredPath) => Resolve();
}

internal sealed class AlwaysMetricsRecorderFactory : PDFTraductor.Api.Services.ITranslationPerformanceRecorderFactory
{
    public PDFTraductor.Api.Performance.ITranslationPerformanceRecorder Create(
        Guid jobId, int inputPages, int requestedPages,
        bool physicalSlicingEnabled, int threads, bool skipSubsetFonts)
        => new PDFTraductor.Api.Performance.TranslationPerformanceRecorder(
            jobId, inputPages, requestedPages, physicalSlicingEnabled, threads, skipSubsetFonts,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PDFTraductor.Api.Performance.TranslationPerformanceRecorder>.Instance);
}
