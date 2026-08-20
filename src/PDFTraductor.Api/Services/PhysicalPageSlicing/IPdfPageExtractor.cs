namespace PDFTraductor.Api.Services.PhysicalPageSlicing;

/// <summary>
/// Slices a source PDF so that pdf2zh only ever sees a minimal document
/// containing exactly the pages the user requested. This is a structural
/// page-level copy (not a rasterization): the text layer, vector graphics,
/// fonts and images on the kept pages are preserved as-is. Pages that the
/// user did not request are not present in the sliced output, so pdf2zh
/// cannot accidentally process them even if the consumer forgets the
/// <c>-p</c> argument or the upstream prompt template stops emitting it.
/// </summary>
public interface IPdfPageExtractor
{
    /// <summary>
    /// Creates a new PDF that contains only the specified pages of the
    /// source PDF and writes it to <paramref name="outputPath"/>. The
    /// returned value is the number of pages actually written.
    /// </summary>
    /// <param name="sourcePath">Absolute path to the input PDF.</param>
    /// <param name="pages">
    /// 1-based page numbers to keep, in any order. They will be written
    /// in ascending order to the output. <c>null</c> or empty keeps the
    /// full document.
    /// </param>
    /// <param name="outputPath">
    /// Absolute path of the PDF to write. The parent directory is created
    /// if it does not exist.
    /// </param>
    int Extract(string sourcePath, IReadOnlyList<int> pages, string outputPath);
}
