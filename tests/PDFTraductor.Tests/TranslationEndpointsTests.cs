using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Endpoints;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Tests.Fakes;
using Xunit;



namespace PDFTraductor.Tests;

public class TranslationEndpointsTests
{
    [Fact]
    public async Task CreateTranslation_ReturnsGuid_WhenApiKeyMissing()
    {
        await using var factory = BuildFactory(sensitiveKey: null);
        var client = factory.CreateClient();

        using var content = BuildMultipart();
        var response = await client.PostAsync("/api/translations", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("MissingApiKey", body!.Error);
    }

    [Fact]
    public async Task CreateTranslation_ReturnsGuid_WhenEverythingIsOk()
    {
        await using var factory = BuildFactory(sensitiveKey: "sk-cp-FakeButOk1234567890");
        var client = factory.CreateClient();

        using var content = BuildMultipart();
        var response = await client.PostAsync("/api/translations", content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<TranslationResponse>();
        Assert.NotEqual(Guid.Empty, body!.Id);
        Assert.Equal("Queued", body.Status);
        Assert.Equal("software-engineering.pdf", body.FileName);
    }

    [Fact]
    public async Task GetTranslation_ReturnsNotFound_ForUnknownId()
    {
        await using var factory = BuildFactory(sensitiveKey: "sk-cp-FakeButOk1234567890");
        var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/translations/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DeleteTranslation_ReturnsNoContent()
    {
        await using var factory = BuildFactory(sensitiveKey: "sk-cp-FakeButOk1234567890");
        var client = factory.CreateClient();

        var response = await client.DeleteAsync($"/api/translations/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task CreateTranslation_RejectsBadMagicNumber()
    {
        await using var factory = BuildFactory(sensitiveKey: "sk-cp-FakeButOk1234567890");
        var client = factory.CreateClient();

        using var content = BuildMultipart(pdfBody: new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A });
        var response = await client.PostAsync("/api/translations", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("bad_magic_number", body!.Error);
    }

    private static TranslationFactory BuildFactory(string? sensitiveKey)
    {
        return new TranslationFactory(sensitiveKey);
    }

    private static MultipartFormDataContent BuildMultipart(byte[]? pdfBody = null)
    {
        pdfBody ??= CreatePdfBytes(512);
        var content = new MultipartFormDataContent("----TestBoundary123");
        var byteContent = new ByteArrayContent(pdfBody);
        byteContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        content.Add(byteContent, "file", "software-engineering.pdf");
        content.Add(new StringContent("en"), "sourceLanguage");
        content.Add(new StringContent("es"), "targetLanguage");
        content.Add(new StringContent("1-10"), "pages");
        return content;
    }

    private static byte[] CreatePdfBytes(int sizeHint)
    {
        var head = "%PDF-1.7\n"u8.ToArray();
        var tail = new byte[Math.Max(0, sizeHint - head.Length)];
        Array.Fill(tail, (byte)0x20);
        var combined = new byte[head.Length + tail.Length];
        Buffer.BlockCopy(head, 0, combined, 0, head.Length);
        Buffer.BlockCopy(tail, 0, combined, head.Length, tail.Length);
        return combined;
    }

    public sealed class TranslationFactory : WebApplicationFactory<Program>
    {
        private readonly string? _sensitiveKey;

        public TranslationFactory(string? sensitiveKey)
        {
            _sensitiveKey = sensitiveKey;
            Jobs = new FakeJobStore();
            Queue = new FakeTranslationQueue();
            Engine = new FakeEngine();
            Sensitive = new FakeSensitiveValueProvider(sensitiveKey);
            Verifier = new NoopVerifier();

            EnsureDirs();
        }

        public FakeJobStore Jobs { get; }
        public FakeTranslationQueue Queue { get; }
        public FakeEngine Engine { get; }
        public FakeSensitiveValueProvider Sensitive { get; }
        public NoopVerifier Verifier { get; }
        public string InputDir { get; private set; } = string.Empty;
        public string JobsDir { get; private set; } = string.Empty;

        private void EnsureDirs()
        {
            InputDir = Path.Combine(Path.GetTempPath(), "pdftrad_input_" + Guid.NewGuid().ToString("N"));
            JobsDir = Path.Combine(Path.GetTempPath(), "pdftrad_jobs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(InputDir);
            Directory.CreateDirectory(JobsDir);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISensitiveValueProvider>();
                services.AddSingleton<ISensitiveValueProvider>(_ => Sensitive);

                services.RemoveAll<IInputPathGuard>();
                services.AddSingleton<IInputPathGuard>(_ => new InputPathGuard(InputDir));
                services.RemoveAll<IJobsPathGuard>();
                services.AddSingleton<IJobsPathGuard>(_ => new JobsPathGuard(JobsDir));

                services.RemoveAll<IJobStore>();
                services.AddSingleton<IJobStore>(_ => Jobs);

                services.RemoveAll<ITranslationQueue>();
                services.AddSingleton<ITranslationQueue>(_ => Queue);

                services.RemoveAll<IPdfTranslationEngine>();
                services.AddSingleton<IPdfTranslationEngine>(_ => Engine);

                services.RemoveAll<IMiniMaxModelVerifier>();
                services.AddSingleton<IMiniMaxModelVerifier>(_ => Verifier);

                services.Configure<PdfTranslationOptions>(o =>
                {
                    o.InputDirectory = InputDir;
                    o.JobsDirectory = JobsDir;
                    o.PromptPath = Path.Combine(AppContext.BaseDirectory, "prompt-stub.txt");
                    o.MaxPdfSizeMB = 1;
                });
            });
        }
    }

    public sealed class NoopVerifier : IMiniMaxModelVerifier
    {
        public Task<MiniMaxVerification> VerifyAsync(CancellationToken cancellationToken)
            => Task.FromResult(new MiniMaxVerification
            {
                KeyPresent = true,
                NetworkAttempted = true,
                NetworkReachable = true,
                KeyValid = true,
                ModelAvailable = true,
                ModelName = "MiniMax-M3",
                Message = "Stub for tests"
            });

        public MiniMaxVerification GetCachedIfFresh() => new()
        {
            NetworkAttempted = true,
            NetworkReachable = true,
            KeyValid = true,
            ModelAvailable = true,
            Message = "Stub"
        };
    }
}
