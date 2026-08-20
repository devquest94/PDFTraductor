using System.Text.Json;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class JobRecordBackwardCompatibilityTests
{
    [Fact]
    public void LegacyFields_StillPresent_AndDefaulted()
    {
        var job = new JobRecord
        {
            OriginalFileName = "doc.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es"
        };

        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal("en", job.SourceLanguage);
        Assert.Equal("es", job.TargetLanguage);
        Assert.True((DateTime.UtcNow - job.CreatedAt).TotalSeconds < 10);
        Assert.Null(job.Error);
        Assert.Null(job.Pages);
        Assert.Null(job.OutputFileName);
    }

    [Fact]
    public void StatusTransitions_StillWork()
    {
        var job = new JobRecord { Status = JobStatus.Queued };
        job.Status = JobStatus.Processing;
        Assert.Equal(JobStatus.Processing, job.Status);
        job.Status = JobStatus.Completed;
        Assert.Equal(JobStatus.Completed, job.Status);
    }

    [Fact]
    public void NewFields_DefaultToNullOrZero_NotPresent_Legacy()
    {
        var job = new JobRecord();
        Assert.Null(job.DocumentPageCount);
        Assert.Null(job.DocumentSha256);
        Assert.Null(job.DocumentBytes);
        Assert.Null(job.ChunkPlan);
        Assert.Null(job.TotalChunks);
        Assert.Equal(0, job.CompletedChunks);
        Assert.Equal(0, job.FailedChunks);
        Assert.Equal(0, job.CancelledChunks);
        Assert.Null(job.ChunksUpdatedAt);
        Assert.Null(job.Progress);
        Assert.Null(job.ConfigSnapshot);
    }

    [Fact]
    public void Serialization_WithoutNewFields_RoundtripsAsLegacyJob()
    {
        var original = new JobRecord
        {
            OriginalFileName = "legacy.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Pages = "232-234"
        };
        var json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<JobRecord>(json)!;

        Assert.Equal(original.Id, deserialized.Id);
        Assert.Equal(original.OriginalFileName, deserialized.OriginalFileName);
        Assert.Equal(original.Pages, deserialized.Pages);
        Assert.Null(deserialized.ChunkPlan);
        Assert.Null(deserialized.Progress);
    }

    [Fact]
    public void Serialization_WithNewFields_Roundtrips()
    {
        var plan = new List<PageRange> { new(232, 281), new(282, 331) };
        var snapshot = new JobConfigSnapshot
        {
            ChunkSizePages = 50,
            MaxConcurrentChunks = 1
        };
        var original = new JobRecord
        {
            OriginalFileName = "doc.pdf",
            ChunkPlan = plan,
            TotalChunks = 2,
            CompletedChunks = 1,
            FailedChunks = 0,
            CancelledChunks = 0,
            DocumentPageCount = 434,
            DocumentSha256 = "abc",
            DocumentBytes = 1234,
            Progress = new TranslationChunkProgress
            {
                Total = 2,
                Completed = 1,
                Pending = 1,
                UpdatedAt = DateTime.UtcNow
            },
            ConfigSnapshot = snapshot
        };
        var json = JsonSerializer.Serialize(original);
        var d = JsonSerializer.Deserialize<JobRecord>(json)!;

        Assert.NotNull(d.ChunkPlan);
        Assert.Equal(2, d.ChunkPlan!.Count);
        Assert.Equal(new PageRange(232, 281), d.ChunkPlan[0]);
        Assert.Equal(2, d.TotalChunks);
        Assert.Equal(1, d.CompletedChunks);
        Assert.Equal(434, d.DocumentPageCount);
        Assert.NotNull(d.Progress);
        Assert.Equal(2, d.Progress!.Total);
        Assert.NotNull(d.ConfigSnapshot);
        Assert.Equal(50, d.ConfigSnapshot!.ChunkSizePages);
    }

    [Fact]
    public void ConfigSnapshot_DoesNotContainApiKeyOrSecrets()
    {
        var snapshot = new JobConfigSnapshot();
        var json = JsonSerializer.Serialize(snapshot);

        Assert.DoesNotContain("apiKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("key", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bearer", json);
    }

    [Fact]
    public void StatusDetail_RemainsJsonIgnored()
    {
        var json = JsonSerializer.Serialize(new JobRecord
        {
            StatusDetail = "internal-detail-not-serialized"
        });
        Assert.DoesNotContain("internal-detail-not-serialized", json);
        Assert.DoesNotContain("StatusDetail", json);
    }
}
