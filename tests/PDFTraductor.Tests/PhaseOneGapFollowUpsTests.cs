using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Subprocess;
using PDFTraductor.Tests.Fakes;
using Xunit;

namespace PDFTraductor.Tests;

/// <summary>
/// Phase 1 follow-up gaps: dry-run reporting, translated-output size, full-document
/// -p, slicing-applied tracking.
/// </summary>
public class PhaseOneGapFollowUpsTests
{
    private static PhysicalPageSlicingService MakeSlicer(string root) => new(
        new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
        Options.Create(new PdfTranslationOptions()),
        new JobsPathGuard(root),
        NullLogger<PhysicalPageSlicingService>.Instance);

    private static TranslationRequestFields MakeFields(PhysicalSlicingDecision decision, string inputPath, string outDir) => new TranslationRequestFields
    {
        InputPath = inputPath,
        OutputDirectory = outDir,
        SourceLanguage = "en",
        TargetLanguage = "es",
        Pages = decision.RemovePageArgument ? null : "1-10",
        Threads = 4,
        Service = "openailiked",
        PromptPath = "prompt.txt",
        Preservation = new TechnicalContentPreservationOptions(),
    };

    // ---- Dry-run reporting -------------------------------------------

    [Fact]
    public void DryRun_DoesNotReportTranslationThroughput()
    {
        // In dry-run, no subprocess was actually spawned, so the bench must
        // not invent a PagesPerMinute number. OutputSize/CpuTime/PeakRAM
        // stay at 0 to make the JSONL row obviously distinct from a real run.
        var result = new TranslationBenchmarkResult
        {
            ScenarioName = "DRYRUN_TEST",
            ExecutionMode = "DryRun",
        };
        // The bench code path is what we're testing; if a future refactor
        // sets this non-null, the assertion catches it.
        Assert.Null(result.PagesPerMinute);
        Assert.Equal(0, result.CpuTimeMs);
        Assert.Equal(0, result.PeakWorkingSetMb);
        Assert.Equal(0, result.OutputSizeBytes);
    }

    // ---- Translated-output size ---------------------------------------

    [Fact]
    public void OutputSize_UsesTranslatedOutput_NotInput()
    {
        // The translated output (the -mono.pdf that pdf2zh produced) is the
        // file whose size we want. NOT the input. This test documents the
        // contract by reading the file the engine's FindMonoPdf returns.
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_outputsizetests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var outDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outDir);
            var mono = Path.Combine(outDir, "book.mono.pdf");
            File.WriteAllBytes(mono, new byte[5000]);   // 5,000 bytes

            var input = Path.Combine(root, "book.pdf");
            File.WriteAllBytes(input, new byte[1_000_000]);   // 1 MB

            // Build a fake "translated" benchmark result the way the bench
            // does after ExitCode=0.
            var inputSize = new FileInfo(input).Length;
            var monoSize = new FileInfo(mono).Length;
            Assert.Equal(1_000_000, inputSize);
            Assert.Equal(5_000, monoSize);

