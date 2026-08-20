using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Api.Workers;

public sealed class TranslationBackgroundService : BackgroundService
{
    private readonly ITranslationQueue _queue;
    private readonly IJobStore _jobStore;
    private readonly ITranslationChunkStore _chunkStore;
    private readonly IPdfTranslationEngine _engine;
    private readonly ISensitiveValueProvider _secrets;
    private readonly ILogger<TranslationBackgroundService> _logger;
    private readonly PdfTranslationOptions _options;
    private readonly TechnicalContentPreservationOptions _preservation;

    public TranslationBackgroundService(
        ITranslationQueue queue,
        IJobStore jobStore,
        ITranslationChunkStore chunkStore,
        IPdfTranslationEngine engine,
        ISensitiveValueProvider secrets,
        IOptions<PdfTranslationOptions> options,
        IOptions<TechnicalContentPreservationOptions> preservation,
        ILogger<TranslationBackgroundService> logger)
    {
        _queue = queue;
        _jobStore = jobStore;
        _chunkStore = chunkStore;
        _engine = engine;
        _secrets = secrets;
        _logger = logger;
        _options = options.Value;
        _preservation = preservation.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("TranslationBackgroundService started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            Guid jobId;
            try
            {
                jobId = await _queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await ProcessAsync(jobId, stoppingToken);
        }

        _logger.LogInformation("TranslationBackgroundService stopped.");
    }

    public Task ProcessJobAsync(Guid jobId, CancellationToken cancellationToken)
        => ProcessAsync(jobId, cancellationToken);

    private async Task ProcessAsync(Guid jobId, CancellationToken stoppingToken)
    {
        var sw = Stopwatch.StartNew();
        var job = await _jobStore.GetAsync(jobId, CancellationToken.None);
        if (job is null)
        {
            _logger.LogWarning("[Job {JobId}] JobDequeued. Status=Missing", jobId);
            return;
        }

        _logger.LogInformation(
            "[Job {JobId}] JobDequeued. File={File} Pages={Pages} Languages={Src}->{Dst}",
            jobId,
            job.OriginalFileName,
            job.Pages ?? "<all>",
            job.SourceLanguage,
            job.TargetLanguage);

        job.Status = JobStatus.Processing;
        job.StartedAt = DateTime.UtcNow;
        await _jobStore.SaveAsync(job, CancellationToken.None);
        _logger.LogInformation(
            "[Job {JobId}] TranslationStarted. File={File} Pages={Pages} Languages={Src}->{Dst}",
            jobId,
            job.OriginalFileName,
            job.Pages ?? "<all>",
            job.SourceLanguage,
            job.TargetLanguage);

        var fields = new TranslationRequestFields
        {
            SourceLanguage = job.SourceLanguage,
            TargetLanguage = job.TargetLanguage,
            Pages = job.Pages,
            Threads = _options.Threads,
            Service = _options.TranslationService,
            PromptPath = _options.PromptPath,
            Preservation = _preservation
        };

        TranslationOutcome outcome;
        try
        {
            outcome = await _engine.RunAsync(job, fields, stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Job {JobId}] TranslationEngineThrew. Elapsed={Elapsed}",
                jobId, ElapsedFormat.Format(sw.Elapsed));
            outcome = new TranslationOutcome(false, $"Translation engine failed: {ex.Message}", null);
        }

        SyncAggregates(job);

        if (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "[Job {JobId}] CancellationRequested. Elapsed={Elapsed}",
                jobId, ElapsedFormat.Format(sw.Elapsed));
            job.Status = JobStatus.Cancelled;
            job.Error = "Cancellation requested.";
            job.CompletedAt = DateTime.UtcNow;
            await _jobStore.SaveAsync(job, CancellationToken.None);
            _logger.LogInformation(
                "[Job {JobId}] TranslationCancelled. ChunksCompleted={Completed} Failed={Failed} Cancelled={Cancelled} Elapsed={Elapsed}",
                jobId, job.CompletedChunks, job.FailedChunks, job.CancelledChunks,
                ElapsedFormat.Format(sw.Elapsed));
            return;
        }

