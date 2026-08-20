using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Performance;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;
using PDFTraductor.Api.Services.Preflight;
using PDFTraductor.Api.Services.Progress;

namespace PDFTraductor.Api.Services.Chunking;

public sealed class ChunkedPdfTranslationEngine : IPdfTranslationEngine
{
    private readonly ISinglePdfTranslationEngine _innerEngine;
    private readonly ITranslationChunkStore _chunkStore;
    private readonly IJobStore _jobStore;
    private readonly IPdfPageExtractor _extractor;
    private readonly IPdfMerger _merger;
    private readonly ITranslationResourceGovernor _resourceGovernor;
    private readonly IChunkRetryDelay _retryDelay;
    private readonly PdfTranslationOptions _pdfOptions;
    private readonly MiniMaxOptions _miniMaxOptions;
    private readonly TechnicalContentPreservationOptions _preservation;
    private readonly IPromptPathResolver _promptPathResolver;
    private readonly IPromptComposer _promptComposer;
    private readonly ISensitiveValueProvider _secrets;
    private readonly IJobsPathGuard _jobsGuard;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ILogger<ChunkedPdfTranslationEngine> _logger;
    private readonly IProviderLoadCoordinator _loadCoordinator;
    private readonly IProviderLoadEventRecorder _loadEventRecorder;
    private readonly TimeProvider _timeProvider;
    private readonly IChunkWorkerPool _chunkWorkerPool;
    private readonly IAssemblySegmentPlanner _assemblySegmentPlanner;
    private readonly IPdfPreflightValidator? _preflight;

    public ChunkedPdfTranslationEngine(
        ISinglePdfTranslationEngine innerEngine,
        ITranslationChunkStore chunkStore,
        IJobStore jobStore,
        IPdfPageExtractor extractor,
        IPdfMerger merger,
        ITranslationResourceGovernor resourceGovernor,
        IChunkRetryDelay retryDelay,
        IOptions<PdfTranslationOptions> pdfOptions,
        IOptions<MiniMaxOptions> miniMaxOptions,
        IOptions<TechnicalContentPreservationOptions> preservation,
        IPromptPathResolver promptPathResolver,
        IPromptComposer promptComposer,
        ISensitiveValueProvider secrets,
        IJobsPathGuard jobsGuard,
        IHostEnvironment hostEnvironment,
        ILogger<ChunkedPdfTranslationEngine> logger,
        IChunkWorkerPool chunkWorkerPool,
        IAssemblySegmentPlanner? assemblySegmentPlanner = null,
        IProviderLoadCoordinator? loadCoordinator = null,
        TimeProvider? timeProvider = null,
        IProviderLoadEventRecorder? loadEventRecorder = null,
        IPdfPreflightValidator? preflight = null)
    {
        _innerEngine = innerEngine;
        _chunkStore = chunkStore;
        _jobStore = jobStore;
        _extractor = extractor;
        _merger = merger;
        _resourceGovernor = resourceGovernor;
        _retryDelay = retryDelay;
        _pdfOptions = pdfOptions.Value;
        _miniMaxOptions = miniMaxOptions.Value;
        _preservation = preservation.Value;
        _promptPathResolver = promptPathResolver;
        _promptComposer = promptComposer;
        _secrets = secrets;
        _jobsGuard = jobsGuard;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
        _chunkWorkerPool = chunkWorkerPool ?? throw new ArgumentNullException(nameof(chunkWorkerPool));
        _assemblySegmentPlanner = assemblySegmentPlanner ?? new AssemblySegmentPlanner();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loadCoordinator = loadCoordinator ?? new ProviderLoadCoordinator(_timeProvider);
        _loadEventRecorder = loadEventRecorder ?? new ProviderLoadEventRecorder();
        _preflight = preflight;
    }

