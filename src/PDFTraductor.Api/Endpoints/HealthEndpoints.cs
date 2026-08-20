using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Api.Endpoints;

public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", GetHealthAsync)
            .WithName("GetHealth")
            .WithSummary("Check PDFTraductor dependencies and MiniMax configuration.")
            .WithDescription("Probes pdf2zh on the configured path or PATH and verifies the configured MiniMax Subscription Key/model against the MiniMax /models endpoint. Never returns the key itself. Never invokes pdf2zh with a long timeout — resolution is filesystem-only.")
            .AllowAnonymous();

        return app;
    }

    public static async Task<IResult> GetHealthAsync(
        ISensitiveValueProvider secrets,
        IMiniMaxModelVerifier verifier,
        IOptions<PdfTranslationOptions> pdfOptions,
        IPdf2ZhExecutableResolver executableResolver,
        ILogger<HealthResponse> logger)
    {
        var keyPresent = !string.IsNullOrWhiteSpace(secrets.GetMiniMaxApiKey());
        var modelName = secrets.GetMiniMaxModel();
        var configuredExecutable = pdfOptions.Value.Pdf2ZhExecutable ?? "pdf2zh";

        MiniMaxVerification verification;
        try
        {
            verification = await verifier.VerifyAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            verification = new MiniMaxVerification { Message = "Verification failed: " + ex.Message };
        }

        var resolution = executableResolver.Resolve();

        var response = new HealthResponse
        {
            Status = resolution.Found ? "Healthy" : "Degraded",
            PdfMathTranslate = resolution.Found,
            MiniMaxConfigured = keyPresent,
            MiniMaxModelName = modelName,
            MiniMaxModelVerified = verification.NetworkReachable,
            MiniMaxModelAvailable = verification.NetworkReachable ? verification.ModelAvailable : (bool?)null,
            MiniMaxVerificationMessage = verification.Message,
            Pdf2ZhExecutable = resolution.Found
                ? resolution.ResolvedPath ?? configuredExecutable
                : $"{configuredExecutable} (not found — {resolution.Explanation})"
        };

        logger.LogInformation(
            "Health pdf2zh={Pdf2Zh} resolved={Resolved} key={Key} modelVerified={Verified} modelAvailable={Available}",
            resolution.Found, response.Pdf2ZhExecutable, keyPresent,
            verification.NetworkReachable, verification.ModelAvailable);

        if (!resolution.Found)
        {
            logger.LogWarning("pdf2zh resolution failed: {Explanation}", resolution.Explanation);
        }

        return Results.Ok(response);
    }
}