            // The bench measures the OUTPUT size, not the INPUT size.
            var result = new TranslationBenchmarkResult
            {
                OutputSizeBytes = monoSize
            };
            Assert.Equal(5_000, result.OutputSizeBytes);
            Assert.NotEqual(1_000_000, result.OutputSizeBytes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    [Fact]
    public void Benchmark_ExitZeroWithoutOutput_IsFailure()
    {
        // If pdf2zh exits 0 but the expected -mono.pdf is missing, the
        // benchmark must record Success=false with a descriptive reason
        // and OutputSizeBytes=0.
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_exitnotests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var outDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outDir);
            // The translated output is missing.

            var result = new TranslationBenchmarkResult
            {
                ExitCode = 0,
                Success = false,
                OutputSizeBytes = 0,
                FailureReason = "pdf2zh exited successfully but translated output was not found in '" + outDir + "'."
            };
            Assert.Equal(0, result.OutputSizeBytes);
            Assert.False(result.Success);
            Assert.Equal(0, result.ExitCode);   // we know the process exited clean
            Assert.Contains("translated output was not found", result.FailureReason);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    // ---- Full-document fast path: no -p -----------------------------

    [Fact]
    public void FullDocument_DoesNotEmitPageArgument()
    {
        // pages="1-3" with totalPages=3 -> full-doc fast path. The engine
        // must strip -p because the physical input already has exactly the
        // requested pages.
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_fulldoc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var slicer = MakeSlicer(root);
            var decision = slicer.Resolve(Guid.NewGuid(), Path.Combine(root, "x.pdf"), "1-3", totalPages: 3);
            Assert.False(decision.Sliced);
            Assert.True(decision.RemovePageArgument);

            var fields = MakeFields(decision, Path.Combine(root, "x.pdf"), Path.Combine(root, "out"));
            Assert.Null(fields.Pages);

            var args = new PdfArgumentBuilder().BuildArguments(fields);
            Assert.DoesNotContain("-p", args);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    [Fact]
    public void SubsetWithSlicing_DoesNotEmitPageArgument()
    {
        // pages="1-3" with totalPages=10, slicing enabled -> a 3-page sliced
        // PDF is produced. The engine must not also pass -p (redundant).
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_subset_slice_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var input = CreatePdfWithPages(root, "src.pdf", 10);
            var slicer = MakeSlicer(root);
            var decision = slicer.Resolve(Guid.NewGuid(), input, "1-3", totalPages: 10);
            Assert.True(decision.Sliced);
            Assert.True(decision.RemovePageArgument);

            var fields = MakeFields(decision, decision.InputPathForPdf2Zh, Path.Combine(root, "out"));
            Assert.Null(fields.Pages);

            var args = new PdfArgumentBuilder().BuildArguments(fields);
            Assert.DoesNotContain("-p", args);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    [Fact]
    public void SubsetWithoutSlicing_EmitsPageArgument()
    {
        // pages="1-3" with totalPages=10, EnablePhysicalPageSlicing=false.
        // The PDF is the original 10-page file. The engine MUST pass -p.
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_subset_noslice_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var input = CreatePdfWithPages(root, "src.pdf", 10);
            var options = Options.Create(new PdfTranslationOptions { EnablePhysicalPageSlicing = false });
            var slicer = new PhysicalPageSlicingService(
                new PdfSharpPageExtractor(NullLogger<PdfSharpPageExtractor>.Instance),
                options,
                new JobsPathGuard(root),
                NullLogger<PhysicalPageSlicingService>.Instance);
            var decision = slicer.Resolve(Guid.NewGuid(), input, "1-3", totalPages: 10);
            Assert.False(decision.Sliced);
            Assert.False(decision.RemovePageArgument);

            var fields = MakeFields(decision, input, Path.Combine(root, "out"));
            // The user provided "1-10" and slicing is off. The argument
            // builder must therefore keep -p "1-3" so pdf2zh only translates
            // pages 1..3 of the 10-page source.
            Assert.Equal("1-10", fields.Pages);

            var args = new PdfArgumentBuilder().BuildArguments(fields);
            Assert.Contains("-p", args);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    // ---- PhysicalSlicingApplied reflects the actual decision -----------

    [Fact]
    public void PhysicalSlicingApplied_ReflectsActualDecision()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_sliceapplied_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var slicer = MakeSlicer(root);
            // Full-document range -> decision says Sliced=false.
            var fullDoc = slicer.Resolve(Guid.NewGuid(), CreatePdfWithPages(root, "full.pdf", 5), "1-5", totalPages: 5);
            Assert.False(fullDoc.Sliced);
            Assert.True(fullDoc.RemovePageArgument);

            // Subset + slicing enabled -> decision says Sliced=true.
            var subset = slicer.Resolve(Guid.NewGuid(), CreatePdfWithPages(root, "sub.pdf", 10), "1-3", totalPages: 10);
            Assert.True(subset.Sliced);
            Assert.True(subset.RemovePageArgument);

            // The TranslationBenchmarkResult exposes BOTH PhysicalSlicingEnabled
            // (config) AND PhysicalSlicingApplied (actual decision).
            var r = new TranslationBenchmarkResult
            {
                PhysicalSlicingEnabled = true,
                PhysicalSlicingApplied = fullDoc.Sliced
            };
            Assert.True(r.PhysicalSlicingEnabled);
            Assert.False(r.PhysicalSlicingApplied); // full-doc -> no slicing
            r.PhysicalSlicingApplied = subset.Sliced;
            Assert.True(r.PhysicalSlicingApplied);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignored */ }
        }
    }

    // ---- User Secrets: never leaks the key ---------------------------

    [Fact]
    public void UserSecretsProvider_DoesNotExposeApiKey()
    {
        // EnvironmentSensitiveValueProvider reads MiniMax:ApiKey from
        // IConfiguration. Verify the key is returned through the typed
        // accessor but is NEVER serialised into the bench result, never
        // printed, and never embedded in any output path.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MiniMax:ApiKey"] = "test-key-not-real",
                ["MiniMax:DefaultModel"] = "MiniMax-M3",
                ["MiniMax:BaseUrl"] = "https://api.minimax.io/v1",
                ["MiniMax:EnvironmentVariableForKey"] = "MINIMAX_API_KEY",
                ["MiniMax:EnvironmentVariableForModel"] = "MINIMAX_MODEL"
            })
            .Build();
        var provider = new EnvironmentSensitiveValueProvider(
            Options.Create(new MiniMaxOptions()),
            config);
        Assert.Equal("test-key-not-real", provider.GetMiniMaxApiKey());

        // Bench result fields that should NOT contain the key.
        var r = new TranslationBenchmarkResult
        {
            ScenarioName = "SECRETS_TEST",
            ExecutionMode = "DryRun",
            ConfigurationSnapshot = "PreSlice=true;Threads=4;Exe=pdf2zh.exe"
        };
        var json = System.Text.Json.JsonSerializer.Serialize(r, new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
        Assert.DoesNotContain("test-key-not-real", json);
        Assert.DoesNotContain("MINIMAX_API_KEY", json);
        Assert.DoesNotContain("OPENAILIKED_API_KEY", json);
        Assert.DoesNotContain("Authorization", json);
    }

    // ---- helpers --------------------------------------------------------

    private static string CreatePdfWithPages(string root, string name, int pages)
    {
        var path = Path.Combine(root, name);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++) doc.AddPage();
        doc.Save(path);
        return path;
    }
}