    public void RecomputeAggregates(JobRecord job)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }
        RecomputeAggregatesFromStore(job);
    }

    internal static JobAggregateMetrics CreateJobAggregateMetrics(JobRecord job)
    {
        return new JobAggregateMetrics(job.MaxObservedConcurrentChunks, job.MaxObservedPdf2ZhProcesses);
    }

    public async Task<TranslationOutcome> RunAsync(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {
        if (job is null)
        {
            throw new ArgumentNullException(nameof(job));
        }
        if (fields is null)
        {
            throw new ArgumentNullException(nameof(fields));
        }

        try
        {
            _pdfOptions.Chunking.Validate();
        }
        catch (InvalidOperationException ex)
        {
            return new TranslationOutcome(false, ex.Message, null);
        }

        try
        {
            return await RunAsyncCore(job, fields, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadEventRecorder.Reset(job.Id);
        }
    }

    private async Task<TranslationOutcome> RunAsyncCore(JobRecord job, TranslationRequestFields fields, CancellationToken cancellationToken)
    {

        var composition = await TryComposePromptAsync(job, cancellationToken).ConfigureAwait(false);

        var snapshot = BuildConfigSnapshot(composition);
        var existing = await SafeLoadJobAsync(job.Id, cancellationToken);
        if (existing is not null && existing.ConfigSnapshot is not null)
        {
            if (!IsCompatible(existing.ConfigSnapshot, snapshot))
            {
                var msg = "Resume aborted: current configuration is incompatible with the snapshot persisted in job.json.";
                _logger.LogError("[Job {JobId}] {Message} Existing={Existing}; Current={Current}", job.Id, msg, Format(existing.ConfigSnapshot), Format(snapshot));
                return new TranslationOutcome(false, msg, null);
            }
        }

        var normalizedPages = NormalizeRequestedPages(job, fields);
        var documentPageCount = ResolveDocumentPageCount(job);
        var requestedPages = normalizedPages.SortedPages.Length;
        var effectivePageCount = requestedPages > 0 ? requestedPages : documentPageCount;

        var chunkingOptions = _pdfOptions.Chunking;
        var fastPath = !chunkingOptions.Enabled || effectivePageCount <= chunkingOptions.ChunkSizePages;

        if (fastPath)
        {
            _logger.LogInformation(
                "[Job {JobId}] ChunkedEngine.FastPath. ChunkingEnabled={Enabled} Requested={Requested} ChunkSize={ChunkSize}",
                job.Id, chunkingOptions.Enabled, requestedPages, chunkingOptions.ChunkSizePages);

            job.ConfigSnapshot = snapshot;
            job.ChunkingApplied = false;
            job.RequestedPages = requestedPages;
            job.TotalChunks = null;
            await _jobStore.SaveAsync(job, cancellationToken);

            var preparedFields = new TranslationRequestFields
            {
                InputPath = fields.InputPath,
                OutputDirectory = fields.OutputDirectory,
                SourceLanguage = fields.SourceLanguage,
                TargetLanguage = fields.TargetLanguage,
                Pages = normalizedPages.CompactPages,
                Threads = fields.Threads,
                Service = fields.Service,
                PromptPath = fields.PromptPath,
                Preservation = fields.Preservation,
                SkipSubsetFonts = fields.SkipSubsetFonts,
                IgnoreTranslationCache = fields.IgnoreTranslationCache,
                PreparedInput = false
            };
            fields.Pages = normalizedPages.CompactPages;

            var innerOutcome = await _innerEngine.RunAsync(job, preparedFields, cancellationToken);
            return new TranslationOutcome(innerOutcome.Success, innerOutcome.ErrorDetail, innerOutcome.MonoOutputPath);
        }

        var preservedRanges = new PreservedPageRangePlanner().ParseAndNormalize(
            chunkingOptions.PreserveOriginalPageRanges,
            requestedPages > 0 ? normalizedPages.SortedPages : null,
            documentPageCount);

        var segments = _assemblySegmentPlanner.Plan(
            preservedRanges,
            requestedPages > 0 ? normalizedPages.SortedPages : null,
            documentPageCount,
            chunkingOptions.ChunkSizePages);

        var translatedSegments = segments.OfType<TranslatedSegment>().ToList();
        var passthroughSegments = segments.OfType<OriginalPassthroughSegment>().ToList();

        var chunkPlan = translatedSegments
            .Select(s => s.Range)
            .ToList();

        if (chunkPlan.Count == 0 && passthroughSegments.Count == 0)
        {
            var msg = "Chunk planner produced an empty plan for a non-fast-path request.";
            _logger.LogError("[Job {JobId}] {Message}", job.Id, msg);
            return new TranslationOutcome(false, msg, null);
        }

        _logger.LogInformation(
            "[Job {JobId}] ChunkedEngine.Plan DocumentPages={DocPages} Requested={Requested} ChunkSize={ChunkSize} TranslatedChunks={Translated} PassthroughChunks={Passthrough}",
            job.Id, documentPageCount, requestedPages, chunkingOptions.ChunkSizePages, chunkPlan.Count, passthroughSegments.Count);

        var existingChunks = await _chunkStore.ListAsync(job.Id, cancellationToken);
        var byIndex = existingChunks.ToDictionary(c => c.ChunkIndex, c => c);

        for (var i = 0; i < chunkPlan.Count; i++)
        {
            var plan = chunkPlan[i];
            var index = i + 1;
            if (!byIndex.TryGetValue(index, out var existingChunk))
            {
                var chunk = new TranslationChunk
                {
                    Id = $"chunk-{index:D4}",
                    ChunkIndex = index,
                    OriginalStartPage = plan.Start,
                    OriginalEndPage = plan.End,
                    Status = TranslationChunkStatus.Pending,
                    InputPath = null,
                    CreatedAt = DateTime.UtcNow
                };
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                _logger.LogInformation(
                    "[Job {JobId}] ChunkPlanned Chunk={Chunk} Pages={Start}-{End}",
                    job.Id, chunk.Id, plan.Start, plan.End);
            }
            else
            {
                _logger.LogInformation(
                    "[Job {JobId}] ChunkReused Chunk={Chunk} Status={Status}",
                    job.Id, existingChunk.Id, existingChunk.Status);
            }
        }

        var passthroughChunkInfo = new List<(int SegmentIndex, int OriginalStart, int OriginalEnd, string OutputPath)>();
        for (var i = 0; i < passthroughSegments.Count; i++)
        {
            var segment = passthroughSegments[i];
            var index = chunkPlan.Count + i + 1;
            var chunkDir = _jobsGuard.Combine(
                job.Id.ToString("N"),
                "work",
                "chunks",
                $"chunk-{index:D4}");
            Directory.CreateDirectory(chunkDir);
            var outputPath = Path.Combine(chunkDir, "passthrough.pdf");
            var pages = Enumerable.Range(segment.Range.Start, segment.Range.Count).ToArray();
            int written;
            try
            {
                written = _extractor.Extract(job.InputFilePath, pages, outputPath);
            }
            catch (Exception ex)
            {
                var msg = $"Preserved-page extraction failed for pages {segment.Range}: {ex.Message}";
                _logger.LogError(ex, "[Job {JobId}] {Message}", job.Id, msg);
                return new TranslationOutcome(false, msg, null);
            }
            if (written != segment.Range.Count)
            {
                var msg = $"Preserved-page extraction produced {written} pages; expected {segment.Range.Count}.";
                _logger.LogError("[Job {JobId}] {Message}", job.Id, msg);
                return new TranslationOutcome(false, msg, null);
            }
            if (!byIndex.TryGetValue(index, out var existingPassthrough))
            {
                var passthroughChunk = new TranslationChunk
                {
                    Id = $"chunk-{index:D4}",
                    ChunkIndex = index,
                    OriginalStartPage = segment.Range.Start,
                    OriginalEndPage = segment.Range.End,
                    Status = TranslationChunkStatus.OriginalPassthrough,
                    InputPath = null,
                    OutputPath = outputPath,
                    CreatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow
                };
                await _chunkStore.SaveAsync(job.Id, passthroughChunk, cancellationToken);
                _logger.LogInformation(
                    "[Job {JobId}] ChunkPassthroughPlanned Chunk={Chunk} Pages={Start}-{End} Path={Path}",
                    job.Id, passthroughChunk.Id, segment.Range.Start, segment.Range.End, outputPath);
            }
            else
            {
                existingPassthrough.Status = TranslationChunkStatus.OriginalPassthrough;
                existingPassthrough.OriginalStartPage = segment.Range.Start;
                existingPassthrough.OriginalEndPage = segment.Range.End;
                existingPassthrough.OutputPath = outputPath;
                existingPassthrough.CompletedAt = existingPassthrough.CompletedAt ?? DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, existingPassthrough, cancellationToken);
                _logger.LogInformation(
                    "[Job {JobId}] ChunkPassthroughReused Chunk={Chunk} Status={Status}",
                    job.Id, existingPassthrough.Id, existingPassthrough.Status);
            }
            passthroughChunkInfo.Add((index, segment.Range.Start, segment.Range.End, outputPath));
        }

        job.ConfigSnapshot = snapshot;
        job.ChunkingApplied = true;
        job.ChunkPlan = chunkPlan.ToList();
        job.TotalChunks = chunkPlan.Count;
        job.RequestedPages = effectivePageCount;
        job.CompletedChunks = 0;
        job.FailedChunks = 0;
        job.CancelledChunks = 0;
        job.CompletedPages = 0;
        job.Progress = new TranslationChunkProgress
        {
            Total = chunkPlan.Count,
            UpdatedAt = DateTime.UtcNow
        };
        job.ChunksUpdatedAt = DateTime.UtcNow;
        await _jobStore.SaveAsync(job, cancellationToken);

        var chunkOutputs = new List<(int Index, string Path)>(chunkPlan.Count + passthroughChunkInfo.Count);
        foreach (var passthrough in passthroughChunkInfo)
        {
            chunkOutputs.Add((passthrough.SegmentIndex, passthrough.OutputPath));
        }
        var fatalError = (string?)null;
        var activeProcessingWatch = Stopwatch.StartNew();
        var aggregateMetrics = CreateJobAggregateMetrics(job);

        var maxConcurrentChunks = chunkingOptions.MaxConcurrentChunks;
        var useParallel = maxConcurrentChunks > 1;

        if (useParallel)
        {
            if (_loadCoordinator.ShouldPauseNewChunks)
            {
                var preCooldown = _loadCoordinator.CooldownRemaining;
                _logger.LogInformation(
                    "[Job {JobId}] ProviderCooldown Pausing for {Remaining} before ParallelPool Max={Max}",
                    job.Id, preCooldown, maxConcurrentChunks);
                try
                {
                    await Task.Delay(preCooldown, _timeProvider, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("[Job {JobId}] ProviderCooldownCancelled before pool. Max={Max}", job.Id, maxConcurrentChunks);
                }
            }

            var poolChunks = new List<TranslationChunk>(chunkPlan.Count);
            for (var i = 0; i < chunkPlan.Count; i++)
            {
                var loaded = await _chunkStore.GetAsync(job.Id, i + 1, cancellationToken);
                if (loaded is not null)
                {
                    poolChunks.Add(loaded);
                }
            }
            poolChunks.Sort((a, b) => a.ChunkIndex.CompareTo(b.ChunkIndex));

            if (poolChunks.Count > 0)
            {
                var poolResults = new ConcurrentDictionary<int, ChunkExecutionResult>();
                Func<TranslationChunk, CancellationToken, Task<ChunkExecutionResult>> poolExecutor =
                    async (chunk, token) =>
                    {
                        var result = await ProcessChunkAsync(job, chunk, aggregateMetrics, token).ConfigureAwait(false);
                        poolResults[chunk.ChunkIndex] = result;
                        return result;
                    };

                var executed = await _chunkWorkerPool
                    .RunAsync(poolChunks, poolExecutor, maxConcurrentChunks, cancellationToken)
                    .ConfigureAwait(false);

                _logger.LogInformation(
                    "[Job {JobId}] ChunkedEngine.ParallelPoolDone Max={Max} Scheduled={Scheduled} Executed={Executed}",
                    job.Id, maxConcurrentChunks, poolChunks.Count, executed);

                foreach (var chunk in poolChunks)
                {
                    if (!poolResults.TryGetValue(chunk.ChunkIndex, out var outcome))
                    {
                        continue;
                    }
                    if (cancellationToken.IsCancellationRequested && outcome.Outcome == ChunkExecutionOutcome.Cancelled)
                    {
                    }
                    job.CurrentChunk = chunk.ChunkIndex;
                    switch (outcome.Outcome)
                    {
                        case ChunkExecutionOutcome.Completed:
                            chunkOutputs.Add((chunk.ChunkIndex, outcome.OutputPath!));
                            break;
                        case ChunkExecutionOutcome.Cancelled:
                            break;
                        case ChunkExecutionOutcome.Fatal:
                            fatalError = outcome.ErrorDetail;
                            break;
                        case ChunkExecutionOutcome.Exhausted:
                            break;
                        case ChunkExecutionOutcome.Skipped:
                            chunkOutputs.Add((chunk.ChunkIndex, outcome.OutputPath!));
                            break;
                    }

                    if (outcome.Outcome == ChunkExecutionOutcome.Fatal)
                    {
                        _logger.LogError(
                            "[Job {JobId}] ChunkedEngine.Fatal Chunk={Chunk} Error={Error}",
                            job.Id, chunk.Id, fatalError);
                        break;
                    }

                    SyncProviderLoadCounters(job);
                    aggregateMetrics.SyncToRecord(job);
                    RecomputeAggregatesFromStore(job);
                    await _jobStore.SaveAsync(job, cancellationToken);
                }
            }
        }
        else
        {
            for (var i = 0; i < chunkPlan.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("[Job {JobId}] ChunkedEngine.Cancelled. RemainingChunks={Remaining}", job.Id, chunkPlan.Count - i);
                    break;
                }

                if (_loadCoordinator.ShouldPauseNewChunks)
                {
                    var remaining = _loadCoordinator.CooldownRemaining;
                    _logger.LogInformation(
                        "[Job {JobId}] ProviderCooldown Pausing for {Remaining} before Chunk={Chunk}",
                        job.Id, remaining, i + 1);
                    try
                    {
                        await Task.Delay(remaining, _timeProvider, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogInformation("[Job {JobId}] ProviderCooldownCancelled. Chunk={Chunk}", job.Id, i + 1);
                        break;
                    }
                }

                var chunk = await _chunkStore.GetAsync(job.Id, i + 1, cancellationToken);
                if (chunk is null)
                {
                    continue;
                }
                job.CurrentChunk = chunk.ChunkIndex;

                var outcome = await ProcessChunkAsync(job, chunk, aggregateMetrics, cancellationToken);
                switch (outcome.Outcome)
                {
                    case ChunkExecutionOutcome.Completed:
                        chunkOutputs.Add((chunk.ChunkIndex, outcome.OutputPath!));
                        break;
                    case ChunkExecutionOutcome.Cancelled:
                        break;
                    case ChunkExecutionOutcome.Fatal:
                        fatalError = outcome.ErrorDetail;
                        break;
                    case ChunkExecutionOutcome.Exhausted:
                        break;
                    case ChunkExecutionOutcome.Skipped:
                        chunkOutputs.Add((chunk.ChunkIndex, outcome.OutputPath!));
                        break;
                }

                if (outcome.Outcome == ChunkExecutionOutcome.Fatal)
                {
                    _logger.LogError(
                        "[Job {JobId}] ChunkedEngine.Fatal Chunk={Chunk} Error={Error}",
                        job.Id, chunk.Id, fatalError);
                    break;
                }

                SyncProviderLoadCounters(job);
                aggregateMetrics.SyncToRecord(job);
                RecomputeAggregatesFromStore(job);
                await _jobStore.SaveAsync(job, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("[Job {JobId}] ChunkedEngine.CancelledAfterChunk. Chunk={Chunk}", job.Id, chunk.Id);
                    break;
                }
            }
        }

        activeProcessingWatch.Stop();
        job.ActiveProcessingElapsedMs += activeProcessingWatch.ElapsedMilliseconds;
        SyncProviderLoadCounters(job);
        aggregateMetrics.SyncToRecord(job);
        RecomputeAggregatesFromStore(job);
        await _jobStore.SaveAsync(job, cancellationToken);

        if (fatalError is not null)
        {
            return new TranslationOutcome(false, fatalError, null);
        }

        if (job.CompletedChunks != job.TotalChunks)
        {
            return new TranslationOutcome(false, "Not all chunks completed successfully.", null);
        }

        var orderedOutputs = await ResolveOrderedAssemblyOutputsAsync(job, cancellationToken);
        var mergedPath = await MergeChunksAsync(job, orderedOutputs, cancellationToken);
        if (!string.IsNullOrEmpty(mergedPath) && File.Exists(mergedPath))
        {
            job.OutputFilePath = mergedPath;
            job.OutputFileName = Path.GetFileName(mergedPath);

            if (_preflight is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var preflightReport = await _preflight
                    .ValidateAsync(job.InputFilePath, mergedPath, cancellationToken)
                    .ConfigureAwait(false);

                if (!preflightReport.Valid)
                {
                    var reason = preflightReport.FailureReason ?? "Preflight validation failed.";
                    job.Status = JobStatus.Failed;
                    job.Error = reason;
                    job.PreflightReport = null;
                    ComputeEffectivePagesPerMinute(job);
                    SyncProviderLoadCounters(job);
                    aggregateMetrics.SyncToRecord(job);
                    await _jobStore.SaveAsync(job, cancellationToken);
                    _logger.LogError(
                        "[Job {JobId}] PreflightFailed Reason={Reason}",
                        job.Id, reason);
                    return new TranslationOutcome(false, reason, null);
                }

                if (preflightReport.Valid || preflightReport.Warnings.Count > 0)
                {
                    job.PreflightReport = preflightReport;
                }

                if (preflightReport.Warnings.Count > 0)
                {
                    _logger.LogWarning(
                        "[Job {JobId}] PreflightWarnings Count={Count}",
                        job.Id, preflightReport.Warnings.Count);
                }
            }

            ComputeEffectivePagesPerMinute(job);
            SyncProviderLoadCounters(job);
            aggregateMetrics.SyncToRecord(job);
            await _jobStore.SaveAsync(job, cancellationToken);
            return new TranslationOutcome(true, null, mergedPath);
        }

        return new TranslationOutcome(false, "Merge step produced no output.", null);
    }

    private void SyncProviderLoadCounters(JobRecord job)
    {
        var snapshot = _loadEventRecorder.GetSnapshot(job.Id);
        job.Provider429Count = snapshot.Provider429Count;
        job.Provider529Count = snapshot.Provider529Count;
        job.Provider5xxCount = snapshot.Provider5xxCount;
        job.ProviderOverloadEvents = snapshot.ProviderOverloadEvents;
        job.ProviderRateLimitEvents = snapshot.ProviderRateLimitEvents;
        job.ProviderCooldownCount = snapshot.ProviderCooldownCount;
        job.LastOverloadAtUtc = snapshot.LastOverloadAtUtc;
    }

    private static void ComputeEffectivePagesPerMinute(JobRecord job)
    {
        if (job.StartedAt.HasValue)
        {
            var wallClock = DateTime.UtcNow - job.StartedAt.Value;
            var pages = job.RequestedPages ?? job.CompletedPages;
            if (pages > 0 && wallClock.TotalMinutes > 0)
            {
                job.EffectivePagesPerMinute = Math.Round(pages / wallClock.TotalMinutes, 4);
                return;
            }
        }
        var activeMinutes = job.ActiveProcessingElapsedMs / 60000.0;
        var pagesFallback = job.RequestedPages ?? job.CompletedPages;
        if (activeMinutes > 0 && pagesFallback > 0)
        {
            job.EffectivePagesPerMinute = Math.Round(pagesFallback / activeMinutes, 4);
        }
    }

    internal static void ComputeEffectivePagesPerMinuteForTesting(JobRecord job)
        => ComputeEffectivePagesPerMinute(job);

    private async Task<ChunkExecutionResult> ProcessChunkAsync(JobRecord job, TranslationChunk chunk, JobAggregateMetrics metrics, CancellationToken cancellationToken)
    {
        using (metrics.TrackChunk())
        {
            if (chunk.Status == TranslationChunkStatus.Completed)
            {
                if (IsCompletedOutputValid(chunk))
                {
                    return new ChunkExecutionResult(ChunkExecutionOutcome.Skipped, chunk.OutputPath, null);
                }
                _logger.LogWarning(
                    "[Job {JobId}] ChunkResume.InvalidCompleted Chunk={Chunk} Output={Output}",
                    job.Id, chunk.Id, chunk.OutputPath);
                chunk.Status = TranslationChunkStatus.Pending;
                chunk.LastError = "Previous output missing or invalid; re-processing.";
                chunk.OutputPath = null;
                chunk.CompletedAt = null;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
            }
            else if (chunk.Status == TranslationChunkStatus.Cancelled)
            {
                _logger.LogWarning(
                    "[Job {JobId}] ChunkResume.CancelledReset Chunk={Chunk}",
                    job.Id, chunk.Id);
                chunk.Status = TranslationChunkStatus.Pending;
                chunk.LastError = "Cancelled state reset to Pending for resume.";
                chunk.CompletedAt = null;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
            }
            else if (chunk.Status is TranslationChunkStatus.Processing or TranslationChunkStatus.Preparing)
            {
                _logger.LogWarning(
                    "[Job {JobId}] ChunkResume.StaleState Chunk={Chunk} Status={Status} Reset=Pending",
                    job.Id, chunk.Id, chunk.Status);
                chunk.Status = TranslationChunkStatus.Pending;
                chunk.LastError = "Stale Processing/Preparing state reset to Pending.";
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
            }

            return await RunChunkAttemptsAsync(job, chunk, metrics, cancellationToken);
        }
    }

    private async Task<ChunkExecutionResult> RunChunkAttemptsAsync(JobRecord job, TranslationChunk chunk, JobAggregateMetrics metrics, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(chunk.InputPath) || !File.Exists(chunk.InputPath))
        {
            try
            {
                await EnsureChunkInputAsync(job, chunk, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                chunk.Status = TranslationChunkStatus.Cancelled;
                chunk.LastError = "Cancelled during slice extraction.";
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Cancelled, null, chunk.LastError);
            }
            catch (Exception ex)
            {
                chunk.Status = TranslationChunkStatus.Failed;
                chunk.LastError = $"Slice extraction failed: {ex.Message}";
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                _logger.LogError(ex, "[Job {JobId}] ChunkSliceFatal Chunk={Chunk}", job.Id, chunk.Id);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Fatal, null, chunk.LastError);
            }
        }

        var attempt = chunk.AttemptCount;
        var maxAttempts = _pdfOptions.Chunking.MaxChunkAttempts;

        while (attempt < maxAttempts)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ChunkExecutionResult(ChunkExecutionOutcome.Cancelled, null, "Cancelled before attempt.");
            }
            attempt++;
            chunk.AttemptCount = attempt;
            chunk.Status = TranslationChunkStatus.Preparing;
            chunk.StartedAt = chunk.StartedAt ?? DateTime.UtcNow;
            await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);

            var perAttemptWatch = Stopwatch.StartNew();
            ChunkAttemptOutcome outcome;
            try
            {
                outcome = await ExecuteSingleAttemptAsync(job, chunk, metrics, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                chunk.Status = TranslationChunkStatus.Cancelled;
                chunk.LastError = "Cancelled by operator.";
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Cancelled, null, chunk.LastError);
            }
            catch (Exception ex)
            {
                outcome = ChunkAttemptOutcomeExtensions.MarkFatal("unexpected_exception", ex.Message);
            }
            perAttemptWatch.Stop();

            if (outcome.Success)
            {
                chunk.Status = TranslationChunkStatus.Completed;
                chunk.CompletedAt = DateTime.UtcNow;
                chunk.ElapsedMs += perAttemptWatch.ElapsedMilliseconds;
                chunk.LastError = null;
                chunk.PagesPerMinute = ComputePagesPerMinuteSuccess(chunk);
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                _logger.LogInformation(
                    "[Job {JobId}] ChunkCompleted Chunk={Chunk} Attempt={Attempt} ElapsedMs={Elapsed}",
                    job.Id, chunk.Id, attempt, perAttemptWatch.ElapsedMilliseconds);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Completed, chunk.OutputPath, null);
            }

            chunk.LastError = outcome.ErrorDetail;
            chunk.ExitCode = outcome.ExitCode;
            chunk.ElapsedMs += perAttemptWatch.ElapsedMilliseconds;
            chunk.PagesPerMinute = ComputePagesPerMinuteFailure(chunk, outcome);

            var classification = ChunkRetryClassifier.Classify(outcome, attempt, maxAttempts);
            if (classification.Decision == ChunkRetryDecision.FatalNoRetry)
            {
                chunk.Status = TranslationChunkStatus.Failed;
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                _logger.LogError(
                    "[Job {JobId}] ChunkFatal Chunk={Chunk} Attempt={Attempt} Reason={Reason}",
                    job.Id, chunk.Id, attempt, classification.Reason);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Fatal, null, outcome.ErrorDetail ?? classification.Reason);
            }

            if (classification.Decision == ChunkRetryDecision.ExceededAttempts)
            {
                chunk.Status = TranslationChunkStatus.Failed;
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                _logger.LogError(
                    "[Job {JobId}] ChunkAttemptsExhausted Chunk={Chunk} Attempts={Attempts} Reason={Reason}",
                    job.Id, chunk.Id, attempt, classification.Reason);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Exhausted, null, outcome.ErrorDetail ?? classification.Reason);
            }

            job.RetriedChunks++;
            RecomputeAggregatesFromStore(job);
            await _jobStore.SaveAsync(job, cancellationToken);

            _logger.LogWarning(
                "[Job {JobId}] ChunkRetryScheduled Chunk={Chunk} Attempt={Attempt} Reason={Reason}",
                job.Id, chunk.Id, attempt, classification.Reason);

            try
            {
                await _retryDelay.WaitAsync(attempt, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                chunk.Status = TranslationChunkStatus.Cancelled;
                chunk.LastError = "Cancelled during retry backoff.";
                chunk.CompletedAt = DateTime.UtcNow;
                await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
                return new ChunkExecutionResult(ChunkExecutionOutcome.Cancelled, null, chunk.LastError);
            }
        }

        chunk.Status = TranslationChunkStatus.Failed;
        chunk.CompletedAt = DateTime.UtcNow;
        await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
        return new ChunkExecutionResult(ChunkExecutionOutcome.Exhausted, null, "Retry loop exited without result.");
    }

    private async Task EnsureChunkInputAsync(JobRecord job, TranslationChunk chunk, CancellationToken cancellationToken)
    {
        var workDir = _jobsGuard.Combine(job.Id.ToString("N"), "work", "chunks", $"chunk-{chunk.ChunkIndex:D4}");
        Directory.CreateDirectory(workDir);
        var inputPath = Path.Combine(workDir, "input.pdf");
        if (File.Exists(inputPath))
        {
            ValidatePhysicalInput(inputPath, chunk);
            chunk.InputPath = inputPath;
            chunk.LastError = null;
            await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
            return;
        }

        chunk.Status = TranslationChunkStatus.Preparing;
        await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);

        var sliceWatch = Stopwatch.StartNew();
        var pages = Enumerable.Range(chunk.OriginalStartPage, chunk.PageCount).ToArray();
        try
        {
            var written = _extractor.Extract(job.InputFilePath, pages, inputPath);
            sliceWatch.Stop();
            job.SliceElapsedMs += sliceWatch.ElapsedMilliseconds;
            job.PhysicalSlicesCreated += 1;
            if (written != chunk.PageCount)
            {
                throw new InvalidOperationException(
                    $"Physical slice for chunk {chunk.ChunkIndex} produced {written} pages; expected {chunk.PageCount}.");
            }
            ValidatePhysicalInput(inputPath, chunk);
            chunk.InputPath = inputPath;
            chunk.LastError = null;
            await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
            _logger.LogInformation(
                "[Job {JobId}] ChunkSliceCreated Chunk={Chunk} Pages={Start}-{End} Path={Path} ElapsedMs={Elapsed}",
                job.Id, chunk.Id, chunk.OriginalStartPage, chunk.OriginalEndPage, inputPath, sliceWatch.ElapsedMilliseconds);
        }
        finally
        {
            sliceWatch.Stop();
        }
    }

    private static void ValidatePhysicalInput(string inputPath, TranslationChunk chunk)
    {
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(inputPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        if (doc.PageCount != chunk.PageCount)
        {
            throw new InvalidOperationException(
                $"Physical input for chunk {chunk.ChunkIndex} has {doc.PageCount} pages; expected {chunk.PageCount}.");
        }
    }

    private async Task<ChunkAttemptOutcome> ExecuteSingleAttemptAsync(JobRecord job, TranslationChunk chunk, JobAggregateMetrics metrics, CancellationToken cancellationToken)
    {
        var workDir = _jobsGuard.Combine(job.Id.ToString("N"), "work", "chunks", $"chunk-{chunk.ChunkIndex:D4}");
        var chunkOutputDir = Path.Combine(workDir, "output");
        Directory.CreateDirectory(chunkOutputDir);

        var fields = new TranslationRequestFields
        {
            InputPath = chunk.InputPath!,
            OutputDirectory = chunkOutputDir,
            SourceLanguage = job.SourceLanguage,
            TargetLanguage = job.TargetLanguage,
            Pages = null,
            Threads = _pdfOptions.Threads,
            Service = _pdfOptions.TranslationService,
            PromptPath = _pdfOptions.PromptPath,
            Preservation = _preservation,
            SkipSubsetFonts = _pdfOptions.SkipSubsetFonts,
            IgnoreTranslationCache = false,
            PreparedInput = true,
            PhysicalInputPages = chunk.PageCount,
            ProgressReporter = BuildChunkProgressReporter(job, chunk, _chunkStore, _jobStore, _logger)
        };

        await using var lease = await _resourceGovernor.AcquireAsync(cancellationToken);

        chunk.Status = TranslationChunkStatus.Processing;
        await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);

        SinglePdfTranslationOutcome inner;
        try
        {
            using (metrics.TrackPdf2ZhProcess())
            {
                inner = await _innerEngine.RunAsync(job, fields, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ChunkAttemptOutcomeExtensions.MarkFatal("engine_threw", ex.Message);
        }

        if (inner.Success && !string.IsNullOrEmpty(inner.MonoOutputPath))
        {
            chunk.OutputPath = inner.MonoOutputPath;
            chunk.ExitCode = inner.ExitCode;
            if (inner.PagesCompletedObserved.HasValue)
            {
                var reportedCurrent = inner.PagesCompletedObserved.Value;
                var reportedClamped = chunk.PageCount > 0
                    ? Math.Min(reportedCurrent, chunk.PageCount)
                    : reportedCurrent;
                if (!chunk.PagesCompletedObserved.HasValue || reportedClamped > chunk.PagesCompletedObserved.Value)
                {
                    chunk.PagesCompletedObserved = reportedClamped;
                }
            }
            if (inner.LastObservedPhaseProgress.HasValue
                && (!chunk.LastObservedPhaseProgress.HasValue || inner.LastObservedPhaseProgress.Value > chunk.LastObservedPhaseProgress.Value))
            {
                chunk.LastObservedPhaseProgress = inner.LastObservedPhaseProgress;
            }
            chunk.OutputSizeBytes = inner.OutputSizeBytes;
            chunk.PeakWorkingSetMb = inner.PeakWorkingSetMb;
            chunk.CpuTimeMs = inner.CpuTimeMs;
            return ChunkAttemptOutcomeExtensions.MarkSuccess();
        }

        if (inner.PagesCompletedObserved.HasValue)
        {
            var reportedCurrentFailure = inner.PagesCompletedObserved.Value;
            var reportedFailureClamped = chunk.PageCount > 0
                ? Math.Min(reportedCurrentFailure, chunk.PageCount)
                : reportedCurrentFailure;
            if (!chunk.PagesCompletedObserved.HasValue || reportedFailureClamped > chunk.PagesCompletedObserved.Value)
            {
                chunk.PagesCompletedObserved = reportedFailureClamped;
            }
        }
        if (inner.LastObservedPhaseProgress.HasValue
            && (!chunk.LastObservedPhaseProgress.HasValue || inner.LastObservedPhaseProgress.Value > chunk.LastObservedPhaseProgress.Value))
        {
            chunk.LastObservedPhaseProgress = inner.LastObservedPhaseProgress;
        }
        chunk.OutputSizeBytes = inner.OutputSizeBytes;
        chunk.PeakWorkingSetMb = inner.PeakWorkingSetMb;
        chunk.CpuTimeMs = inner.CpuTimeMs;

        var fatalCode = ClassifyFatalCode(inner.ErrorDetail, inner.ExitCode);
        var transient = fatalCode is null;
        return new ChunkAttemptOutcome(
            Success: false,
            ErrorDetail: inner.ErrorDetail ?? "engine reported failure without detail",
            ExitCode: inner.ExitCode,
            Transient: transient,
            FatalCode: fatalCode);
    }

    private static double? ComputePagesPerMinuteSuccess(TranslationChunk chunk)
    {
        if (chunk.PageCount <= 0 || chunk.ElapsedMs <= 0)
        {
            return null;
        }
        var minutes = chunk.ElapsedMs / 60000.0;
        if (minutes <= 0) return null;
        return chunk.PageCount / minutes;
    }

    internal static Action<Pdf2ZhProgressSample> BuildChunkProgressReporter(
        JobRecord job,
        TranslationChunk chunk,
        ITranslationChunkStore chunkStore,
        IJobStore jobStore,
        ILogger logger)
    {
        var tracker = new ChunkProgressTracker();
        var gate = new object();
        double lastReportedPercent = double.NaN;
        DateTime lastReportedAt = DateTime.UtcNow;

        return sample =>
        {
            try
            {
                lock (gate)
                {
                    var observation = tracker.Observe(sample, chunk.PageCount);

                    if (observation.CurrentUpdated && observation.AppliedCurrent > 0)
                    {
                        var clampedForChunk = chunk.PageCount > 0
                            ? Math.Min(observation.AppliedCurrent, chunk.PageCount)
                            : observation.AppliedCurrent;
                        if (!chunk.PagesCompletedObserved.HasValue || clampedForChunk > chunk.PagesCompletedObserved.Value)
                        {
                            chunk.PagesCompletedObserved = clampedForChunk;
                        }
                    }
                    if (observation.PercentUpdated && observation.AppliedPercent.HasValue)
                    {
                        if (!chunk.LastObservedPhaseProgress.HasValue || observation.AppliedPercent.Value > chunk.LastObservedPhaseProgress.Value)
                        {
                            chunk.LastObservedPhaseProgress = observation.AppliedPercent.Value;
                        }
                    }

                    var now = DateTime.UtcNow;
                    if (!ShouldEmit(observation.AppliedPercent, lastReportedPercent, lastReportedAt, now))
                    {
                        return;
                    }
                    if (observation.AppliedPercent.HasValue)
                    {
                        lastReportedPercent = observation.AppliedPercent.Value;
                    }
                    lastReportedAt = now;

                    var aggregatedCompleted = AggregateCompletedPages(job.Id, chunkStore);
                    var clampedCurrent = chunk.PageCount > 0
                        ? Math.Min(observation.AppliedCurrent, chunk.PageCount)
                        : observation.AppliedCurrent;
                    var totalRequested = Math.Max(0, job.RequestedPages ?? 0);
                    var totalProgressLong = (long)aggregatedCompleted + clampedCurrent;
                    if (totalRequested > 0 && totalProgressLong > totalRequested)
                    {
                        totalProgressLong = totalRequested;
                    }

                    var previousMax = job.MaxObservedCompletedPages;
                    var reported = previousMax > totalProgressLong ? previousMax : totalProgressLong;
                    if (reported > int.MaxValue) reported = int.MaxValue;
                    job.MaxObservedCompletedPages = (int)reported;
                    if ((int)reported > job.CompletedPages)
                    {
                        job.CompletedPages = (int)reported;
                    }

                    if (totalRequested > 0)
                    {
                        var computedPercent = Math.Round(100.0 * reported / totalRequested, 2);
                        if (computedPercent > 100.0) computedPercent = 100.0;
                        if (computedPercent > job.OverallProgressPercent)
                        {
                            job.OverallProgressPercent = computedPercent;
                        }
                    }

                    try
                    {
                        chunkStore.SaveAsync(job.Id, chunk, CancellationToken.None).GetAwaiter().GetResult();
                        jobStore.SaveAsync(job, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "[Job {JobId}] ProgressPersistFailed Chunk={Chunk}", job.Id, chunk.Id);
                    }

                    var totalChunks = job.TotalChunks ?? 0;
                    var chunkProgress = chunk.PageCount > 0
                        ? Math.Round(100.0 * observation.AppliedCurrent / chunk.PageCount, 2)
                        : 0;
                    logger.LogInformation(
                        "[Job {JobId}][Chunk {Chunk}/{Total}] Phase={Phase:F2}% ChunkProgress={ChunkPct:F2}% CompletedPages={Completed}/{Requested} OverallProgress={Overall:F2}%",
                        job.Id, chunk.ChunkIndex, totalChunks,
                        observation.AppliedPercent ?? 0,
                        chunkProgress,
                        job.CompletedPages, totalRequested,
                        job.OverallProgressPercent);
                }
            }
            catch
            {
            }
        };
    }

    private static bool ShouldEmit(double? samplePercent, double lastPercent, DateTime lastAt, DateTime now)
    {
        if (!samplePercent.HasValue)
        {
            return (now - lastAt).TotalSeconds >= 5.0;
        }
        if (double.IsNaN(lastPercent))
        {
            return true;
        }
        var pctDelta = Math.Abs(samplePercent.Value - lastPercent);
        var timeDelta = (now - lastAt).TotalSeconds;
        return pctDelta >= 5.0 || timeDelta >= 5.0;
    }

    private static int AggregateCompletedPages(Guid jobId, ITranslationChunkStore chunkStore)
    {
        try
        {
            var chunks = chunkStore.ListAsync(jobId, CancellationToken.None).GetAwaiter().GetResult();
            var sum = 0;
            foreach (var c in chunks)
            {
                if (c.Status == TranslationChunkStatus.Completed)
                {
                    sum += c.PageCount;
                }
            }
            return sum;
        }
        catch
        {
            return 0;
        }
    }

    private static double? ComputePagesPerMinuteFailure(TranslationChunk chunk, ChunkAttemptOutcome outcome)
    {
        var observed = chunk.PagesCompletedObserved;
        if (observed is null || observed <= 0 || chunk.ElapsedMs <= 0)
        {
            return null;
        }
        var minutes = chunk.ElapsedMs / 60000.0;
        if (minutes <= 0) return null;
        return observed.Value / minutes;
    }

    private static bool IsCompletedOutputValid(TranslationChunk chunk)
    {
        if (string.IsNullOrEmpty(chunk.OutputPath) || !File.Exists(chunk.OutputPath))
        {
            return false;
        }
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(chunk.OutputPath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var expectedPages = chunk.PageCount;
            if (expectedPages > 0 && doc.PageCount != expectedPages)
            {
                return false;
            }
            return doc.PageCount > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? ClassifyFatalCode(string? detail, int? exitCode)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return null;
        }
        var lower = detail.ToLowerInvariant();
        if (lower.Contains("prompt file not found") || lower.Contains("prompt path") || lower.Contains("invalid pages"))
        {
            return "invalid_configuration";
        }
        if (lower.Contains("pdf2zh executable could not be resolved") || lower.Contains("could not execute pdf2zh"))
        {
            return "missing_executable";
        }
        if (lower.Contains("invalid pdf") || lower.Contains("malformed pdf") || lower.Contains("bad magic"))
        {
            return "invalid_pdf";
        }
        if (lower.Contains("page range") || lower.Contains("outside the valid range"))
        {
            return "invalid_range";
        }
        return null;
    }

    private async Task<IReadOnlyList<string>> ResolveOrderedAssemblyOutputsAsync(JobRecord job, CancellationToken cancellationToken)
    {
        var chunks = await _chunkStore.ListAsync(job.Id, cancellationToken);
        var ordered = new List<string>(chunks.Count);
        foreach (var chunk in chunks.OrderBy(c => c.OriginalStartPage).ThenBy(c => c.ChunkIndex))
        {
            if (string.IsNullOrEmpty(chunk.OutputPath) || !File.Exists(chunk.OutputPath))
            {
                var msg = $"Chunk {chunk.Id} has no usable output for final assembly (status={chunk.Status}).";
                _logger.LogError("[Job {JobId}] {Message}", job.Id, msg);
                throw new InvalidOperationException(msg);
            }
            ordered.Add(chunk.OutputPath);
        }
        return ordered;
    }

    private async Task<string?> MergeChunksAsync(JobRecord job, IReadOnlyList<string> orderedOutputs, CancellationToken cancellationToken)
    {
        if (job.OutputFilePath is not null && File.Exists(job.OutputFilePath))
        {
            using (var doc = PdfSharp.Pdf.IO.PdfReader.Open(job.OutputFilePath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import))
            {
                if (doc.PageCount == orderedOutputs.Sum(p => SafeGetPageCount(p)))
                {
                    _logger.LogInformation(
                        "[Job {JobId}] ChunkedEngine.MergeSkipped FinalOutput={Path}",
                        job.Id, job.OutputFilePath);
                    return job.OutputFilePath;
                }
            }
        }

        if (orderedOutputs.Count == 0)
        {
            return null;
        }

        var mergedDir = _jobsGuard.Combine(job.Id.ToString("N"), "output");
        Directory.CreateDirectory(mergedDir);
        var targetName = $"{SafeFileBaseName(job)}.merged.pdf";
        var tempMerged = Path.Combine(mergedDir, targetName);

        var mergeWatch = Stopwatch.StartNew();
        try
        {
            _logger.LogInformation(
                "[Job {JobId}] ChunkedEngine.MergeStart Sources={Sources}",
                job.Id, orderedOutputs.Count);

            var totalPages = _merger.Merge(orderedOutputs, tempMerged, cancellationToken);
            mergeWatch.Stop();
            job.MergeElapsedMs += mergeWatch.ElapsedMilliseconds;
            await _jobStore.SaveAsync(job, cancellationToken);

            _logger.LogInformation(
                "[Job {JobId}] ChunkedEngine.MergeDone Output={Output} Pages={Pages} ElapsedMs={Elapsed}",
                job.Id, tempMerged, totalPages, mergeWatch.ElapsedMilliseconds);

            await CleanupChunksAfterMergeAsync(job, orderedOutputs, cancellationToken);

            return tempMerged;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            mergeWatch.Stop();
            job.MergeElapsedMs += mergeWatch.ElapsedMilliseconds;
            await _jobStore.SaveAsync(job, cancellationToken);
            _logger.LogError(ex, "[Job {JobId}] ChunkedEngine.MergeFailed ElapsedMs={Elapsed}", job.Id, mergeWatch.ElapsedMilliseconds);
            return null;
        }
    }

    private async Task CleanupChunksAfterMergeAsync(JobRecord job, IReadOnlyList<string> orderedOutputs, CancellationToken cancellationToken)
    {
        if (!_pdfOptions.Chunking.DeleteChunkOutputsAfterMerge)
        {
            _logger.LogInformation(
                "[Job {JobId}] ChunkedEngine.OutputsPreserved DeleteChunkOutputsAfterMerge=False",
                job.Id);
            return;
        }

        foreach (var output in orderedOutputs)
        {
            try
            {
                if (File.Exists(output))
                {
                    File.Delete(output);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Job {JobId}] ChunkOutputCleanupFailed Path={Path}", job.Id, output);
            }
        }

        var chunks = await _chunkStore.ListAsync(job.Id, cancellationToken);
        foreach (var chunk in chunks)
        {
            chunk.OutputPath = null;
            await _chunkStore.SaveAsync(job.Id, chunk, cancellationToken);
        }
    }

    private void RecomputeAggregatesFromStore(JobRecord job)
    {
        var chunks = _chunkStore.ListAsync(job.Id, CancellationToken.None).GetAwaiter().GetResult();
        var completed = 0;
        var failed = 0;
        var cancelled = 0;
        var completedPages = 0;
        var inFlightPages = 0;
        var translationElapsedMs = 0L;
        var pending = 0;
        var running = 0;
        foreach (var c in chunks)
        {
            switch (c.Status)
            {
                case TranslationChunkStatus.Completed:
                    completed++;
                    completedPages += c.PageCount;
                    translationElapsedMs += Math.Max(0, c.ElapsedMs);
                    break;
                case TranslationChunkStatus.OriginalPassthrough:
                    completedPages += c.PageCount;
                    break;
                case TranslationChunkStatus.Failed:
                    failed++;
                    translationElapsedMs += Math.Max(0, c.ElapsedMs);
                    break;
                case TranslationChunkStatus.Cancelled:
                    cancelled++;
                    translationElapsedMs += Math.Max(0, c.ElapsedMs);
                    break;
                case TranslationChunkStatus.Preparing:
                case TranslationChunkStatus.Processing:
                    running++;
                    translationElapsedMs += Math.Max(0, c.ElapsedMs);
                    var observedCurrent = c.PagesCompletedObserved ?? 0;
                    if (observedCurrent > 0)
                    {
                        var clamped = c.PageCount > 0
                            ? Math.Min(observedCurrent, c.PageCount)
                            : observedCurrent;
                        inFlightPages += clamped;
                    }
                    break;
                default:
                    pending++;
                    break;
            }
        }

        var computedCompletedPages = completedPages + inFlightPages;
        var totalRequested = job.RequestedPages ?? 0;
        if (totalRequested > 0 && computedCompletedPages > totalRequested)
        {
            computedCompletedPages = totalRequested;
        }

        var previousMax = job.MaxObservedCompletedPages;
        var reported = previousMax > computedCompletedPages ? previousMax : computedCompletedPages;
        if (reported > int.MaxValue) reported = int.MaxValue;
        job.MaxObservedCompletedPages = (int)reported;
        if ((int)reported > job.CompletedPages)
        {
            job.CompletedPages = (int)reported;
        }

        job.CompletedChunks = completed;
        job.FailedChunks = failed;
        job.CancelledChunks = cancelled;
        job.TranslationElapsedMs = translationElapsedMs;
        if (job.ActiveProcessingElapsedMs > 0 && reported > 0)
        {
            var minutes = job.ActiveProcessingElapsedMs / 60000.0;
            job.AveragePagesPerMinute = minutes > 0
                ? Math.Round(reported / minutes, 4)
                : null;
        }
        if (totalRequested > 0 && completed > 0)
        {
            var totalChunkElapsedMs = 0L;
            foreach (var c in chunks)
            {
                if (c.Status == TranslationChunkStatus.Completed && c.ElapsedMs > 0 && c.PageCount > 0)
                {
                    totalChunkElapsedMs += c.ElapsedMs;
                }
            }
            if (totalChunkElapsedMs > 0)
            {
                var chunkMinutes = totalChunkElapsedMs / 60000.0;
                if (chunkMinutes > 0)
                {
                    job.AverageChunkPagesPerMinute = Math.Round(completedPages / chunkMinutes, 4);
                }
            }
        }
        UpdateAggregateProgress(job, pending, running);
    }

    private void UpdateAggregateProgress(JobRecord job)
    {
        UpdateAggregateProgress(job, pending: 0, running: 0);
    }

    private void UpdateAggregateProgress(JobRecord job, int pending, int running)
    {
        if (job.Progress is null)
        {
            job.Progress = new TranslationChunkProgress();
        }
        job.Progress.Total = job.TotalChunks ?? 0;
        job.Progress.Completed = job.CompletedChunks;
        job.Progress.Failed = job.FailedChunks;
        job.Progress.Cancelled = job.CancelledChunks;
        job.Progress.Pending = pending > 0 ? pending : Math.Max(0, (job.TotalChunks ?? 0) - job.CompletedChunks - job.FailedChunks - job.CancelledChunks - job.Progress.Running);
        job.Progress.Running = running > 0 ? running : job.Progress.Running;
        job.Progress.UpdatedAt = DateTime.UtcNow;
        job.ChunksUpdatedAt = DateTime.UtcNow;

        var totalRequested = job.RequestedPages ?? 0;
        if (totalRequested > 0 && job.CompletedPages > 0)
        {
            var newPercent = Math.Round(100.0 * job.CompletedPages / totalRequested, 2);
            if (newPercent > 100.0) newPercent = 100.0;
            if (newPercent > job.OverallProgressPercent)
            {
                job.OverallProgressPercent = newPercent;
            }
        }
    }

    private JobConfigSnapshot BuildConfigSnapshot()
    {
        return BuildConfigSnapshot(composition: null);
    }

    private JobConfigSnapshot BuildConfigSnapshot(PromptCompositionResult? composition)
    {
        string? promptHash = null;
        try
        {
            var resolvedPrompt = _promptPathResolver.Resolve(_pdfOptions.PromptPath, _hostEnvironment.ContentRootPath);
            if (File.Exists(resolvedPrompt))
            {
                using var stream = File.OpenRead(resolvedPrompt);
                using var sha = SHA256.Create();
                var hash = sha.ComputeHash(stream);
                promptHash = Convert.ToHexString(hash);
            }
        }
        catch
        {
        }

        return new JobConfigSnapshot
        {
            TranslationService = _pdfOptions.TranslationService,
            Model = _secrets.GetMiniMaxModel(),
            BaseUrl = _miniMaxOptions.BaseUrl,
            SourceLanguage = "auto",
            TargetLanguage = "auto",
            ChunkingEnabled = _pdfOptions.Chunking.Enabled,
            ChunkSizePages = _pdfOptions.Chunking.ChunkSizePages,
            MaxConcurrentChunks = _pdfOptions.Chunking.MaxConcurrentChunks,
            MaxChunkAttempts = _pdfOptions.Chunking.MaxChunkAttempts,
            RetryBaseDelaySeconds = _pdfOptions.Chunking.RetryBaseDelaySeconds,
            ResumeIncompleteJobs = _pdfOptions.Chunking.ResumeIncompleteJobs,
            DeleteChunkInputsAfterSuccess = _pdfOptions.Chunking.DeleteChunkInputsAfterSuccess,
            DeleteChunkOutputsAfterMerge = _pdfOptions.Chunking.DeleteChunkOutputsAfterMerge,
            Threads = _pdfOptions.Threads,
            SkipSubsetFonts = _pdfOptions.SkipSubsetFonts,
            PromptPath = _pdfOptions.PromptPath,
            PromptHash = promptHash,
            BasePromptSha256 = composition?.BasePromptSha256 ?? promptHash,
            GlossarySha256 = composition?.GlossarySha256,
            ComposedPromptSha256 = composition?.ComposedPromptSha256,
            PromptCharacters = composition?.PromptCharacters,
            PromptUtf8Bytes = composition?.PromptUtf8Bytes,
            PreservationEnabled = _preservation.Enabled,
            PreservationTechnicalPatternCount = _preservation.PreservedTechnicalFontPatterns?.Count ?? 0,
            PreservationFormulaPatternCount = _preservation.PreservedFormulaFontPatterns?.Count ?? 0,
            PreservationCharacterPatternCount = _preservation.PreservedCharacterPatterns?.Count ?? 0,
            PreserveOriginalPageRangesCount = _pdfOptions.Chunking.PreserveOriginalPageRanges?.Count ?? 0
        };
    }

    private async Task<PromptCompositionResult?> TryComposePromptAsync(JobRecord job, CancellationToken cancellationToken)
    {
        string? resolvedBase = null;
        try
        {
            resolvedBase = _promptPathResolver.Resolve(_pdfOptions.PromptPath, _hostEnvironment.ContentRootPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Job {JobId}] PromptComposition.BasePromptResolveFailed Path={Path}", job.Id, _pdfOptions.PromptPath);
            return null;
        }

        if (!File.Exists(resolvedBase))
        {
            return null;
        }

        string? resolvedGlossary = null;
        try
        {
            resolvedGlossary = _promptPathResolver.Resolve(_pdfOptions.GlossaryPath, _hostEnvironment.ContentRootPath);
        }
        catch (FileNotFoundException)
        {
            resolvedGlossary = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Job {JobId}] PromptComposition.GlossaryResolveFailed Path={Path}", job.Id, _pdfOptions.GlossaryPath);
            resolvedGlossary = null;
        }

        if (resolvedGlossary is not null && !File.Exists(resolvedGlossary))
        {
            resolvedGlossary = null;
        }

        var workDir = _jobsGuard.Combine(job.Id.ToString("N"), "work");
        Directory.CreateDirectory(workDir);
        var outputPath = Path.Combine(workDir, "generated-prompt.txt");

        try
        {
            var composition = await _promptComposer
                .ComposeAsync(resolvedBase, resolvedGlossary ?? string.Empty, outputPath, cancellationToken)
                .ConfigureAwait(false);

            job.ComposedPromptPath = composition.OutputPath;
            _logger.LogInformation(
                "[Job {JobId}] PromptComposed BaseSha={Base} GlossarySha={Glossary} ComposedSha={Composed} Bytes={Bytes} Chars={Chars} Path={Path}",
                job.Id, composition.BasePromptSha256, composition.GlossarySha256, composition.ComposedPromptSha256,
                composition.PromptUtf8Bytes, composition.PromptCharacters, composition.OutputPath);
            return composition;
        }
        catch (InvalidPromptException ex)
        {
            _logger.LogError(ex, "[Job {JobId}] PromptComposition.InvalidPrompt", job.Id);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Job {JobId}] PromptComposition.Failed", job.Id);
            return null;
        }
    }

    private static bool IsCompatible(JobConfigSnapshot existing, JobConfigSnapshot current)
    {
        return existing.ChunkSizePages == current.ChunkSizePages
            && existing.ChunkingEnabled == current.ChunkingEnabled
            && existing.Model == current.Model
            && existing.BaseUrl == current.BaseUrl
            && existing.PromptPath == current.PromptPath
            && existing.PromptHash == current.PromptHash
            && existing.Threads == current.Threads
            && existing.SkipSubsetFonts == current.SkipSubsetFonts
            && existing.PreservationEnabled == current.PreservationEnabled
            && existing.PreservationTechnicalPatternCount == current.PreservationTechnicalPatternCount
            && existing.PreservationFormulaPatternCount == current.PreservationFormulaPatternCount
            && existing.PreservationCharacterPatternCount == current.PreservationCharacterPatternCount
            && existing.PreserveOriginalPageRangesCount == current.PreserveOriginalPageRangesCount
            && existing.TranslationService == current.TranslationService;
    }

    private static string Format(JobConfigSnapshot snapshot)
    {
        return $"{snapshot.TranslationService}/{snapshot.Model}@chunk={snapshot.ChunkSizePages}/threads={snapshot.Threads}/preserve={snapshot.PreservationEnabled}/{snapshot.PreservationTechnicalPatternCount}+{snapshot.PreservationFormulaPatternCount}+{snapshot.PreservationCharacterPatternCount}";
    }

    private async Task<JobRecord?> SafeLoadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            return await _jobStore.GetAsync(jobId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Job {JobId}] SafeLoadJobAsync.Failed", jobId);
            return null;
        }
    }

    private static string SafeFileBaseName(JobRecord job)
    {
        var name = Path.GetFileNameWithoutExtension(job.OriginalFileName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return job.Id.ToString("N");
        }
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        }
        return sb.ToString();
    }

    private static int SafeGetPageCount(string path)
    {
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch
        {
            return 0;
        }
    }

    private int ResolveDocumentPageCount(JobRecord job)
    {
        if (job.DocumentPageCount is int docPages && docPages > 0)
        {
            return docPages;
        }
        try
        {
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(job.InputFilePath, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            return doc.PageCount;
        }
        catch
        {
            return 0;
        }
    }

    private NormalizedRequestedPages NormalizeRequestedPages(JobRecord job, TranslationRequestFields fields)
    {
        var pagesText = !string.IsNullOrWhiteSpace(job.Pages)
            ? job.Pages
            : fields.Pages;
        if (string.IsNullOrWhiteSpace(pagesText))
        {
            return new NormalizedRequestedPages(Array.Empty<int>(), string.Empty);
        }
        try
        {
            var parsed = PhysicalPageSlicing.PageRangeParser.Parse(pagesText);
            var ordered = parsed.OrderBy(p => p).ToArray();
            return new NormalizedRequestedPages(ordered, PhysicalPageSlicing.PageRangeParser.Format(ordered));
        }
        catch
        {
            return new NormalizedRequestedPages(Array.Empty<int>(), string.Empty);
        }
    }

    private readonly record struct NormalizedRequestedPages(int[] SortedPages, string CompactPages);
}

internal static class ChunkAttemptOutcomeExtensions
{
    public static ChunkAttemptOutcome MarkSuccess()
        => new(Success: true, ErrorDetail: null, ExitCode: 0, Transient: false, FatalCode: null);

    public static ChunkAttemptOutcome MarkFatal(string code, string? detail)
        => new(Success: false, ErrorDetail: detail, ExitCode: null, Transient: false, FatalCode: code);
}
