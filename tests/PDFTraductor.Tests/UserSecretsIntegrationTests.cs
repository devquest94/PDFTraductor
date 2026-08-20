using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Endpoints;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

/// <summary>
/// Integration tests proving that ASP.NET Core binding carries
/// MiniMax:ApiKey from configuration (User Secrets in real Development,
/// in-memory configuration in these tests) all the way to
/// <see cref="ISensitiveValueProvider"/> and the endpoint surface.
///
/// These tests do NOT touch the real User Secrets store.
/// </summary>
public class UserSecretsIntegrationTests : IClassFixture<UserSecretsIntegrationTests.Factory>
{
    private const string ConfigKey = "test-key-not-real";

    private readonly Factory _factory;

    public UserSecretsIntegrationTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_ReturnsMiniMaxConfiguredTrue_WhenConfigurationContainsApiKey()
    {
        _factory.SetConfigurationValue("MiniMax:ApiKey", ConfigKey);
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();
        Assert.NotNull(body);
        Assert.True(body!.MiniMaxConfigured, "MiniMaxConfigured should reflect a real configuration value.");
        Assert.Equal("MiniMax-M3", body.MiniMaxModelName);

        // The raw response MUST NOT expose the secret key.
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ConfigKey, raw);
    }

    [Fact]
    public async Task TranslationEndpoint_DoesNotReturnMissingApiKey_WhenConfigurationContainsApiKey()
    {
        _factory.SetConfigurationValue("MiniMax:ApiKey", ConfigKey);
        _factory.SetConfigurationValue("PdfTranslation:InputDirectory", _factory.TempInputDir);
        _factory.SetConfigurationValue("PdfTranslation:JobsDirectory", _factory.TempJobsDir);

        var client = _factory.CreateClient();
        var multipart = BuildMultipart();

        var response = await client.PostAsync("/api/translations", multipart);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("MissingApiKey", responseBody);

        // Even an accepted (Queued) response must never echo the secret.
        Assert.DoesNotContain(ConfigKey, responseBody);
    }

    private static MultipartFormDataContent BuildMultipart()
    {
        var head = "%PDF-1.7\n"u8.ToArray();
        var body = new byte[512];
        Array.Copy(head, body, head.Length);
        for (var i = head.Length; i < body.Length; i++)
        {
            body[i] = 0x20;
        }

        var content = new MultipartFormDataContent("----TestBoundary123");
        var byteContent = new ByteArrayContent(body);
        byteContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        content.Add(byteContent, "file", "software-engineering.pdf");
        content.Add(new StringContent("en"), "sourceLanguage");
        content.Add(new StringContent("es"), "targetLanguage");
        content.Add(new StringContent("1-10"), "pages");
        return content;
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly Dictionary<string, string?> _config = new();

        public string TempInputDir { get; } = Path.Combine(
            Path.GetTempPath(),
            "pdftrad_user_secrets_in_" + Guid.NewGuid().ToString("N"));
        public string TempJobsDir { get; } = Path.Combine(
            Path.GetTempPath(),
            "pdftrad_user_secrets_jobs_" + Guid.NewGuid().ToString("N"));

        public Factory()
        {
            Directory.CreateDirectory(TempInputDir);
            Directory.CreateDirectory(TempJobsDir);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(cfg =>
            {
                cfg.AddInMemoryCollection(_config!);
            });

            builder.ConfigureServices(services =>
            {
                var newInputDir = TempInputDir;
                var newJobsDir = TempJobsDir;
                Directory.CreateDirectory(newInputDir);
                Directory.CreateDirectory(newJobsDir);

                services.RemoveAll<PDFTraductor.Api.Services.IInputPathGuard>();
                services.RemoveAll<PDFTraductor.Api.Services.IJobsPathGuard>();
                services.AddSingleton<PDFTraductor.Api.Services.IInputPathGuard>(
                    new PDFTraductor.Api.Services.InputPathGuard(newInputDir));
                services.AddSingleton<PDFTraductor.Api.Services.IJobsPathGuard>(
                    new PDFTraductor.Api.Services.JobsPathGuard(newJobsDir));

                // Stub the model verifier so a real HTTP probe is never made
                // against api.minimax.io with the fake "test-key-not-real" key.
                services.RemoveAll<IMiniMaxModelVerifier>();
                services.AddSingleton<IMiniMaxModelVerifier>(
                    new AlwaysAvailableMiniMaxVerifier("MiniMax-M3"));

                // Lightweight in-memory job store so the endpoint can persist
                // jobs created by the test without touching the filesystem.
                services.RemoveAll<IJobStore>();
                services.AddSingleton<IJobStore>(new FakeInMemoryJobStore(newJobsDir));

                services.PostConfigure<PdfTranslationOptions>(o =>
                {
                    o.InputDirectory = newInputDir;
                    o.JobsDirectory = newJobsDir;
                    o.PromptPath = Path.Combine(AppContext.BaseDirectory, "prompt-stub.txt");
                    o.MaxPdfSizeMB = 1;
                });
            });

            return base.CreateHost(builder);
        }

        public void SetConfigurationValue(string key, string value)
        {
            _config[key] = value;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (Directory.Exists(TempInputDir))
                {
                    try { Directory.Delete(TempInputDir, recursive: true); } catch { }
                }
                if (Directory.Exists(TempJobsDir))
                {
                    try { Directory.Delete(TempJobsDir, recursive: true); } catch { }
                }
            }
            base.Dispose(disposing);
        }
    }
}

internal sealed class FakeInMemoryJobStore : IJobStore
{
    private readonly Dictionary<Guid, PDFTraductor.Api.Models.JobRecord> _jobs = new();
    private readonly string _jobsDir;

    public FakeInMemoryJobStore(string jobsDir)
    {
        _jobsDir = jobsDir;
    }

    public string GetJobDirectory(Guid id) => Path.Combine(_jobsDir, id.ToString("N"));

    public Task<PDFTraductor.Api.Models.JobRecord> CreateAsync(PDFTraductor.Api.Models.JobRecord record, CancellationToken cancellationToken)
    {
        _jobs[record.Id] = record;
        return Task.FromResult(record);
    }

    public Task<PDFTraductor.Api.Models.JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        _jobs.TryGetValue(id, out var record);
        return Task.FromResult(record);
    }

    public Task SaveAsync(PDFTraductor.Api.Models.JobRecord record, CancellationToken cancellationToken)
    {
        _jobs[record.Id] = record;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        _jobs.Remove(id);
        return Task.CompletedTask;
    }
}

internal sealed class AlwaysAvailableMiniMaxVerifier : IMiniMaxModelVerifier
{
    private readonly string _modelName;

    public AlwaysAvailableMiniMaxVerifier(string modelName)
    {
        _modelName = modelName;
    }

    public Task<PDFTraductor.Api.Models.MiniMaxVerification> VerifyAsync(CancellationToken cancellationToken)
        => Task.FromResult(new PDFTraductor.Api.Models.MiniMaxVerification
        {
            KeyPresent = true,
            NetworkAttempted = true,
            NetworkReachable = true,
            KeyValid = true,
            ModelAvailable = true,
            ModelName = _modelName,
            Message = "Stub for integration tests"
        });

    public PDFTraductor.Api.Models.MiniMaxVerification GetCachedIfFresh() => new()
    {
        NetworkAttempted = true,
        NetworkReachable = true,
        KeyValid = true,
        ModelAvailable = true,
        ModelName = _modelName,
        Message = "Stub"
    };
}
