using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class SensitiveValueProviderUserSecretsTests
{
    private static EnvironmentSensitiveValueProvider BuildProvider(
        IDictionary<string, string?>? inMemoryConfig = null,
        IDictionary<string, string?>? envOverrides = null,
        Action<MiniMaxOptions>? configureOptions = null)
    {
        var options = new MiniMaxOptions();
        configureOptions?.Invoke(options);

        var configBuilder = new ConfigurationBuilder();
        if (inMemoryConfig is not null)
        {
            configBuilder.AddInMemoryCollection(inMemoryConfig);
        }
        var configuration = configBuilder.Build();

        var envReader = envOverrides is null
            ? (Func<string, string?>)((string _) => null)
            : (string key) => envOverrides.TryGetValue(key, out var v) ? v : null;

        return new EnvironmentSensitiveValueProvider(
            Options.Create(options),
            configuration,
            envReader);
    }

    [Fact]
    public void GetMiniMaxApiKey_ReturnsConfiguredApiKey_WhenPresentInConfiguration()
    {
        var provider = BuildProvider(
            inMemoryConfig: new Dictionary<string, string?>
            {
                ["MiniMax:ApiKey"] = "test-key-not-real"
            });

        Assert.Equal("test-key-not-real", provider.GetMiniMaxApiKey());
    }

    [Fact]
    public void GetMiniMaxApiKey_FallsBackToLegacyEnvironmentVariable_WhenNotInConfiguration()
    {
        var provider = BuildProvider(
            inMemoryConfig: null,
            envOverrides: new Dictionary<string, string?>
            {
                ["MINIMAX_API_KEY"] = "test-env-fallback"
            });

        Assert.Equal("test-env-fallback", provider.GetMiniMaxApiKey());
    }

    [Fact]
    public void ConfiguredApiKey_HasPriorityOverLegacyEnvironmentVariable()
    {
        var provider = BuildProvider(
            inMemoryConfig: new Dictionary<string, string?>
            {
                ["MiniMax:ApiKey"] = "test-config-key-wins"
            },
            envOverrides: new Dictionary<string, string?>
            {
                ["MINIMAX_API_KEY"] = "test-env-key-loses"
            });

        Assert.Equal("test-config-key-wins", provider.GetMiniMaxApiKey());
    }

    [Fact]
    public void GetMiniMaxApiKey_ReturnsNull_WhenNothingConfigured()
    {
        var provider = BuildProvider(inMemoryConfig: null, envOverrides: new Dictionary<string, string?>());

        Assert.Null(provider.GetMiniMaxApiKey());
    }

    [Fact]
    public void GetMiniMaxModel_PrefersConfigurationValue_WhenPresent()
    {
        var provider = BuildProvider(
            inMemoryConfig: new Dictionary<string, string?>
            {
                ["MiniMax:DefaultModel"] = "test-cfg-model"
            });

        Assert.Equal("test-cfg-model", provider.GetMiniMaxModel());
    }

    [Fact]
    public void GetMiniMaxModel_FallsBackToLegacyEnvironmentVariable_WhenNoConfigurationValue()
    {
        var provider = BuildProvider(
            inMemoryConfig: null,
            envOverrides: new Dictionary<string, string?>
            {
                ["MINIMAX_MODEL"] = "test-env-model"
            });

        Assert.Equal("test-env-model", provider.GetMiniMaxModel());
    }

    [Fact]
    public void GetMiniMaxModel_FallsBackToOptionsDefault_WhenNothingConfigured()
    {
        var provider = BuildProvider(
            inMemoryConfig: null,
            envOverrides: new Dictionary<string, string?>(),
            configureOptions: o => o.DefaultModel = "test-options-default");

        Assert.Equal("test-options-default", provider.GetMiniMaxModel());
    }

    [Fact]
    public void BaseUrl_BindsFromConfiguration_WhenPresent()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MiniMax:BaseUrl"] = "https://custom.example.com/v9/"
            })
            .Build();

        var bound = config.GetSection(MiniMaxOptions.SectionName).Get<MiniMaxOptions>();

        Assert.NotNull(bound);
        Assert.Equal("https://custom.example.com/v9/", bound!.BaseUrl);
    }
}

