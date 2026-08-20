namespace PDFTraductor.Api.Models;

public sealed class MiniMaxVerification
{
    public bool KeyPresent { get; set; }
    public bool NetworkAttempted { get; set; }
    public bool NetworkReachable { get; set; }
    public bool KeyValid { get; set; }
    public bool ModelAvailable { get; set; }
    public string? ModelName { get; set; }
    public string? Message { get; set; }
    public DateTime VerifiedAtUtc { get; set; }

    public bool IsUnknown => !NetworkAttempted || !NetworkReachable;
}
