using Microsoft.Extensions.Logging.Abstractions;
using PDFTraductor.Api.Services.Preflight;

namespace PDFTraductor.Tests;

public class PdfPreflightValidatorTests : IDisposable
{
    private readonly string _root;

    public PdfPreflightValidatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_preflight_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignored */ }
    }

    private PdfPreflightValidator NewValidator()
        => new(NullLogger<PdfPreflightValidator>.Instance);

    private string CreatePdf(string name, int pages, double width = 595, double height = 842, int rotation = 0, Action<PdfSharp.Pdf.PdfDocument>? configure = null)
    {
        var path = Path.Combine(_root, name);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            page.Width = new PdfSharp.Drawing.XUnit(width);
            page.Height = new PdfSharp.Drawing.XUnit(height);
            if (rotation != 0)
            {
                page.Rotate = rotation;
            }
        }
        configure?.Invoke(doc);
        doc.Save(path);
        return path;
    }

    private static void SetMetadata(string path, string? title = null, string? author = null, string? subject = null, string? keywords = null)
    {
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
        var info = doc.Info;
        if (title is not null) info.Title = title;
        if (author is not null) info.Author = author;
        if (subject is not null) info.Subject = subject;
        if (keywords is not null) info.Keywords = keywords;
        doc.Save(path);
    }

    [Fact]
    public async Task Preflight_ValidPdfPasses()
    {
        var validator = NewValidator();
        var source = CreatePdf("valid_source.pdf", 5);
        var output = CreatePdf("valid_output.pdf", 5);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Null(report.FailureReason);
        Assert.Equal(5, report.SourcePageCount);
        Assert.Equal(5, report.OutputPageCountExpected);
        Assert.Equal(5, report.OutputPageCountActual);
        Assert.True(report.OutputSizeBytes > 0);
        Assert.Empty(report.GeometryMismatches);
        Assert.Empty(report.Warnings);
    }

    [Fact]
    public async Task Preflight_PageCountMismatchFails()
    {
        var validator = NewValidator();
        var source = CreatePdf("src_3.pdf", 3);
        var output = CreatePdf("out_2.pdf", 2);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.False(report.Valid);
        Assert.NotNull(report.FailureReason);
        Assert.Contains("page count", report.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, report.SourcePageCount);
        Assert.Equal(3, report.OutputPageCountExpected);
        Assert.Equal(2, report.OutputPageCountActual);
    }

    [Fact]
    public async Task Preflight_ZeroByteFails()
    {
        var validator = NewValidator();
        var source = CreatePdf("src_z.pdf", 2);
        var output = Path.Combine(_root, "zero.pdf");
        File.WriteAllBytes(output, Array.Empty<byte>());

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.False(report.Valid);
        Assert.NotNull(report.FailureReason);
        Assert.Contains("zero", report.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Preflight_GeometryDifferenceWarns()
    {
        var validator = NewValidator();
        var source = CreatePdf("src_a4.pdf", 3, width: 595, height: 842);
        var output = CreatePdf("out_letter.pdf", 3, width: 612, height: 792);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Equal(3, report.GeometryMismatches.Count);
        Assert.NotEmpty(report.Warnings);
        foreach (var mismatch in report.GeometryMismatches)
        {
            Assert.Equal(0, mismatch.PageIndex is >= 0 and < 3 ? 0 : 1);
            Assert.NotEqual(mismatch.SourceWidth, mismatch.TargetWidth);
            Assert.NotEqual(mismatch.SourceHeight, mismatch.TargetHeight);
        }
    }

    [Fact]
    public async Task Preflight_GeometryRotationDiffersWarns()
    {
        var validator = NewValidator();
        var source = CreatePdf("rot_src.pdf", 1, rotation: 0);
        var output = CreatePdf("rot_out.pdf", 1, rotation: 90);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Single(report.GeometryMismatches);
        Assert.Equal(0, report.GeometryMismatches[0].SourceRotation);
        Assert.Equal(90, report.GeometryMismatches[0].TargetRotation);
        Assert.Contains(report.Warnings, w => w.Contains("rotation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Preflight_MetadataIsReported()
    {
        var validator = NewValidator();
        var source = CreatePdf("meta_src.pdf", 2);
        SetMetadata(source, title: "Original", author: "Author-A", subject: "Subject-A", keywords: "kw1,kw2");
        var output = CreatePdf("meta_out.pdf", 2);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Equal("Original", report.MetadataSource.Title);
        Assert.Equal("Author-A", report.MetadataSource.Author);
        Assert.Equal("Subject-A", report.MetadataSource.Subject);
        Assert.Equal("kw1,kw2", report.MetadataSource.Keywords);
        Assert.Null(report.MetadataTarget.Title);
        Assert.Null(report.MetadataTarget.Author);
    }

    [Fact]
    public async Task Preflight_SourceVsTargetPageCounts()
    {
        var validator = NewValidator();
        var source = CreatePdf("counts_src.pdf", 4);
        var output = CreatePdf("counts_out.pdf", 4);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Equal(report.SourcePageCount, report.OutputPageCountActual);
        Assert.Equal(report.OutputPageCountExpected, report.OutputPageCountActual);
        Assert.True(report.OutputSizeBytes > 0);
    }

    [Fact]
    public async Task Preflight_MissingSourceFails()
    {
        var validator = NewValidator();
        var output = CreatePdf("orphan.pdf", 2);

        var report = await validator.ValidateAsync(Path.Combine(_root, "nope.pdf"), output, CancellationToken.None);

        Assert.False(report.Valid);
        Assert.Contains("source", report.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Preflight_MissingOutputFails()
    {
        var validator = NewValidator();
        var source = CreatePdf("src_only.pdf", 2);

        var report = await validator.ValidateAsync(source, Path.Combine(_root, "nope.pdf"), CancellationToken.None);

        Assert.False(report.Valid);
        Assert.Contains("output", report.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Preflight_RequestOverloadAcceptsExplicitExpectedCount()
    {
        var validator = NewValidator();
        var source = CreatePdf("override_src.pdf", 6);
        var output = CreatePdf("override_out.pdf", 6);

        var request = new PdfPreflightRequest
        {
            SourcePath = source,
            OutputPath = output,
            OutputPageCountExpectedOverride = 10
        };

        var report = await validator.ValidateAsync(request, CancellationToken.None);

        Assert.False(report.Valid);
        Assert.Equal(6, report.SourcePageCount);
        Assert.Equal(10, report.OutputPageCountExpected);
        Assert.Equal(6, report.OutputPageCountActual);
    }

    [Fact]
    public async Task Preflight_CancellationThrows()
    {
        var validator = NewValidator();
        var source = CreatePdf("cancel_src.pdf", 1);
        var output = CreatePdf("cancel_out.pdf", 1);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async ()
            => await validator.ValidateAsync(source, output, cts.Token));
    }

    [Fact]
    public async Task Preflight_GeometryWithinToleranceDoesNotWarn()
    {
        var validator = NewValidator();
        var source = CreatePdf("tol_src.pdf", 1, width: 595.0, height: 842.0);
        var output = CreatePdf("tol_out.pdf", 1, width: 595.5, height: 842.5);

        var report = await validator.ValidateAsync(source, output, CancellationToken.None);

        Assert.True(report.Valid);
        Assert.Empty(report.GeometryMismatches);
        Assert.Empty(report.Warnings);
    }
}
