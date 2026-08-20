namespace PDFTraductor.Api.Services.PdfMerging;

public interface IPdfMerger
{
    int Merge(IReadOnlyList<string> sourcePaths, string outputPath);
    int Merge(IReadOnlyList<string> sourcePaths, string outputPath, CancellationToken cancellationToken);
}

public sealed class PdfMergeException : Exception
{
    public string Code { get; }

    public PdfMergeException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public PdfMergeException(string code, string message, Exception inner)
        : base(message, inner)
    {
        Code = code;
    }
}