        if (!outcome.Success)
        {
            job.Status = JobStatus.Failed;
            job.Error = await EnrichErrorWithChunkContextAsync(job, outcome.ErrorDetail, CancellationToken.None);
            job.CompletedAt = DateTime.UtcNow;
            await _jobStore.SaveAsync(job, CancellationToken.None);
            _logger.LogWarning(
                "[Job {JobId}] TranslationFailed. ChunksCompleted={Completed} Failed={Failed} Cancelled={Cancelled} Elapsed={Elapsed} Error={Error}",
                jobId, job.CompletedChunks, job.FailedChunks, job.CancelledChunks,
                ElapsedFormat.Format(sw.Elapsed), job.Error);
            return;
        }

        try
        {
            var outputDir = _jobStore.GetJobDirectory(job.Id);
            var targetName = BuildOutputFileName(job);
            var targetPath = Path.Combine(outputDir, targetName);

            var sourcePath = !string.IsNullOrWhiteSpace(job.OutputFilePath) && File.Exists(job.OutputFilePath)
                ? job.OutputFilePath
                : outcome.MonoOutputPath;

            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                throw new InvalidOperationException("Engine reported success but no mono output path.");
            }

            if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourcePath, targetPath, overwrite: true);
            }

            job.OutputFileName = targetName;
            job.OutputFilePath = targetPath;
            job.Status = JobStatus.Completed;
            job.CompletedAt = DateTime.UtcNow;
            await _jobStore.SaveAsync(job, CancellationToken.None);

            if (!string.IsNullOrWhiteSpace(outcome.MonoOutputPath))
            {
                TryDeleteDualArtifacts(Path.GetDirectoryName(outcome.MonoOutputPath));
            }

            _logger.LogInformation(
                "[Job {JobId}] OutputRenamed. From={From} To={To}",
                jobId, Path.GetFileName(sourcePath), targetName);
            _logger.LogInformation(
                "[Job {JobId}] TranslationCompleted. Output={Output} Elapsed={Elapsed}",
                jobId, targetName, ElapsedFormat.Format(sw.Elapsed));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Job {JobId}] PostProcessingFailed. Elapsed={Elapsed}",
                jobId, ElapsedFormat.Format(sw.Elapsed));
            job.Status = JobStatus.Failed;
            job.Error = "Engine succeeded but post-processing failed: " + ex.Message;
            job.CompletedAt = DateTime.UtcNow;
            await _jobStore.SaveAsync(job, CancellationToken.None);
        }
    }

    private void SyncAggregates(JobRecord job)
    {
        try
        {
            _engine.RecomputeAggregates(job);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Job {JobId}] RecomputeAggregatesFailed", job.Id);
        }
    }

    private async Task<string> EnrichErrorWithChunkContextAsync(JobRecord job, string? engineError, CancellationToken cancellationToken)
    {
        var baseError = string.IsNullOrWhiteSpace(engineError)
            ? "Translation failed without detail."
            : engineError;

        try
        {
            var chunks = await _chunkStore.ListAsync(job.Id, cancellationToken);
            var failed = chunks.Where(c => c.Status == TranslationChunkStatus.Failed).ToList();
            if (failed.Count == 0)
            {
                return baseError;
            }

            var sb = new StringBuilder();
            sb.Append(baseError);
            sb.Append(" | Chunk failure summary: ");
            for (var i = 0; i < failed.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append("; ");
                }
                var c = failed[i];
                var total = job.TotalChunks ?? chunks.Count;
                var reason = string.IsNullOrWhiteSpace(c.LastError) ? "<no reason>" : c.LastError;
                sb.Append("Chunk ").Append(c.ChunkIndex).Append('/').Append(total)
                    .Append(" original pages ").Append(c.OriginalStartPage).Append('-').Append(c.OriginalEndPage)
                    .Append(" reason=").Append(reason);
            }
            return sb.ToString();
        }
        catch
        {
            return baseError;
        }
    }

    private static string BuildOutputFileName(JobRecord job)
    {
        var originalNoExt = Path.GetFileNameWithoutExtension(job.OriginalFileName);
        if (string.IsNullOrWhiteSpace(originalNoExt))
        {
            originalNoExt = "document";
        }

        originalNoExt = originalNoExt.TrimEnd('.', ' ');
        return $"{originalNoExt}.{job.TargetLanguage}.pdf";
    }

    private static void TryDeleteDualArtifacts(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var dual in Directory.EnumerateFiles(directory, "*-dual.pdf", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(dual);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}