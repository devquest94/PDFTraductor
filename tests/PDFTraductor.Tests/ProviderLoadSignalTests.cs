using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class ProviderLoadSignalTests
{
    [Fact]
    public void Provider529_IsClassifiedAsOverload()
    {
        var classifier = new ProviderLoadSignalClassifier();
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("HTTP 529 from upstream"));
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("error: overloaded_error, retry later"));
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("server cluster is currently under high load, try again"));
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("529"));
    }

    [Fact]
    public void Provider429_IsClassifiedAsRateLimit()
    {
        var classifier = new ProviderLoadSignalClassifier();
        Assert.Equal(ProviderLoadSignalKind.RateLimit, classifier.Classify("HTTP 429 Too Many Requests"));
        Assert.Equal(ProviderLoadSignalKind.RateLimit, classifier.Classify("rate limit exceeded"));
        Assert.Equal(ProviderLoadSignalKind.RateLimit, classifier.Classify("WARN: 429"));
        Assert.Equal(ProviderLoadSignalKind.RateLimit, classifier.Classify("Too Many Requests"));
    }

    [Fact]
    public void Provider5xx_IsTransient()
    {
        var classifier = new ProviderLoadSignalClassifier();
        Assert.Equal(ProviderLoadSignalKind.Server5xx, classifier.Classify("HTTP 500 Internal Server Error"));
        Assert.Equal(ProviderLoadSignalKind.Server5xx, classifier.Classify("503 Service Unavailable"));
        Assert.Equal(ProviderLoadSignalKind.Server5xx, classifier.Classify("returned 502"));
        Assert.Equal(ProviderLoadSignalKind.Server5xx, classifier.Classify("status=504"));
        Assert.Equal(ProviderLoadSignalKind.None, classifier.Classify("status 404"));
        Assert.Equal(ProviderLoadSignalKind.None, classifier.Classify("ok 200"));
    }

    [Fact]
    public void Classifier_529AlwaysBeatsServer5xxRegex()
    {
        var classifier = new ProviderLoadSignalClassifier();
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("request 529 failed"));
        Assert.Equal(ProviderLoadSignalKind.Overloaded, classifier.Classify("server cluster is currently under high load (code 529)"));
    }

    [Fact]
    public void Classifier_EmptyOrNullLineReturnsNone()
    {
        var classifier = new ProviderLoadSignalClassifier();
        Assert.Equal(ProviderLoadSignalKind.None, classifier.Classify(""));
        Assert.Equal(ProviderLoadSignalKind.None, classifier.Classify(null!));
    }

    [Fact]
    public void RateLimit_429Count_Increments()
    {
        var fakeTime = new FakeTimeProvider();
        fakeTime.SetUtcNow(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var coordinator = new ProviderLoadCoordinator(fakeTime);
        var t = fakeTime.GetUtcNow().UtcDateTime;

        coordinator.Report(ProviderLoadSignalKind.RateLimit, t);
        coordinator.Report(ProviderLoadSignalKind.RateLimit, t);
        coordinator.Report(ProviderLoadSignalKind.RateLimit, t);

        Assert.Equal(3, coordinator.Provider429Count);
        Assert.Equal(3, coordinator.ProviderRateLimitEvents);
        Assert.Equal(0, coordinator.Provider529Count);
        Assert.Equal(0, coordinator.ProviderOverloadEvents);
        Assert.Equal(0, coordinator.Provider5xxCount);
    }

    [Fact]
    public void RateLimit_429Count_Increments_OnDifferentTimeWindow()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.RateLimit, start);
        fakeTime.Advance(TimeSpan.FromMinutes(2));
        coordinator.Report(ProviderLoadSignalKind.RateLimit, fakeTime.GetUtcNow().UtcDateTime);

        Assert.Equal(2, coordinator.Provider429Count);
        Assert.Equal(2, coordinator.ProviderRateLimitEvents);
    }

    [Fact]
    public void RateLimit_DoesNotKillHealthyProcess()
    {
        var classifier = new ProviderLoadSignalClassifier();
        var coordinator = new ProviderLoadCoordinator(TimeProvider.System);
        var recorder = new ProviderLoadEventRecorder();
        var jobId = Guid.NewGuid();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var kind = PdfMathTranslateEngine.ClassifyAndReport(
            jobId,
            "WARN: HTTP 429 Too Many Requests",
            classifier,
            coordinator,
            recorder,
            time);

        Assert.Equal(ProviderLoadSignalKind.RateLimit, kind);
        Assert.Equal(1, coordinator.Provider429Count);
        Assert.Equal(1, coordinator.ProviderRateLimitEvents);
        Assert.Equal(1, coordinator.ProviderCooldownCount);

        var none = PdfMathTranslateEngine.ClassifyAndReport(
            jobId,
            "ok 200",
            classifier,
            coordinator,
            recorder,
            time);
        Assert.Null(none);
        Assert.Equal(1, coordinator.Provider429Count);
        Assert.Equal(0, coordinator.Provider529Count);
        Assert.Equal(0, coordinator.ProviderOverloadEvents);
    }

    [Fact]
    public void RateLimit_ActivatesCooldown_WithSameTimeWindow()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        Assert.False(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.Zero, coordinator.CooldownRemaining);

        coordinator.Report(ProviderLoadSignalKind.RateLimit, start);

        Assert.True(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);
        Assert.Equal(1, coordinator.ProviderCooldownCount);
        Assert.Equal(1, coordinator.ProviderRateLimitEvents);

        fakeTime.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(20), coordinator.CooldownRemaining);

        coordinator.Report(ProviderLoadSignalKind.RateLimit, fakeTime.GetUtcNow().UtcDateTime);

        Assert.Equal(1, coordinator.ProviderCooldownCount);
        Assert.Equal(2, coordinator.ProviderRateLimitEvents);

        fakeTime.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(25), coordinator.CooldownRemaining);

        fakeTime.Advance(TimeSpan.FromSeconds(25));
        Assert.False(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.Zero, coordinator.CooldownRemaining);
    }

    [Fact]
    public void RateLimit_NewCooldownAfterExpiry_IncrementsCooldownCount()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.RateLimit, start);
        Assert.Equal(1, coordinator.ProviderCooldownCount);

        var later = start.AddSeconds(31);
        fakeTime.SetUtcNow(later);
        coordinator.Report(ProviderLoadSignalKind.RateLimit, later);

        Assert.Equal(2, coordinator.ProviderCooldownCount);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);
    }

    [Fact]
    public void ProviderCoordinator_BindsCooldownSeconds_FromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PdfTranslation:Chunking:ProviderOverloadCooldownSeconds"] = "17"
            })
            .Build();

        var chunking = config
            .GetSection(PdfTranslationOptions.SectionName)
            .GetSection(ChunkingOptions.SectionName)
            .Get<ChunkingOptions>()!;

        Assert.Equal(17, chunking.ProviderOverloadCooldownSeconds);

        var coordinator = new ProviderLoadCoordinator(
            TimeProvider.System,
            TimeSpan.FromSeconds(chunking.ProviderOverloadCooldownSeconds));

        Assert.False(coordinator.ShouldPauseNewChunks);
        coordinator.Report(ProviderLoadSignalKind.Overloaded, DateTime.UtcNow);
        Assert.True(coordinator.ShouldPauseNewChunks);
        Assert.InRange(
            coordinator.CooldownRemaining,
            TimeSpan.FromSeconds(16),
            TimeSpan.FromSeconds(17));
    }

    [Fact]
    public void Provider529_DoesNotKillHealthyProcess()
    {
        var classifier = new ProviderLoadSignalClassifier();
        var coordinator = new ProviderLoadCoordinator(TimeProvider.System);
        var recorder = new ProviderLoadEventRecorder();
        var jobId = Guid.NewGuid();
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var kind = PdfMathTranslateEngine.ClassifyAndReport(
            jobId,
            "upstream returned 529 overloaded_error",
            classifier,
            coordinator,
            recorder,
            time);

        Assert.Equal(ProviderLoadSignalKind.Overloaded, kind);
        Assert.Equal(1, coordinator.Provider529Count);
        Assert.Equal(1, coordinator.ProviderOverloadEvents);
        Assert.Equal(1, coordinator.ProviderCooldownCount);

        var none = PdfMathTranslateEngine.ClassifyAndReport(
            jobId,
            "ok 200",
            classifier,
            coordinator,
            recorder,
            time);
        Assert.Null(none);
        Assert.Equal(1, coordinator.Provider529Count);
    }

    [Fact]
    public void Coordinator_CountsMetricTypes()
    {
        var fakeTime = new FakeTimeProvider();
        fakeTime.SetUtcNow(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var coordinator = new ProviderLoadCoordinator(fakeTime);
        var coordTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        coordinator.Report(ProviderLoadSignalKind.RateLimit, coordTime);
        coordinator.Report(ProviderLoadSignalKind.RateLimit, coordTime);
        coordinator.Report(ProviderLoadSignalKind.Overloaded, coordTime);
        coordinator.Report(ProviderLoadSignalKind.Server5xx, coordTime);
        coordinator.Report(ProviderLoadSignalKind.Server5xx, coordTime);
        coordinator.Report(ProviderLoadSignalKind.Server5xx, coordTime);

        Assert.Equal(2, coordinator.Provider429Count);
        Assert.Equal(1, coordinator.Provider529Count);
        Assert.Equal(3, coordinator.Provider5xxCount);
        Assert.Equal(1, coordinator.ProviderOverloadEvents);
        Assert.Equal(1, coordinator.ProviderCooldownCount);
        Assert.Equal(coordTime, coordinator.LastOverloadAtUtc);
    }

    [Fact]
    public void Coordinator_ResumesAfterCooldown()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        Assert.False(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.Zero, coordinator.CooldownRemaining);

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);

        Assert.True(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);

        fakeTime.Advance(TimeSpan.FromSeconds(15));
        Assert.True(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.FromSeconds(15), coordinator.CooldownRemaining);

        fakeTime.Advance(TimeSpan.FromSeconds(15));
        Assert.False(coordinator.ShouldPauseNewChunks);
        Assert.Equal(TimeSpan.Zero, coordinator.CooldownRemaining);
    }

    [Fact]
    public void ProviderOverload_ExtendsCooldown()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);
        Assert.Equal(1, coordinator.ProviderCooldownCount);

        var later = start.AddSeconds(10);
        fakeTime.SetUtcNow(later);
        coordinator.Report(ProviderLoadSignalKind.Overloaded, later);

        Assert.Equal(1, coordinator.ProviderCooldownCount);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);

        fakeTime.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(25), coordinator.CooldownRemaining);
    }

    [Fact]
    public void ProviderOverload_ExtendsCooldown_OverridesExistingCooldown()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        var mid = start.AddSeconds(20);
        fakeTime.SetUtcNow(mid);
        coordinator.Report(ProviderLoadSignalKind.Overloaded, mid);

        Assert.Equal(1, coordinator.ProviderCooldownCount);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);
    }

    [Fact]
    public void ProviderOverload_NewCooldownAfterExpiry_IncrementsCooldownCount()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        Assert.Equal(1, coordinator.ProviderCooldownCount);

        var later = start.AddSeconds(31);
        fakeTime.SetUtcNow(later);
        coordinator.Report(ProviderLoadSignalKind.Overloaded, later);

        Assert.Equal(2, coordinator.ProviderCooldownCount);
        Assert.Equal(TimeSpan.FromSeconds(30), coordinator.CooldownRemaining);
    }

    [Fact]
    public void ProviderOverload_ResetClearsCounters()
    {
        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        coordinator.Report(ProviderLoadSignalKind.RateLimit, start);
        coordinator.Report(ProviderLoadSignalKind.Server5xx, start);

        coordinator.Reset();

        Assert.Equal(0, coordinator.Provider429Count);
        Assert.Equal(0, coordinator.Provider529Count);
        Assert.Equal(0, coordinator.Provider5xxCount);
        Assert.Equal(0, coordinator.ProviderOverloadEvents);
        Assert.Equal(0, coordinator.ProviderCooldownCount);
        Assert.Null(coordinator.LastOverloadAtUtc);
        Assert.False(coordinator.ShouldPauseNewChunks);
    }

    [Fact]
    public async Task ProviderOverload_PausesNewChunkStarts()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_load_cooldown_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var inputDir = Path.Combine(root, "input");
        var jobsDir = Path.Combine(root, "jobs");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(jobsDir);

        var input = Path.Combine(inputDir, "pausetest.pdf");
        CreatePdf(input, 30);

        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);

        var inner = new FakeSinglePdfTranslationEngine();
        var firstChunkInvoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChunkInvoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChunkCanProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        inner.AsyncResolver = async (job, fields, ct) =>
        {
            var chunk = ParseChunkIndex(fields.InputPath!);
            if (chunk == 1)
            {
                firstChunkInvoked.TrySetResult(true);
            }
            else if (chunk == 2)
            {
                secondChunkInvoked.TrySetResult(true);
                await secondChunkCanProceed.Task.WaitAsync(ct);
            }
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            WriteFakePdf(outputPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true,
                ErrorDetail: null,
                MonoOutputPath: outputPath,
                PagesCompletedObserved: null,
                LastObservedPhaseProgress: null,
                OutputSizeBytes: 1,
                PeakWorkingSetMb: null,
                CpuTimeMs: null,
                ExitCode: 0);
        };

        var harness = BuildHarness(root, jobsDir, inner, coordinator, fakeTime);
        var job = harness.NewJob("pausetest.pdf", input);
        var fields = harness.NewFields();

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        harness.Recorder.RecordSignal(job.Id, ProviderLoadSignalKind.Overloaded, start);
        Assert.True(coordinator.ShouldPauseNewChunks);

        var engineTask = harness.Engine.RunAsync(job, fields, CancellationToken.None);

        await Task.Delay(150);
        Assert.False(firstChunkInvoked.Task.IsCompleted, "First chunk should not start while cooldown active.");

        fakeTime.Advance(TimeSpan.FromSeconds(31));

        await firstChunkInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await secondChunkInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondChunkCanProceed.SetResult(true);

        var outcome = await engineTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(outcome.Success);
        Assert.Equal(1, job.ProviderCooldownCount);
        Assert.Equal(1, job.ProviderOverloadEvents);
        Assert.Equal(1, job.Provider529Count);

        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public void ProviderMetrics_AreIsolatedBetweenJobs()
    {
        var recorder = new ProviderLoadEventRecorder();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        recorder.RecordSignal(jobA, ProviderLoadSignalKind.Overloaded, now);
        recorder.RecordSignal(jobA, ProviderLoadSignalKind.Overloaded, now.AddSeconds(1));
        recorder.RecordSignal(jobA, ProviderLoadSignalKind.Overloaded, now.AddSeconds(2));

        var snapshotA = recorder.GetSnapshot(jobA);
        Assert.Equal(3, snapshotA.Provider529Count);
        Assert.Equal(3, snapshotA.ProviderOverloadEvents);
        Assert.Equal(0, snapshotA.Provider429Count);
        Assert.Equal(0, snapshotA.ProviderRateLimitEvents);

        var snapshotB = recorder.GetSnapshot(jobB);
        Assert.Equal(0, snapshotB.Provider529Count);
        Assert.Equal(0, snapshotB.ProviderOverloadEvents);
        Assert.Equal(0, snapshotB.Provider429Count);
        Assert.Equal(0, snapshotB.ProviderRateLimitEvents);
        Assert.Equal(0, snapshotB.Provider5xxCount);
        Assert.Equal(0, snapshotB.ProviderCooldownCount);
        Assert.Null(snapshotB.LastOverloadAtUtc);
    }

    [Fact]
    public void ProviderMetrics_ResetClearsOnlyTargetJob()
    {
        var recorder = new ProviderLoadEventRecorder();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        recorder.RecordSignal(jobA, ProviderLoadSignalKind.Overloaded, now);
        recorder.RecordSignal(jobB, ProviderLoadSignalKind.RateLimit, now);

        recorder.Reset(jobA);

        var snapshotA = recorder.GetSnapshot(jobA);
        Assert.Equal(0, snapshotA.Provider529Count);
        Assert.Null(snapshotA.LastOverloadAtUtc);

        var snapshotB = recorder.GetSnapshot(jobB);
        Assert.Equal(1, snapshotB.Provider429Count);
        Assert.Equal(1, snapshotB.ProviderRateLimitEvents);
    }

    [Fact]
    public async Task ProviderCooldown_RemainsGlobalAcrossJobs()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_global_cooldown_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var inputDir = Path.Combine(root, "input");
        var jobsDir = Path.Combine(root, "jobs");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(jobsDir);

        var input = Path.Combine(inputDir, "global.pdf");
        CreatePdf(input, 30);

        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);
        var recorder = new ProviderLoadEventRecorder();

        var innerA = new FakeSinglePdfTranslationEngine();
        var innerB = new FakeSinglePdfTranslationEngine();

        var harnessA = BuildHarness(root, jobsDir, innerA, coordinator, fakeTime, recorder);
        var harnessB = BuildHarness(root, jobsDir, innerB, coordinator, fakeTime, recorder);

        var jobA = harnessA.NewJob("a.pdf", input);
        var jobB = harnessB.NewJob("b.pdf", input);
        var fieldsA = harnessA.NewFields();
        var fieldsB = harnessB.NewFields();

        coordinator.Report(ProviderLoadSignalKind.Overloaded, start);
        recorder.RecordSignal(jobA.Id, ProviderLoadSignalKind.Overloaded, start);
        Assert.True(coordinator.ShouldPauseNewChunks);

        var taskB = harnessB.Engine.RunAsync(jobB, fieldsB, CancellationToken.None);
        await Task.Delay(150);

        Assert.Equal(0, jobB.CompletedChunks);
        Assert.True(coordinator.ShouldPauseNewChunks);

        fakeTime.Advance(TimeSpan.FromSeconds(31));

        var outcomeA = await harnessA.Engine.RunAsync(jobA, fieldsA, CancellationToken.None);
        var outcomeB = await taskB.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(outcomeA.Success);
        Assert.True(outcomeB.Success);

        Assert.Equal(1, jobA.Provider529Count);
        Assert.Equal(0, jobB.Provider529Count);

        var snapshotB = recorder.GetSnapshot(jobB.Id);
        Assert.Equal(0, snapshotB.Provider529Count);

        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public async Task ProviderRateLimit_PausesNewChunkStarts()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_rate_limit_pause_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var inputDir = Path.Combine(root, "input");
        var jobsDir = Path.Combine(root, "jobs");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(jobsDir);

        var input = Path.Combine(inputDir, "ratepause.pdf");
        CreatePdf(input, 30);

        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);
        var recorder = new ProviderLoadEventRecorder();

        var inner = new FakeSinglePdfTranslationEngine();
        var firstChunkInvoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChunkInvoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChunkCanProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        inner.AsyncResolver = async (job, fields, ct) =>
        {
            var chunk = ParseChunkIndex(fields.InputPath!);
            if (chunk == 1)
            {
                firstChunkInvoked.TrySetResult(true);
            }
            else if (chunk == 2)
            {
                secondChunkInvoked.TrySetResult(true);
                await secondChunkCanProceed.Task.WaitAsync(ct);
            }
            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            WriteFakePdf(outputPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true, ErrorDetail: null, MonoOutputPath: outputPath,
                PagesCompletedObserved: null, LastObservedPhaseProgress: null,
                OutputSizeBytes: 1, PeakWorkingSetMb: null, CpuTimeMs: null, ExitCode: 0);
        };

        var harness = BuildHarness(root, jobsDir, inner, coordinator, fakeTime, recorder);
        var job = harness.NewJob("ratepause.pdf", input);
        var fields = harness.NewFields();

        coordinator.Report(ProviderLoadSignalKind.RateLimit, start);
        harness.Recorder.RecordSignal(job.Id, ProviderLoadSignalKind.RateLimit, start);
        Assert.True(coordinator.ShouldPauseNewChunks);

        var engineTask = harness.Engine.RunAsync(job, fields, CancellationToken.None);

        await Task.Delay(150);
        Assert.False(firstChunkInvoked.Task.IsCompleted, "First chunk should not start while cooldown active.");

        fakeTime.Advance(TimeSpan.FromSeconds(31));

        await firstChunkInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await secondChunkInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondChunkCanProceed.SetResult(true);

        var outcome = await engineTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(outcome.Success);
        Assert.Equal(1, job.ProviderCooldownCount);
        Assert.Equal(1, job.Provider429Count);
        Assert.Equal(1, job.ProviderRateLimitEvents);

        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public async Task ParallelRateLimit_DoesNotCancelActiveChunks()
    {
        await ParallelProviderSignal_PreservesActiveChunks(
            kind: ProviderLoadSignalKind.RateLimit);
    }

    [Fact]
    public async Task ParallelOverload_DoesNotCancelActiveChunks()
    {
        await ParallelProviderSignal_PreservesActiveChunks(
            kind: ProviderLoadSignalKind.Overloaded);
    }

    private async Task ParallelProviderSignal_PreservesActiveChunks(
        ProviderLoadSignalKind kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_parallel_signal_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var inputDir = Path.Combine(root, "input");
        var jobsDir = Path.Combine(root, "jobs");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(jobsDir);

        var input = Path.Combine(inputDir, "parallel.pdf");
        CreatePdf(input, 30);

        var fakeTime = new FakeTimeProvider();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fakeTime.SetUtcNow(start);
        var coordinator = new ProviderLoadCoordinator(fakeTime);
        var recorder = new ProviderLoadEventRecorder();

        var startedCount = 0;
        var peakStarted = 0;
        var startedLock = new object();
        var firstSignalEmitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allCanProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var anyEmittedSignal = false;
        var emitLock = new object();

        var inner = new FakeSinglePdfTranslationEngine();
        inner.AsyncResolver = async (job, fields, ct) =>
        {
            int idx;
            bool shouldEmit;
            lock (startedLock)
            {
                startedCount++;
                if (startedCount > peakStarted) peakStarted = startedCount;
            }
            idx = ParseChunkIndex(fields.InputPath!);

            lock (emitLock)
            {
                shouldEmit = !anyEmittedSignal;
                if (shouldEmit)
                {
                    anyEmittedSignal = true;
                }
            }

            if (shouldEmit)
            {
                coordinator.Report(kind, fakeTime.GetUtcNow().UtcDateTime);
                recorder.RecordSignal(job.Id, kind, fakeTime.GetUtcNow().UtcDateTime);
                firstSignalEmitted.TrySetResult(true);
            }

            await allCanProceed.Task.WaitAsync(ct);

            lock (startedLock)
            {
                startedCount--;
            }

            var outputDir = fields.OutputDirectory!;
            Directory.CreateDirectory(outputDir);
            var outputPath = Path.Combine(outputDir, "output.pdf");
            WriteFakePdf(outputPath, 10);
            return new SinglePdfTranslationOutcome(
                Success: true, ErrorDetail: null, MonoOutputPath: outputPath,
                PagesCompletedObserved: null, LastObservedPhaseProgress: null,
                OutputSizeBytes: 1, PeakWorkingSetMb: null, CpuTimeMs: null, ExitCode: 0);
        };

        var promptFile = Path.Combine(root, "prompt-parallel.txt");
        File.WriteAllText(promptFile, "stub prompt");
        var options = new PdfTranslationOptions
        {
            PromptPath = promptFile,
            MaxConcurrentPdf2ZhProcesses = 2,
            Chunking = new ChunkingOptions
            {
                Enabled = true,
                ChunkSizePages = 10,
                MaxConcurrentChunks = 2,
                MaxChunkAttempts = 1,
                RetryBaseDelaySeconds = 0
            }
        };
        var preservation = new TechnicalContentPreservationOptions();
        var jobs = new FakeJobStore(jobsDir);
        var chunks = new InMemoryTranslationChunkStore(
            id => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var governor = new TranslationResourceGovernor(2);
        var hostEnvironment = new StubHost(root);
        var jobsGuard = new JobsPathGuard(jobsDir);

        var engine = new ChunkedPdfTranslationEngine(
            inner,
            chunks,
            jobs,
            new FakePdfPageExtractor(),
            new FakePdfMerger(),
            governor,
            new ImmediateChunkRetryDelay(),
            Options.Create(options),
            Options.Create(new MiniMaxOptions()),
            Options.Create(preservation),
            new PromptPathResolver(),
            new PromptComposer(),
            new FakeSensitiveValueProvider("test-key-not-real"),
            jobsGuard,
            hostEnvironment,
            NullLogger<ChunkedPdfTranslationEngine>.Instance,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance),
            null,
            coordinator,
            fakeTime,
            recorder,
            null);

        var job = new JobRecord
        {
            Id = Guid.NewGuid(),
            OriginalFileName = "parallel.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Pages = null,
            InputFilePath = input,
            Status = JobStatus.Processing,
            StartedAt = DateTime.UtcNow
        };
        jobs.Jobs[job.Id] = job;
        var fields = new TranslationRequestFields
        {
            SourceLanguage = "en",
            TargetLanguage = "es",
            Pages = null,
            Threads = 1,
            Service = "openailiked",
            PromptPath = "prompt-parallel.txt",
            Preservation = new TechnicalContentPreservationOptions(),
            SkipSubsetFonts = false
        };

        var task = engine.RunAsync(job, fields, CancellationToken.None);

        await firstSignalEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(200);

        Assert.True(coordinator.ShouldPauseNewChunks, "Cooldown should be active after signal emission.");
        Assert.True(peakStarted <= 2, $"Peak concurrent chunks must be <= 2, got {peakStarted}.");
        Assert.Equal(2, peakStarted);

        allCanProceed.SetResult(true);

        var outcome = await task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(outcome.Success);
        Assert.Equal(3, job.CompletedChunks);

        Assert.True(job.MaxObservedConcurrentChunks <= 2, $"MaxObservedConcurrentChunks={job.MaxObservedConcurrentChunks}");
        Assert.True(job.MaxObservedPdf2ZhProcesses <= 2, $"MaxObservedPdf2ZhProcesses={job.MaxObservedPdf2ZhProcesses}");

        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static int ParseChunkIndex(string inputPath)
    {
        var dirName = Path.GetFileName(Path.GetDirectoryName(inputPath)!);
        return int.Parse(dirName.Replace("chunk-", ""));
    }

    private static void CreatePdf(string path, int pages)
    {
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }

    private static void WriteFakePdf(string path, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var doc = new PdfSharp.Pdf.PdfDocument();
        for (var i = 0; i < Math.Max(1, pages); i++)
        {
            doc.AddPage();
        }
        doc.Save(path);
    }

    private sealed class LoadHarness
    {
        public LoadHarness(ChunkedPdfTranslationEngine engine, FakeJobStore jobs, ITranslationChunkStore chunkStore, ProviderLoadEventRecorder recorder)
        {
            Engine = engine;
            Jobs = jobs;
            ChunkStore = chunkStore;
            Recorder = recorder;
        }

        public ChunkedPdfTranslationEngine Engine { get; }
        public FakeJobStore Jobs { get; }
        public ITranslationChunkStore ChunkStore { get; }
        public ProviderLoadEventRecorder Recorder { get; }

        public JobRecord NewJob(string fileName, string inputPath)
        {
            var job = new JobRecord
            {
                Id = Guid.NewGuid(),
                OriginalFileName = fileName,
                SourceLanguage = "en",
                TargetLanguage = "es",
                Pages = null,
                InputFilePath = inputPath,
                Status = JobStatus.Processing,
                StartedAt = DateTime.UtcNow
            };
            Jobs.Jobs[job.Id] = job;
            return job;
        }

        public TranslationRequestFields NewFields()
        {
            return new TranslationRequestFields
            {
                SourceLanguage = "en",
                TargetLanguage = "es",
                Pages = null,
                Threads = 1,
                Service = "openailiked",
                PromptPath = "prompt-stub.txt",
                Preservation = new TechnicalContentPreservationOptions(),
                SkipSubsetFonts = false
            };
        }
    }

    private static LoadHarness BuildHarness(
        string root,
        string jobsDir,
        FakeSinglePdfTranslationEngine inner,
        IProviderLoadCoordinator coordinator,
        TimeProvider timeProvider,
        ProviderLoadEventRecorder? recorder = null)
    {
        var recorderInstance = recorder ?? new ProviderLoadEventRecorder();
        var promptFile = Path.Combine(root, "prompt-stub.txt");
        File.WriteAllText(promptFile, "stub prompt for tests");
        var options = new PdfTranslationOptions
        {
            PromptPath = promptFile,
            Chunking = new ChunkingOptions
            {
                Enabled = true,
                ChunkSizePages = 10,
                MaxConcurrentChunks = 1,
                MaxChunkAttempts = 1,
                RetryBaseDelaySeconds = 0
            }
        };
        var preservation = new TechnicalContentPreservationOptions();
        var jobs = new FakeJobStore(jobsDir);
        var chunks = new InMemoryTranslationChunkStore(
            id => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks"),
            (id, idx) => Path.Combine(jobsDir, id.ToString("N"), "work", "chunks", $"chunk-{idx:D4}"));
        var governor = new TranslationResourceGovernor(1);
        var retryDelay = new ImmediateChunkRetryDelay();
        var hostEnvironment = new StubHost(root);
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var promptResolver = new PromptPathResolver();
        var promptComposer = new PromptComposer();
        var jobsGuard = new JobsPathGuard(jobsDir);

        var chunked = new ChunkedPdfTranslationEngine(
            inner,
            chunks,
            jobs,
            new FakePdfPageExtractor(),
            new FakePdfMerger(),
            governor,
            retryDelay,
            Options.Create(options),
            Options.Create(new MiniMaxOptions()),
            Options.Create(preservation),
            promptResolver,
            promptComposer,
            secrets,
            jobsGuard,
            hostEnvironment,
            NullLogger<ChunkedPdfTranslationEngine>.Instance,
            new ChunkWorkerPool(NullLogger<ChunkWorkerPool>.Instance),
            null,
            coordinator,
            timeProvider,
            recorderInstance,
            null);

        return new LoadHarness(chunked, jobs, chunks, recorderInstance);
    }

    private sealed class StubHost : IHostEnvironment
    {
        public StubHost(string root)
        {
            ContentRootPath = root;
        }
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider
        {
            get => new NullFileProvider();
            set { }
        }
    }
}
