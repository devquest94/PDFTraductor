using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;

namespace PDFTraductor.Api.Logging;

public interface ISensitiveValueProvider
{
    string? GetMiniMaxApiKey();
    string GetMiniMaxModel();
}

public sealed class EnvironmentSensitiveValueProvider : ISensitiveValueProvider
{
    private const string ConfigKeyName = "MiniMax:ApiKey";
    private const string ConfigModelName = "MiniMax:DefaultModel";

    private readonly MiniMaxOptions _options;
    private readonly IConfiguration _configuration;
    private readonly Func<string, string?> _environmentReader;

    public EnvironmentSensitiveValueProvider(
        IOptions<MiniMaxOptions> options,
        IConfiguration configuration)
        : this(options, configuration, Environment.GetEnvironmentVariable) { }

    internal EnvironmentSensitiveValueProvider(
        IOptions<MiniMaxOptions> options,
        IConfiguration configuration,
        Func<string, string?> environmentReader)
    {
        _options = options.Value;
        _configuration = configuration;
        _environmentReader = environmentReader;
    }

    /// <summary>
    /// Resolution order for the API key:
    ///   1. MiniMax:ApiKey from IConfiguration (User Secrets in Development,
    ///      environment variables, appsettings*.json, etc.).
    ///   2. Legacy environment variable named by
    ///      MiniMaxOptions.EnvironmentVariableForKey (default MINIMAX_API_KEY).
    ///   3. null when neither is set.
    /// </summary>
    public string? GetMiniMaxApiKey()
    {
        var fromConfig = ReadConfigString(ConfigKeyName);
        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            return fromConfig;
        }

        return ReadEnvironmentString(_options.EnvironmentVariableForKey);
    }

    /// <summary>
    /// Resolution order for the model name:
    ///   1. MiniMax:DefaultModel from IConfiguration (falling back to the
    ///      configured MiniMaxOptions.DefaultModel after binding).
    ///   2. Legacy environment variable named by
    ///      MiniMaxOptions.EnvironmentVariableForModel (default MINIMAX_MODEL).
    ///   3. MiniMaxOptions.DefaultModel as last resort.
    /// </summary>
    public string GetMiniMaxModel()
    {
        var fromConfig = ReadConfigString(ConfigModelName);
        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            return fromConfig;
        }

        var fromEnv = ReadEnvironmentString(_options.EnvironmentVariableForModel);
        return string.IsNullOrWhiteSpace(fromEnv) ? _options.DefaultModel : fromEnv;
    }

    private string? ReadConfigString(string key)
    {
        try
        {
            return _configuration[key];
        }
        catch
        {
            return null;
        }
    }

    private string? ReadEnvironmentString(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        try
        {
            return _environmentReader(name);
        }
        catch
        {
            return null;
        }
    }
}