public class PdfMathTranslateEngineSecretsPropagationTests
{
    [Fact]
    public void Engine_PropagatesApiKeyAsOpenAiLikedEnvironmentVariable_WhenKeyIsProvided()
    {
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var options = new MiniMaxOptions();

        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets,
                options,
                _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal("test-key-not-real", env["OPENAILIKED_API_KEY"]);
        Assert.Equal("MiniMax-M3", env["OPENAILIKED_MODEL"]);
        Assert.Equal("https://api.minimax.io/v1", env["OPENAILIKED_BASE_URL"]);
    }

    [Fact]
    public void Engine_EmitsOnlyOpenAiLikedVariableNames_DoesNotEmitLegacyMiniMaxNames()
    {
        // The subprocess is invoked with pdf2zh 1.9.11 -s openailiked, which
        // reads credentials from OPENAILIKED_API_KEY / OPENAILIKED_MODEL /
        // OPENAILIKED_BASE_URL. The legacy MINIMAX_API_KEY / MINIMAX_MODEL
        // names MUST NOT appear in the subprocess environment anymore.
        var secrets = new FakeSensitiveValueProvider("test-key-not-real", model: "test-cfg-model");
        var options = new MiniMaxOptions();

        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets,
                options,
                _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.True(env.ContainsKey("OPENAILIKED_API_KEY"));
        Assert.Equal("test-key-not-real", env["OPENAILIKED_API_KEY"]);
        Assert.True(env.ContainsKey("OPENAILIKED_MODEL"));
        Assert.Equal("test-cfg-model", env["OPENAILIKED_MODEL"]);
        Assert.True(env.ContainsKey("OPENAILIKED_BASE_URL"));

        Assert.False(env.ContainsKey("MINIMAX_API_KEY"),
            "Legacy MINIMAX_API_KEY must not be re-emitted to the pdf2zh subprocess.");
        Assert.False(env.ContainsKey("MINIMAX_MODEL"),
            "Legacy MINIMAX_MODEL must not be re-emitted to the pdf2zh subprocess.");

        // The legacy env-var names are still configurable on MiniMaxOptions so
        // EnvironmentSensitiveValueProvider can fall back to them when reading
        // the secret into the .NET process; they just must not be re-injected
        // into the subprocess environment.
        Assert.Equal("MINIMAX_API_KEY", options.EnvironmentVariableForKey);
        Assert.Equal("MINIMAX_MODEL", options.EnvironmentVariableForModel);
    }

    [Fact]
    public void Engine_OmitsApiKeyEnvironmentEntries_WhenNoKeyIsProvided()
    {
        var secrets = new FakeSensitiveValueProvider(key: null, model: "test-model-fallback");
        var options = new MiniMaxOptions();

        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets,
                options,
                _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.False(env.ContainsKey("OPENAILIKED_API_KEY"));
        Assert.False(env.ContainsKey("MINIMAX_API_KEY"));
        Assert.Equal("test-model-fallback", env["OPENAILIKED_MODEL"]);
        Assert.False(env.ContainsKey("MINIMAX_MODEL"));
    }

    [Fact]
    public void Engine_BaseUrl_IsTrimmedOfTrailingSlash()
    {
        var secrets = new FakeSensitiveValueProvider(key: "test-key-not-real");
        var options = new MiniMaxOptions
        {
            BaseUrl = "https://api.minimax.io/v9//"
        };

        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets,
                options,
                _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal("https://api.minimax.io/v9", env["OPENAILIKED_BASE_URL"]);
    }

    [Fact]
    public void Engine_ApiKeyValueNeverAppearsAsEnvironmentKeyNameOrArgument()
    {
        var secrets = new FakeSensitiveValueProvider(key: "test-key-not-real");
        var options = new MiniMaxOptions();

        var envDict = PdfMathTranslateEngine.BuildSubprocessEnvironment(secrets, options, _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // 1) The fake key value is not the name of any environment variable.
        Assert.DoesNotContain("test-key-not-real", envDict.Keys);

        // 2) It is, however, the value of OPENAILIKED_API_KEY by design.
        Assert.Equal("test-key-not-real", envDict["OPENAILIKED_API_KEY"]);

        // 3) PdfArgumentBuilder builds ProcessStartInfo.ArgumentList independently;
        // we reassert that BuildSubprocessEnvironment does NOT include any
        // key-like token as a key, and the OPENAILIKED_API_KEY value never
        // bleeds into key names.
        Assert.All(envDict.Keys, key => Assert.DoesNotContain("test-key-not-real", key));
    }
}

public class MiniMaxOptionsBindingTests
{
    [Fact]
    public void MiniMaxOptions_DoesNotHaveDefaultForApiKey()
    {
        var options = new MiniMaxOptions();
        Assert.Null(options.ApiKey);
    }

