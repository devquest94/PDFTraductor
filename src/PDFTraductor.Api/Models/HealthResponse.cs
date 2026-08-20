namespace PDFTraductor.Api.Models;

public sealed class HealthResponse
{
    public string Status { get; set; } = "Healthy";
    public bool PdfMathTranslate { get; set; }
    public bool MiniMaxConfigured { get; set; }
    public string? MiniMaxModelName { get; set; }
    public bool? MiniMaxModelVerified { get; set; }
    public bool? MiniMaxModelAvailable { get; set; }
    public string? MiniMaxVerificationMessage { get; set; }
    public string Pdf2ZhExecutable { get; set; } = string.Empty;
}

public sealed class ProblemResponse
{
    public string Error { get; set; } = string.Empty;
    public string? Detail { get; set; }
}
