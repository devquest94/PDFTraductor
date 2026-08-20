using Microsoft.Extensions.Logging.Abstractions;
using PDFTraductor.Api.Services.PdfMerging;
using PhysicalPageSlicing = PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Tests;

public class PdfSharpPdfMergerTests : IDisposable
{
    private readonly string _root;

    public PdfSharpPdfMergerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_merge_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignored */ }
    }

    private string CreatePdf(int pages, double width = 595, double height = 842)
    {
        var path = Path.Combine(_root, $"src_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            page.Width = new PdfSharp.Drawing.XUnit(width);
            page.Height = new PdfSharp.Drawing.XUnit(height);
        }
        doc.Save(path);
        return path;
    }

    private static PdfSharp.Pdf.PdfDocument OpenPdf(string path)
    {
        return PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
    }

    private PdfSharpPdfMerger NewMerger() => new(NullLogger<PdfSharpPdfMerger>.Instance);

    [Fact]
    public void Merge_ConcatenatesThreeDocuments_TotalPagesEqualsSum()
    {
        var a = CreatePdf(3);
        var b = CreatePdf(2);
        var c = CreatePdf(4);

        var merger = NewMerger();
        var output = Path.Combine(_root, "out.pdf");

        var total = merger.Merge(new[] { a, b, c }, output);

        Assert.Equal(9, total);
        Assert.True(File.Exists(output));
        using var doc = OpenPdf(output);
        Assert.Equal(9, doc.PageCount);
    }

    [Fact]
    public void Merge_PreservesOrder_GivenByInputList()
    {
        var first = CreatePdf(1, width: 100, height: 100);
        var second = CreatePdf(1, width: 200, height: 200);
        var third = CreatePdf(1, width: 300, height: 300);

        var merger = NewMerger();
        var output = Path.Combine(_root, "order.pdf");

        merger.Merge(new[] { first, second, third }, output);

        using var doc = OpenPdf(output);
        Assert.Equal(3, doc.PageCount);
        Assert.Equal(100, doc.Pages[0].Width.Point, 0);
        Assert.Equal(200, doc.Pages[1].Width.Point, 0);
        Assert.Equal(300, doc.Pages[2].Width.Point, 0);
    }

    [Fact]
    public void Merge_PreservesPageRotation_AndSizesAcrossMerge()
    {
        var first = CreatePdfWithRotation(1, width: 400, height: 200, rotation: 90);
        var second = CreatePdf(1, width: 250, height: 250);

        var merger = NewMerger();
        var output = Path.Combine(_root, "rot.pdf");
        merger.Merge(new[] { first, second }, output);

        using var result = OpenPdf(output);
        Assert.Equal(2, result.PageCount);
        Assert.Equal(90, (int)result.Pages[0].Rotate);
        Assert.Equal(0, (int)result.Pages[1].Rotate);
        Assert.Equal(400, result.Pages[0].Width.Point, 0);
        Assert.Equal(250, result.Pages[1].Width.Point, 0);
    }

    private string CreatePdfWithRotation(int pages, double width, double height, int rotation)
    {
        var path = Path.Combine(_root, $"rot_{Guid.NewGuid():N}.pdf");
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            page.Width = new PdfSharp.Drawing.XUnit(width);
            page.Height = new PdfSharp.Drawing.XUnit(height);
            page.Rotate = rotation;
        }
        doc.Save(path);
        return path;
    }

    [Fact]
    public void Merge_WritesAtomically_NoTempFileLeftOnSuccess()
    {
        var a = CreatePdf(2);
        var b = CreatePdf(2);
        var merger = NewMerger();
        var output = Path.Combine(_root, "atomic.pdf");

        merger.Merge(new[] { a, b }, output);

        Assert.True(File.Exists(output));
        var tmpLeftovers = Directory.EnumerateFiles(_root, "*.tmp.*.pdf").ToArray();
        Assert.Empty(tmpLeftovers);
    }

    [Fact]
    public void Merge_OverwritesExistingOutput()
    {
        var a = CreatePdf(2);
        var b = CreatePdf(3);
        var output = Path.Combine(_root, "overwrite.pdf");
        File.WriteAllText(output, "old-data");

        var merger = NewMerger();
        merger.Merge(new[] { a, b }, output);

        Assert.True(File.Exists(output));
        using var doc = OpenPdf(output);
        Assert.Equal(5, doc.PageCount);
        Assert.NotEqual(0, new FileInfo(output).Length);
    }

    [Fact]
    public void SliceThenMerge_Roundtrip_TenPages()
    {
        var source = CreatePdf(10);
        var slice = Path.Combine(_root, "slice.pdf");
        var slicer = new PhysicalPageSlicing.PdfSharpPageExtractor(
            NullLogger<PhysicalPageSlicing.PdfSharpPageExtractor>.Instance);
        slicer.Extract(source, new[] { 2, 4, 6, 8 }, slice);

        var merger = NewMerger();
        var output = Path.Combine(_root, "roundtrip.pdf");
        var total = merger.Merge(new[] { source, slice }, output);

        Assert.Equal(14, total);
        using var doc = OpenPdf(output);
        Assert.Equal(14, doc.PageCount);
    }

    [Fact]
    public void Merge_Throws_NoSources()
    {
        var merger = NewMerger();
        var ex = Assert.Throws<PdfMergeException>(() =>
            merger.Merge(Array.Empty<string>(), Path.Combine(_root, "x.pdf")));
        Assert.Equal("no_sources", ex.Code);
    }

    [Fact]
    public void Merge_Throws_MissingSource()
    {
        var a = CreatePdf(1);
        var merger = NewMerger();
        var ex = Assert.Throws<PdfMergeException>(() =>
            merger.Merge(new[] { a, Path.Combine(_root, "nope.pdf") }, Path.Combine(_root, "x.pdf")));
        Assert.Equal("missing_source", ex.Code);
    }

    [Fact]
    public void Merge_Throws_UnreadableSource()
    {
        var a = CreatePdf(1);
        var fakePdf = Path.Combine(_root, "fake.pdf");
        File.WriteAllText(fakePdf, "not a pdf");

        var merger = NewMerger();
        var ex = Assert.Throws<PdfMergeException>(() =>
            merger.Merge(new[] { a, fakePdf }, Path.Combine(_root, "x.pdf")));
        Assert.Equal("unreadable_source", ex.Code);
    }

    [Fact]
    public void Merge_CleansUpTemp_OnPreCancelledToken()
    {
        var a = CreatePdf(2);
        var b = CreatePdf(2);
        var merger = NewMerger();
        var output = Path.Combine(_root, "cancelled.pdf");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            merger.Merge(new[] { a, b }, output, cts.Token));

        var tmpLeftovers = Directory.EnumerateFiles(_root, "*.tmp.*.pdf").ToArray();
        Assert.Empty(tmpLeftovers);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Merge_CreatesMissingOutputDirectory()
    {
        var a = CreatePdf(1);
        var nested = Path.Combine(_root, "nested", "deeper");
        var output = Path.Combine(nested, "out.pdf");

        var merger = NewMerger();
        merger.Merge(new[] { a }, output);

        Assert.True(File.Exists(output));
        using var doc = OpenPdf(output);
        Assert.Equal(1, doc.PageCount);
    }
}
