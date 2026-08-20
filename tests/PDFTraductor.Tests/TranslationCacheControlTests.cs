using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Subprocess;
using PDFTraductor.Benchmarks;
using PDFTraductor.Tests.Fakes;
using Xunit;

namespace PDFTraductor.Tests;

/// <summary>
/// Translation-cache control for the A/B/C performance comparison matrix.
/// The bench passes <c>--ignore-cache</c> to pdf2zh so cached translations
/// cannot contaminate the comparison between scenarios. The production
/// path keeps the cache enabled by default.
/// </summary>
public class TranslationCacheControlTests
{
    [Fact]
    public void PdfArgumentBuilder_IgnoreCacheFalse_DoesNotEmitFlag()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            IgnoreTranslationCache = false,
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.DoesNotContain("--ignore-cache", args);
    }

    [Fact]
    public void PdfArgumentBuilder_IgnoreCacheTrue_EmitsFlagOnce()
    {
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            IgnoreTranslationCache = true,
        };
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.Single(args, a => a == "--ignore-cache");
    }

    [Fact]
    public void PdfArgumentBuilder_DefaultsToCacheEnabled()
    {
        // Production engine never sets IgnoreTranslationCache; the field
        // defaults to false so the engine never emits --ignore-cache by
        // accident. The bench harness is the only place that overrides it.
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf", OutputDirectory = "out", PromptPath = "p.txt",
        };
        Assert.False(fields.IgnoreTranslationCache);
        var args = new PdfArgumentBuilder().BuildArguments(fields);
        Assert.DoesNotContain("--ignore-cache", args);
    }

    [Fact]
    public void BenchmarkCommand_A_ContainsIgnoreCache()
    {
        var startInfo = BuildBenchmarkCommand(preSlice: false, skipSubsetFonts: false, ignoreCache: true, out var root);
        try
        {
            Assert.Single(startInfo.ArgumentList, argument => argument == "--ignore-cache");
            var pageIndex = startInfo.ArgumentList.IndexOf("-p");
            Assert.True(pageIndex >= 0);
            Assert.Equal("1-10", startInfo.ArgumentList[pageIndex + 1]);
            Assert.DoesNotContain("--skip-subset-fonts", startInfo.ArgumentList);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BenchmarkCommand_B_ContainsIgnoreCache()
    {
        var startInfo = BuildBenchmarkCommand(preSlice: true, skipSubsetFonts: false, ignoreCache: true, out var root);
        try
        {
            Assert.Single(startInfo.ArgumentList, argument => argument == "--ignore-cache");
            Assert.DoesNotContain("-p", startInfo.ArgumentList);
            Assert.DoesNotContain("--skip-subset-fonts", startInfo.ArgumentList);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BenchmarkCommand_C_ContainsIgnoreCache()
    {
        var startInfo = BuildBenchmarkCommand(preSlice: true, skipSubsetFonts: true, ignoreCache: true, out var root);
        try
        {
            Assert.Single(startInfo.ArgumentList, argument => argument == "--ignore-cache");
            Assert.Single(startInfo.ArgumentList, argument => argument == "--skip-subset-fonts");
            Assert.DoesNotContain("-p", startInfo.ArgumentList);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BenchmarkCommand_KeepCache_DoesNotContainIgnoreCache()
    {
        var startInfo = BuildBenchmarkCommand(preSlice: false, skipSubsetFonts: false, ignoreCache: false, out var root);
        try
        {
            Assert.DoesNotContain("--ignore-cache", startInfo.ArgumentList);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, "Ignored")]
    [InlineData(false, "Enabled")]
    public void BenchmarkResult_CacheModeMatchesIgnoreCache(bool ignoreTranslationCache, string expectedCacheMode)
    {
        var result = new TranslationBenchmarkResult
        {
            IgnoreTranslationCache = ignoreTranslationCache
        };

        Assert.Equal(expectedCacheMode, result.CacheMode);
    }

    [Fact]
    public void BenchmarkScenarioA_UsesIgnoreCache()
    {
        // A: PreSlice=false, SkipSubsetFonts=false, IgnoreCache=true.
        // Even in dry-run the result must record that the bench
        // configured the run with the cache disabled, because the
        // A/B/C comparison matrix always uses IgnoreCache=true.
        var r = new TranslationBenchmarkResult
        {
            ScenarioName = "A",
            IgnoreTranslationCache = true,
        };
        Assert.True(r.IgnoreTranslationCache);
        Assert.Equal("Ignored", r.CacheMode);
    }

    [Fact]
    public void BenchmarkScenarioB_UsesIgnoreCache()
    {
        // B: PreSlice=true, SkipSubsetFonts=false, IgnoreCache=true.
        var r = new TranslationBenchmarkResult
        {
            ScenarioName = "B",
            PhysicalSlicingEnabled = true,
            PhysicalSlicingApplied = true,
            IgnoreTranslationCache = true,
        };
        Assert.True(r.IgnoreTranslationCache);
        Assert.Equal("Ignored", r.CacheMode);
    }

    [Fact]
    public void BenchmarkScenarioC_UsesIgnoreCache()
    {
        var result = new TranslationBenchmarkResult
        {
            ScenarioName = "C",
            PhysicalSlicingEnabled = true,
            PhysicalSlicingApplied = true,
            SkipSubsetFonts = true,
            IgnoreTranslationCache = true,
        };
        Assert.True(result.IgnoreTranslationCache);
        Assert.Equal("Ignored", result.CacheMode);
    }

    private static System.Diagnostics.ProcessStartInfo BuildBenchmarkCommand(
        bool preSlice,
        bool skipSubsetFonts,
        bool ignoreCache,
        out string root)
    {
        root = Path.Combine(Path.GetTempPath(), "pdftrad_cachepipeline_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var inputPath = Path.Combine(root, "input.pdf");
        using (var document = new PdfSharp.Pdf.PdfDocument())
        {
            for (var i = 0; i < 20; i++)
            {
                document.AddPage();
            }
            document.Save(inputPath);
        }

        var options = new CliOptions
        {
            InputPdf = inputPath,
            ScenarioName = preSlice ? skipSubsetFonts ? "C" : "B" : "A",
            Pages = "1-10",
            PreSlice = preSlice,
            SkipSubsetFonts = skipSubsetFonts,
            IgnoreCache = ignoreCache,
            JobsRoot = root,
            PromptPathOverride = Path.Combine(root, "prompt.txt")
        };
        var pdfOptions = new PdfTranslationOptions
        {
            EnablePhysicalPageSlicing = preSlice,
            Threads = 4
        };
        var slicingService = new PhysicalPageSlicingService(
            new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
            Options.Create(pdfOptions),
            new JobsPathGuard(root),
            NullLogger<PhysicalPageSlicingService>.Instance);
        var slicing = slicingService.Resolve(Guid.NewGuid(), inputPath, options.Pages, totalPages: 20);
        var subprocessFactory = new SubprocessStartInfoFactory(
            Options.Create(pdfOptions),
            Options.Create(new MiniMaxOptions()),
            new FakeSensitiveValueProvider());

        return PDFTraductor.Benchmarks.Program.BuildBenchmarkCommand(
            options,
            slicing,
            pdfOptions,
            new PdfArgumentBuilder(),
            subprocessFactory,
            Path.Combine(root, "pdf2zh.exe"),
            _ => null).StartInfo;
    }
}