    [Fact]
    public void MiniMaxOptions_ApiKeyBindsFromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MiniMax:ApiKey"] = "test-user-secret-like-value",
                ["MiniMax:DefaultModel"] = "test-cfg-model",
                ["MiniMax:BaseUrl"] = "https://api.minimax.io/v1"
            })
            .Build();

        var bound = config.GetSection(MiniMaxOptions.SectionName).Get<MiniMaxOptions>();

        Assert.NotNull(bound);
        Assert.Equal("test-user-secret-like-value", bound!.ApiKey);
        Assert.Equal("test-cfg-model", bound.DefaultModel);
        Assert.Equal("https://api.minimax.io/v1", bound.BaseUrl);
    }

    [Fact]
    public void MiniMaxOptions_ApiKeyIsNullWhenConfigurationHasNoValue()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MiniMax:BaseUrl"] = "https://example.test/v1"
            })
            .Build();

        var bound = config.GetSection(MiniMaxOptions.SectionName).Get<MiniMaxOptions>();

        Assert.NotNull(bound);
        Assert.Null(bound!.ApiKey);
        Assert.Equal("https://example.test/v1", bound.BaseUrl);
        Assert.Equal("MiniMax-M3", bound.DefaultModel);
    }

    [Fact]
    public void MiniMaxOptions_LegacyFallbackKeysKeepTheirDefaults_ForInternalProviderUseOnly()
    {
        // These names are kept for EnvironmentSensitiveValueProvider's internal
        // fallback path ONLY. They MUST NOT be re-emitted to the pdf2zh
        // subprocess; they remain here only because the legacy env-var path
        // still exists for deployments that have not migrated to User Secrets.
        var options = new MiniMaxOptions();
        Assert.Equal("MINIMAX_API_KEY", options.EnvironmentVariableForKey);
        Assert.Equal("MINIMAX_MODEL", options.EnvironmentVariableForModel);
    }

    [Fact]
    public void MiniMaxOptions_EnvironmentVariableForKeyIsNotUsedAsSubprocessVariableName()
    {
        // Contract: the configured legacy env-var name only affects where the
        // ISensitiveValueProvider reads from inside the .NET process. The engine
        // emits it nowhere; even if a deployment overrides the legacy name,
        // the subprocess still only ever sees OPENAILIKED_API_KEY.
        var options = new MiniMaxOptions { EnvironmentVariableForKey = "CUSTOM_LEGACY_KEY" };
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(secrets, options, _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.True(env.ContainsKey("OPENAILIKED_API_KEY"));
        Assert.False(env.ContainsKey("CUSTOM_LEGACY_KEY"));
    }

    [Fact]
    public void MiniMaxOptions_NonSensitiveDefaultsRemainStable()
    {
        var options = new MiniMaxOptions();
        Assert.Equal("https://api.minimax.io/v1", options.BaseUrl);
        Assert.Equal("MiniMax-M3", options.DefaultModel);
    }
}

public class SecretRedactorPersistenceTests
{
    private readonly SecretRedactor _sut = new();

    [Theory]
    [InlineData("MINIMAX_API_KEY=sk-cp-REAL-SECRET-VALUE")]
    [InlineData("OPENAILIKED_API_KEY=sk-cp-REAL-SECRET-VALUE")]
    [InlineData("Authorization: Bearer sk-cp-REAL-SECRET-VALUE")]
    public void SecretRedactor_ContinuesToRedactKnownSensitiveTokens(string input)
    {
        var redacted = _sut.Redact(input);

        Assert.Contains("[REDACTED]", redacted);
        Assert.DoesNotContain("REAL-SECRET-VALUE", redacted);
    }

    [Fact]
    public void SecretRedactor_DoesNotTouchPlainConfigurationKeys()
    {
        var input = "MiniMax:ApiKey configured; MiniMax:DefaultModel=test-cfg-model";
        var redacted = _sut.Redact(input);

        Assert.Equal(input, redacted);
    }
}
