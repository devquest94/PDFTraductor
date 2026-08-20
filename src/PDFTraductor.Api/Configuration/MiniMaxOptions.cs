namespace PDFTraductor.Api.Configuration;

public sealed class MiniMaxOptions
{
    public const string SectionName = "MiniMax";

    // API key. NO default value. Bound from IConfiguration sources:
    //   1. User Secrets (when ASPNETCORE_ENVIRONMENT=Development and the
    //      project has <UserSecretsId> in PDFTraductor.Api.csproj).
    //   2. Environment variables (any provider that has been registered
    //      into builder.Configuration, e.g. AddEnvironmentVariables()).
    //   3. appsettings*.json (excluding appsettings.json, which has this
    //      property explicitly omitted).
    // The runtime resolution (with legacy MINIMAX_API_KEY fallback) lives
    // in EnvironmentSensitiveValueProvider.
    public string? ApiKey { get; set; }

    // Non-sensitive defaults; safe to ship in appsettings.json.
    public string BaseUrl { get; set; } = "https://api.minimax.io/v1";

    public string DefaultModel { get; set; } = "MiniMax-M3";

    // Legacy env var names. The IConfiguration values take precedence;
    // these are only consulted when nothing was configured through
    // MiniMax:ApiKey / MiniMax:DefaultModel.
    public string EnvironmentVariableForKey { get; set; } = "MINIMAX_API_KEY";

    public string EnvironmentVariableForModel { get; set; } = "MINIMAX_MODEL";

    public int VerificationCacheSeconds { get; set; } = 300;

    public int VerificationTimeoutSeconds { get; set; } = 10;
}
