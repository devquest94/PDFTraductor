using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PDFTraductor.Tests;

public class OpenApiMultipartBodyTests : IClassFixture<OpenApiMultipartBodyTests.Factory>
{
    private readonly Factory _factory;

    public OpenApiMultipartBodyTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task CreateTranslation_DescribesMultipartFormDataWithExpectedProperties()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rawJson = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawJson);
        Assert.True(doc.RootElement.TryGetProperty("paths", out var pathsElement), "Missing 'paths' in swagger document.");
        Assert.True(pathsElement.TryGetProperty("/api/translations", out var translationsElement),
            "Missing '/api/translations' path in swagger document.");
        Assert.True(translationsElement.TryGetProperty("post", out var postElement),
            "Missing 'post' operation in swagger document.");

        Assert.True(postElement.TryGetProperty("summary", out var summary));
        Assert.Equal("Upload a PDF and queue a translation.", summary.GetString());

        Assert.True(postElement.TryGetProperty("description", out var description));
        Assert.Contains("MultipartReader", description.GetString());

        Assert.True(postElement.TryGetProperty("requestBody", out var requestBody),
            "POST /api/translations must declare a requestBody in swagger.");
        Assert.True(requestBody.TryGetProperty("required", out var requiredProp));
        Assert.True(requiredProp.GetBoolean());

        Assert.True(requestBody.TryGetProperty("content", out var content),
            "requestBody must declare content types.");
        Assert.True(content.TryGetProperty("multipart/form-data", out var multipart),
            "Content-Type multipart/form-data must be described.");

        Assert.True(multipart.TryGetProperty("schema", out var schema), "Multipart schema missing.");
        Assert.Equal("object", schema.GetProperty("type").GetString());

        Assert.True(schema.TryGetProperty("required", out var required));
        var requiredArr = required.EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("file", requiredArr);

        Assert.True(schema.TryGetProperty("properties", out var properties),
            "Properties must be described.");

        Assert.True(properties.TryGetProperty("file", out var fileProp),
            "Property 'file' must be described.");
        Assert.Equal("string", fileProp.GetProperty("type").GetString());
        Assert.Equal("binary", fileProp.GetProperty("format").GetString());
        Assert.Equal("PDF file to translate.", fileProp.GetProperty("description").GetString());

        Assert.True(properties.TryGetProperty("sourceLanguage", out var srcProp));
        Assert.Equal("string", srcProp.GetProperty("type").GetString());
        Assert.Equal("Source language code.", srcProp.GetProperty("description").GetString());
        Assert.True(srcProp.TryGetProperty("default", out var srcDefault));
        Assert.Equal("en", srcDefault.GetString());

        Assert.True(properties.TryGetProperty("targetLanguage", out var tgtProp));
        Assert.Equal("string", tgtProp.GetProperty("type").GetString());
        Assert.Equal("Target language code.", tgtProp.GetProperty("description").GetString());
        Assert.True(tgtProp.TryGetProperty("default", out var tgtDefault));
        Assert.Equal("es", tgtDefault.GetString());

        Assert.True(properties.TryGetProperty("pages", out var pagesProp));
        Assert.Equal("string", pagesProp.GetProperty("type").GetString());
        Assert.True(pagesProp.TryGetProperty("example", out var pagesExample));
        Assert.Equal("1-10", pagesExample.GetString());

        Assert.True(postElement.TryGetProperty("responses", out var responses));
        Assert.True(responses.TryGetProperty("202", out var accepted));
        Assert.Equal("Translation accepted and queued.", accepted.GetProperty("description").GetString());
        Assert.True(responses.TryGetProperty("400", out _));
        Assert.True(responses.TryGetProperty("413", out _));
        Assert.True(responses.TryGetProperty("415", out _));
    }

    [Fact]
    public async Task DumpSwaggerJson_ToTempFile_ForManualInspection()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var outPath = Path.Combine(Path.GetTempPath(), "pdftrad-swagger-dump.json");
        await File.WriteAllTextAsync(outPath, json);
        _dumpPath = outPath;
    }

    public static string DumpPath => _dumpPath;
    private static string _dumpPath = string.Empty;

    [Fact]
    public async Task GuidEndpointsDocumentIdAsUuidPathParameter()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rawJson = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawJson);
        var paths = doc.RootElement.GetProperty("paths");

        foreach (var path in new[] { "/api/translations/{id}", "/api/translations/{id}/download", "/api/translations/{id}/cancel" })
        {
            Assert.True(paths.TryGetProperty(path, out var element),
                $"Path '{path}' must be present in swagger doc.");
            var methodProperty = path.EndsWith("download", StringComparison.OrdinalIgnoreCase) ? "get" : "delete";
            var altMethod = path.EndsWith("cancel", StringComparison.OrdinalIgnoreCase) ? "post" : "get";
            JsonElement op;
            if (path.EndsWith("cancel"))
            {
                Assert.True(element.TryGetProperty("post", out op), $"POST operation missing for '{path}'.");
            }
            else
            {
                Assert.True(element.TryGetProperty("get", out op), $"GET operation missing for '{path}'.");
            }

            Assert.True(op.TryGetProperty("parameters", out var parameters) && parameters.GetArrayLength() > 0,
                $"Operation '{path}' must declare its parameters.");
            var idParam = parameters.EnumerateArray().First();
            Assert.Equal("id", idParam.GetProperty("name").GetString());
            Assert.Equal("path", idParam.GetProperty("in").GetString());
            Assert.True(idParam.GetProperty("required").GetBoolean());
            var schema = idParam.GetProperty("schema");
            Assert.Equal("string", schema.GetProperty("type").GetString());
            Assert.Equal("uuid", schema.GetProperty("format").GetString());
        }
    }

    [Fact]
    public async Task HealthEndpointIsDocumented()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rawJson = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawJson);
        Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/health", out var healthPath));
        Assert.True(healthPath.TryGetProperty("get", out var get));
        Assert.Equal("Check PDFTraductor dependencies and MiniMax configuration.",
            get.GetProperty("summary").GetString());
        Assert.True(get.GetProperty("responses").TryGetProperty("200", out _));
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                var inputDir = Path.Combine(Path.GetTempPath(), "pdftrad_input_" + Guid.NewGuid().ToString("N"));
                var jobsDir = Path.Combine(Path.GetTempPath(), "pdftrad_jobs_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(inputDir);
                Directory.CreateDirectory(jobsDir);

                services.RemoveAll<PDFTraductor.Api.Services.IInputPathGuard>();
                services.RemoveAll<PDFTraductor.Api.Services.IJobsPathGuard>();
                services.RemoveAll<PDFTraductor.Api.Services.IJobStore>();
                services.RemoveAll<PDFTraductor.Api.Services.ITranslationQueue>();
                services.RemoveAll<PDFTraductor.Api.Services.IMiniMaxModelVerifier>();
                services.RemoveAll<PDFTraductor.Api.Services.IPdfTranslationEngine>();
                services.RemoveAll<PDFTraductor.Api.Logging.ISensitiveValueProvider>();

                var inputGuard = new PDFTraductor.Api.Services.InputPathGuard(inputDir);
                var jobsGuard = new PDFTraductor.Api.Services.JobsPathGuard(jobsDir);
                services.AddSingleton<PDFTraductor.Api.Services.IInputPathGuard>(inputGuard);
                services.AddSingleton<PDFTraductor.Api.Services.IJobsPathGuard>(jobsGuard);
                services.AddSingleton<PDFTraductor.Api.Services.IJobStore>(new PDFTraductor.Tests.Fakes.FakeJobStore(jobsGuard.Root));
                services.AddSingleton<PDFTraductor.Api.Services.ITranslationQueue>(new PDFTraductor.Tests.Fakes.FakeTranslationQueue());
                services.AddSingleton<PDFTraductor.Api.Services.IMiniMaxModelVerifier>(new NoopVerifier());
                services.AddSingleton<PDFTraductor.Api.Services.IPdfTranslationEngine>(new PDFTraductor.Tests.Fakes.FakeEngine());
                services.AddSingleton<PDFTraductor.Api.Logging.ISensitiveValueProvider>(new PDFTraductor.Tests.Fakes.FakeSensitiveValueProvider("sk-cp-FakeButOk1234567890"));

                services.PostConfigure<PDFTraductor.Api.Configuration.PdfTranslationOptions>(o =>
                {
                    o.InputDirectory = inputDir;
                    o.JobsDirectory = jobsDir;
                    o.PromptPath = Path.Combine(AppContext.BaseDirectory, "prompt-stub.txt");
                    o.MaxPdfSizeMB = 1;
                });
            });
        }
    }

    private sealed class NoopVerifier : PDFTraductor.Api.Services.IMiniMaxModelVerifier
    {
        public Task<PDFTraductor.Api.Models.MiniMaxVerification> VerifyAsync(CancellationToken cancellationToken)
            => Task.FromResult(new PDFTraductor.Api.Models.MiniMaxVerification
            {
                KeyPresent = true,
                NetworkAttempted = true,
                NetworkReachable = true,
                KeyValid = true,
                ModelAvailable = true,
                ModelName = "MiniMax-M3",
                Message = "Stub"
            });

        public PDFTraductor.Api.Models.MiniMaxVerification GetCachedIfFresh() => new()
        {
            NetworkAttempted = true,
            NetworkReachable = true,
            KeyValid = true,
            ModelAvailable = true,
            Message = "Stub"
        };
    }
}
