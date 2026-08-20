using PdfSharp.Pdf.IO;

namespace PDFTraductor.Api.Services.PdfMerging;

internal static class PdfFileInspector
{
    public static bool TryGetPageCount(string path, out int pageCount)
    {
        pageCount = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            pageCount = doc.PageCount;
            return true;
        }
        catch
        {
            pageCount = 0;
            return false;
        }
    }

    public static bool IsReadablePdf(string path)
    {
        return TryGetPageCount(path, out _);
    }

    public static long GetSizeOrZero(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return 0;
        }

        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }
}
