using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class PhaseFResumeEndpointTests : IClassFixture<PhaseFResumeEndpointTests.Factory>
{
    private readonly Factory _factory;

    public PhaseFResumeEndpointTests(Factory factory)
    {
        _factory = factory;
        factory.Queue.Enqueued.Clear();
        factory.Queue.Cancelled.Clear();
    }

    [Fact]
    public async Task Resume_ReturnsNotFound_WhenJobMissing()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsync($"/api/translations/{Guid.NewGuid()}/resume", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("NotFound", body!.Error);
    }

    [Fact]
    public async Task Resume_Returns409_WhenJobIsQueued()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "q.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Queued
        };

        var response = await client.PostAsync($"/api/translations/{jobId}/resume", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("AlreadyActive", body!.Error);
    }

    [Fact]
    public async Task Resume_Returns409_WhenJobIsProcessing()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "p.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Processing
        };

        var response = await client.PostAsync($"/api/translations/{jobId}/resume", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("AlreadyActive", body!.Error);
    }

    [Fact]
    public async Task Resume_Returns200Idempotent_WhenJobCompleted()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "c.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Completed,
            OutputFileName = "c.es.pdf"
        };

        var response = await client.PostAsync($"/api/translations/{jobId}/resume", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<TranslationResponse>();
        Assert.Equal("Completed", body!.Status);
        Assert.Equal("c.pdf", body.FileName);
        Assert.Empty(_factory.Queue.Enqueued);
    }

    [Fact]
    public async Task Resume_Returns409_WhenJobCancelledWithoutConfirm()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "x.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Cancelled,
            Error = "Cancelled by user.",
            CompletedAt = DateTime.UtcNow.AddMinutes(-5)
        };

        var response = await client.PostAsync($"/api/translations/{jobId}/resume", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ProblemResponse>();
        Assert.Equal("ResumeRequiresConfirm", body!.Error);
        Assert.Empty(_factory.Queue.Enqueued);
    }

    [Fact]
    public async Task Resume_Returns202_WhenJobCancelledWithConfirm_AndCleRequeuesState()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        var original = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "x.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Cancelled,
            Error = "Cancelled by user.",
            CompletedAt = DateTime.UtcNow.AddMinutes(-5),
            OutputFileName = "x.es.pdf",
            OutputFilePath = "/tmp/x.es.pdf"
        };
        _factory.Jobs.Jobs[jobId] = original;

        var response = await client.PostAsync($"/api/translations/{jobId}/resume?confirm=true", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<TranslationResponse>();
        Assert.Equal("Queued", body!.Status);

        Assert.Contains(jobId, _factory.Queue.Enqueued);
        var persisted = _factory.Jobs.Jobs[jobId];
        Assert.Equal(JobStatus.Queued, persisted.Status);
        Assert.Null(persisted.CompletedAt);
        Assert.Null(persisted.Error);
        Assert.Null(persisted.StartedAt);
        Assert.Null(persisted.OutputFileName);
        Assert.Null(persisted.OutputFilePath);
    }

    [Fact]
    public async Task Resume_Returns202_WhenJobFailed_AndCleRequeuesState()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "f.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Failed,
            Error = "Slice extraction failed: bad page",
            CompletedAt = DateTime.UtcNow.AddMinutes(-2)
        };

        var response = await client.PostAsync($"/api/translations/{jobId}/resume", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains(jobId, _factory.Queue.Enqueued);
        var persisted = _factory.Jobs.Jobs[jobId];
        Assert.Equal(JobStatus.Queued, persisted.Status);
        Assert.Null(persisted.CompletedAt);
        Assert.Null(persisted.Error);
    }

    [Fact]
    public async Task Get_ReturnsChunkAggregateFields()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "g.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Processing,
            ChunkingApplied = true,
            TotalChunks = 4,
            CompletedChunks = 2,
            FailedChunks = 1,
            CancelledChunks = 0,
            CurrentChunk = 3,
            RequestedPages = 100,
            CompletedPages = 50,
            OverallProgressPercent = 50.0,
            ActiveProcessingElapsedMs = 12345,
            MergeElapsedMs = 678,
            SliceElapsedMs = 234,
            RetriedChunks = 1,
            PhysicalSlicesCreated = 4,
            ConfigSnapshot = new JobConfigSnapshot
            {
                ChunkingEnabled = true,
                ChunkSizePages = 25
            }
        };

        var response = await client.GetAsync($"/api/translations/{jobId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("chunkingEnabled", out var chunkingEnabled));
        Assert.True(chunkingEnabled.GetBoolean());
        Assert.Equal(25, root.GetProperty("chunkSizePages").GetInt32());
        Assert.Equal(4, root.GetProperty("totalChunks").GetInt32());
        Assert.Equal(2, root.GetProperty("completedChunks").GetInt32());
        Assert.Equal(1, root.GetProperty("failedChunks").GetInt32());
        Assert.Equal(0, root.GetProperty("cancelledChunks").GetInt32());
        Assert.Equal(3, root.GetProperty("currentChunk").GetInt32());
        Assert.Equal(100, root.GetProperty("requestedPages").GetInt32());
        Assert.Equal(50, root.GetProperty("completedPages").GetInt32());
        Assert.Equal(50.0, root.GetProperty("overallProgressPercent").GetDouble());
        Assert.Equal(12345L, root.GetProperty("activeProcessingElapsedMs").GetInt64());
        Assert.Equal(678L, root.GetProperty("mergeElapsedMs").GetInt64());
        Assert.Equal(234L, root.GetProperty("sliceElapsedMs").GetInt64());
        Assert.Equal(1, root.GetProperty("retriedChunks").GetInt32());
        Assert.True(root.GetProperty("chunkingApplied").GetBoolean());
        Assert.Equal(4, root.GetProperty("physicalSlicesCreated").GetInt32());
    }

    [Fact]
    public async Task Get_ReturnsNullChunkFields_WhenSnapshotAbsent()
    {
        var client = _factory.CreateClient();
        var jobId = Guid.NewGuid();
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "n.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Queued
        };

        var response = await client.GetAsync($"/api/translations/{jobId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("chunkingEnabled").ValueKind == JsonValueKind.Null);
        Assert.True(root.GetProperty("chunkSizePages").ValueKind == JsonValueKind.Null);
        Assert.True(root.GetProperty("totalChunks").ValueKind == JsonValueKind.Null);
        Assert.True(root.GetProperty("currentChunk").ValueKind == JsonValueKind.Null);
        Assert.True(root.GetProperty("requestedPages").ValueKind == JsonValueKind.Null);
        Assert.Equal(0, root.GetProperty("completedChunks").GetInt32());
        Assert.Equal(0, root.GetProperty("failedChunks").GetInt32());
        Assert.False(root.GetProperty("chunkingApplied").GetBoolean());
    }

    [Fact]
    public async Task Worker_PersistsFailedWithReason_WhenEngineReportsIncompatibleSnapshot()
    {
        var jobId = Guid.NewGuid();
        var existingSnapshot = new JobConfigSnapshot
        {
            TranslationService = "openailiked",
            Model = "MiniMax-M3",
            BaseUrl = "https://api.minimax.io/v1",
            ChunkingEnabled = true,
            ChunkSizePages = 25,
            MaxConcurrentChunks = 1,
            MaxChunkAttempts = 2,
            RetryBaseDelaySeconds = 5,
            ResumeIncompleteJobs = true,
            DeleteChunkInputsAfterSuccess = true,
            DeleteChunkOutputsAfterMerge = false,
            Threads = 4,
            SkipSubsetFonts = false,
            PromptPath = "tools/prompts/translation-prompt.txt",
            PromptHash = "DEADBEEF",
            PreservationEnabled = true,
            PreservationTechnicalPatternCount = 1,
            PreservationFormulaPatternCount = 1,
            PreservationCharacterPatternCount = 1
        };
        _factory.Jobs.Jobs[jobId] = new JobRecord
        {
            Id = jobId,
            OriginalFileName = "i.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Status = JobStatus.Queued,
            ConfigSnapshot = existingSnapshot
        };
        _factory.Engine.NextOutcome = new TranslationOutcome(
            Success: false,
            ErrorDetail: "Resume aborted: current configuration is incompatible with the snapshot persisted in job.json.",
            MonoOutputPath: null);

        var worker = _factory.CreateWorker(_factory.Services);
        await worker.ProcessJobAsync(jobId, CancellationToken.None);

        var persisted = _factory.Jobs.Jobs[jobId];
        Assert.Equal(JobStatus.Failed, persisted.Status);
        Assert.NotNull(persisted.Error);
        Assert.Contains("incompatible", persisted.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(persisted.CompletedAt);
    }

    [Fact]
    public async Task ResumeEndpoint_DocumentedInSwagger()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var raw = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var paths = doc.RootElement.GetProperty("paths");

        var resumePath = paths.GetProperty("/api/translations/{id}/resume");
        Assert.True(resumePath.TryGetProperty("post", out var post));
        Assert.Equal("Re-queue an existing translation job.", post.GetProperty("summary").GetString());

        var parameters = post.GetProperty("parameters").EnumerateArray().ToList();
        Assert.Contains(parameters, p => p.GetProperty("name").GetString() == "id"
            && p.GetProperty("in").GetString() == "path");
        Assert.Contains(parameters, p => p.GetProperty("name").GetString() == "confirm"
            && p.GetProperty("in").GetString() == "query");

        var responses = post.GetProperty("responses");
        Assert.True(responses.TryGetProperty("202", out _));
        Assert.True(responses.TryGetProperty("200", out _));
        Assert.True(responses.TryGetProperty("404", out _));
        Assert.True(responses.TryGetProperty("409", out _));
    }

    [Fact]
    public async Task GetEndpoint_DocumentsNewChunkFields()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var raw = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var get = doc.RootElement.GetProperty("paths")
            .GetProperty("/api/translations/{id}")
            .GetProperty("get");

        var schemaRef = get.GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json").GetProperty("schema");

        var props = new HashSet<string>();
        if (schemaRef.TryGetProperty("properties", out var properties))
        {
            foreach (var p in properties.EnumerateObject())
            {
                props.Add(p.Name);
            }
        }

        var expected = new[]
        {
            "chunkingEnabled", "chunkSizePages", "totalChunks", "completedChunks",
            "failedChunks", "cancelledChunks", "currentChunk", "requestedPages",
            "completedPages", "overallProgressPercent", "activeProcessingElapsedMs",
            "mergeElapsedMs", "sliceElapsedMs", "retriedChunks", "chunkingApplied",
            "physicalSlicesCreated"
        };

        foreach (var name in expected)
        {
            Assert.Contains(name, props);
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeJobStore Jobs { get; } = new();
        public FakeTranslationQueue Queue { get; } = new();
        public FakeEngine Engine { get; } = new();
        public ITranslationChunkStore Chunks { get; } = new InMemoryTranslationChunkStore(
            _ => string.Empty,
            (_, _) => string.Empty);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PDFTraductor.Api.Services.IJobStore>();
                services.AddSingleton<PDFTraductor.Api.Services.IJobStore>(_ => Jobs);

                services.RemoveAll<PDFTraductor.Api.Services.ITranslationQueue>();
                services.AddSingleton<PDFTraductor.Api.Services.ITranslationQueue>(_ => Queue);

                services.RemoveAll<PDFTraductor.Api.Services.IMiniMaxModelVerifier>();
                services.AddSingleton<PDFTraductor.Api.Services.IMiniMaxModelVerifier>(_ => new NoopVerifier());

                services.RemoveAll<PDFTraductor.Api.Services.IPdfTranslationEngine>();
                services.AddSingleton<PDFTraductor.Api.Services.IPdfTranslationEngine>(_ => Engine);

                services.RemoveAll<PDFTraductor.Api.Services.ITranslationChunkStore>();
                services.AddSingleton<PDFTraductor.Api.Services.ITranslationChunkStore>(_ => Chunks);

                services.RemoveAll<PDFTraductor.Api.Logging.ISensitiveValueProvider>();
                services.AddSingleton<PDFTraductor.Api.Logging.ISensitiveValueProvider>(_ =>
                    new FakeSensitiveValueProvider("sk-cp-FakeButOk1234567890"));

                services.PostConfigure<PDFTraductor.Api.Configuration.PdfTranslationOptions>(o =>
                {
                    o.PromptPath = "tools/prompts/translation-prompt.txt";
                    o.MaxPdfSizeMB = 1;
                });
            });
        }

        public PDFTraductor.Api.Workers.TranslationBackgroundService CreateWorker(IServiceProvider services)
        {
            return ActivatorUtilities.CreateInstance<PDFTraductor.Api.Workers.TranslationBackgroundService>(services,
                Queue, Jobs, Chunks, Engine,
                services.GetRequiredService<PDFTraductor.Api.Logging.ISensitiveValueProvider>(),
                services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PDFTraductor.Api.Configuration.PdfTranslationOptions>>(),
                services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PDFTraductor.Api.Configuration.TechnicalContentPreservationOptions>>(),
                services.GetRequiredService<ILogger<PDFTraductor.Api.Workers.TranslationBackgroundService>>());
        }

        private sealed class NoopVerifier : PDFTraductor.Api.Services.IMiniMaxModelVerifier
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
                    Message = "Stub"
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
}