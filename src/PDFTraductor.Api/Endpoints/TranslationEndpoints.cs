using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Api.Endpoints;

public static class TranslationEndpoints
{
    public static IEndpointRouteBuilder MapTranslationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/translations");

        group.MapPost("", CreateTranslationAsync)
            .WithName("CreateTranslation")
            .WithSummary("Upload a PDF and queue a translation.")
            .WithDescription("Streams the PDF via MultipartReader (no full file bufferization). Returns 202 with the new job GUID, or a 4xx error describing the failure.")
            .DisableAntiforgery();

        group.MapGet("{id:guid}", GetTranslationAsync)
            .WithName("GetTranslation")
            .WithSummary("Get translation job status.")
            .WithDescription("Returns the persisted job record or 404 if the GUID is unknown.");

        group.MapGet("{id:guid}/download", DownloadTranslationAsync)
            .WithName("DownloadTranslation")
            .WithSummary("Download the translated PDF.")
            .WithDescription("Streams the single-language output PDF renamed to <original>.<lang>.pdf. Returns 409 if the job is not Completed.");

        group.MapPost("{id:guid}/cancel", CancelTranslationAsync)
            .WithName("CancelTranslation")
            .WithSummary("Cancel a queued or running translation.")
            .WithDescription("Marks the job as Cancelled and signals the running BackgroundService to abort the subprocess.");

        group.MapPost("{id:guid}/resume", ResumeTranslationAsync)
            .WithName("ResumeTranslation")
            .WithSummary("Re-queue an existing translation job.")
            .WithDescription("Re-enqueues the job so the BackgroundService processes it from the latest persisted state. 404 when missing; 409 when the job is already queued or processing; for Completed the endpoint is idempotent (200 with the current view); for Cancelled pass ?confirm=true to force the requeue (otherwise 409). The response is 202 with the updated TranslationResponse.");

        group.MapDelete("{id:guid}", DeleteTranslationAsync)
            .WithName("DeleteTranslation")
            .WithSummary("Delete the translation job and its files.")
            .WithDescription("Removes the input PDF, the output artefacts and the job.json for the given GUID. Idempotent.");

        return app;
    }

    public static async Task<IResult> CreateTranslationAsync(
        HttpRequest request,
        CancellationToken cancellationToken,
        IPdfValidator validator,
        IFileNameSanitizer sanitizer,
        IJobStore jobStore,
        ITranslationQueue queue,
        ISensitiveValueProvider secrets,
        IMiniMaxModelVerifier verifier,
        IInputPathGuard inputGuard,
        IOptions<PdfTranslationOptions> pdfOptions,
        ILogger<TranslationResponse> logger)
    {
        if (!request.HasFormContentType)
        {
            return Results.Json(
                new ProblemResponse { Error = "UnsupportedMediaType", Detail = "Content-Type must be multipart/form-data." },
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var maxBytes = pdfOptions.Value.MaxPdfSizeMB * 1024L * 1024L;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || string.IsNullOrEmpty(mediaType.Boundary.Value))
        {
            return Results.BadRequest(new ProblemResponse { Error = "InvalidBoundary", Detail = "Multipart boundary is missing." });
        }

        var boundary = mediaType.Boundary.Value!;
        var reader = new MultipartReader(boundary, request.Body);
        MultipartSection? section;
        StoredFile? storedFile = null;
        string? sourceLanguage = null;
        string? targetLanguage = null;
        string? pages = null;

        try
        {
            while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition))
                {
                    continue;
                }

                if (HasFileContentDisposition(contentDisposition))
                {
                    storedFile = await SaveFileSectionAsync(section,
                        storedName => inputGuard.Combine(storedName),
                        maxBytes, cancellationToken);
                }
                else if (HasFormDataContentDisposition(contentDisposition))
                {
                    var key = HeaderUtilities.RemoveQuotes(contentDisposition.Name)!.Value;
                    using var buffer = new MemoryStream();
                    await section.Body.CopyToAsync(buffer, cancellationToken);
                    var value = System.Text.Encoding.UTF8.GetString(buffer.ToArray()).Trim();

                    switch (key)
                    {
                        case "sourceLanguage": sourceLanguage = value; break;
                        case "targetLanguage": targetLanguage = value; break;
                        case "pages": pages = string.IsNullOrWhiteSpace(value) ? null : value; break;
                    }
                }
            }
        }
        catch (InvalidDataException ex)
        {
            if (storedFile is not null)
            {
                TryDelete(storedFile.StoredPath);
            }
            var isTooLarge = ex.Message.Contains("exceeds", StringComparison.OrdinalIgnoreCase)
                && ex.Message.Contains("MB limit", StringComparison.OrdinalIgnoreCase);
            if (isTooLarge)
            {
                return Results.Json(
                    new ProblemResponse { Error = "too_big", Detail = ex.Message },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            return Results.BadRequest(new ProblemResponse { Error = "MalformedMultipart", Detail = ex.Message });
        }

        if (storedFile is null)
        {
            return Results.BadRequest(new ProblemResponse { Error = "MissingFile", Detail = "A 'file' part with a PDF is required." });
        }

        try
        {
            await using var validationStream = File.OpenRead(storedFile.StoredPath);
            await validator.ValidateAsync(validationStream, storedFile.OriginalFileName, storedFile.ContentType, cancellationToken);
        }
        catch (PdfValidationException ex)
        {
            TryDelete(storedFile.StoredPath);
            var statusCode = string.Equals(ex.Code, "too_big", StringComparison.OrdinalIgnoreCase)
                ? StatusCodes.Status413PayloadTooLarge
                : StatusCodes.Status400BadRequest;
            return Results.Json(new ProblemResponse { Error = ex.Code, Detail = ex.Message }, statusCode: statusCode);
        }

        var apiKey = secrets.GetMiniMaxApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            const string envName = "MINIMAX_API_KEY";
            TryDelete(storedFile.StoredPath);
            return Results.Json(new ProblemResponse
            {
                Error = "MissingApiKey",
                Detail = $"The environment variable {envName} is not set. Cannot start a translation."
            }, statusCode: StatusCodes.Status400BadRequest);
        }

        var verification = await verifier.VerifyAsync(cancellationToken);
        if (verification.NetworkReachable && !verification.ModelAvailable)
        {
            TryDelete(storedFile.StoredPath);
            var message = verification.KeyValid
                ? $"Subscription key is valid but does not include model '{verification.ModelName}'. {verification.Message}"
                : verification.Message ?? "MiniMax verification failed.";
            return Results.Json(new ProblemResponse
            {
                Error = "ModelUnavailable",
                Detail = message
            }, statusCode: StatusCodes.Status400BadRequest);
        }

        var downloadFileName = storedFile.OriginalFileName is not null
            ? sanitizer.Sanitize(storedFile.OriginalFileName).DownloadFileName
            : "document.pdf";

        var record = new JobRecord
        {
            OriginalFileName = downloadFileName,
            SourceLanguage = string.IsNullOrWhiteSpace(sourceLanguage) ? "en" : sourceLanguage!,
            TargetLanguage = string.IsNullOrWhiteSpace(targetLanguage) ? "es" : targetLanguage!,
            Pages = pages,
            InputFilePath = storedFile.StoredPath,
            Status = JobStatus.Queued
        };

        await jobStore.CreateAsync(record, CancellationToken.None);
        await queue.EnqueueAsync(record.Id, cancellationToken);
        logger.LogInformation("JobCreated {JobId} file={File} pages={Pages}",
            record.Id, record.OriginalFileName, record.Pages ?? "<all>");

        return Results.Accepted($"/api/translations/{record.Id}", new TranslationResponse
        {
            Id = record.Id,
            Status = record.Status.ToString(),
            FileName = record.OriginalFileName
        });
    }

    public static async Task<IResult> GetTranslationAsync(
        Guid id,
        IJobStore jobStore,
        CancellationToken cancellationToken)
    {
        var record = await jobStore.GetAsync(id, cancellationToken);
        if (record is null)
        {
            return Results.NotFound(new ProblemResponse { Error = "NotFound", Detail = $"Job {id} not found." });
        }

        return Results.Ok(new TranslationJobView
        {
            Id = record.Id,
            Status = record.Status.ToString(),
            FileName = record.OriginalFileName,
            SourceLanguage = record.SourceLanguage,
            TargetLanguage = record.TargetLanguage,
            Pages = record.Pages,
            CreatedAt = record.CreatedAt,
            StartedAt = record.StartedAt,
            CompletedAt = record.CompletedAt,
            OutputFileName = record.OutputFileName,
            Error = record.Error,
            ChunkingEnabled = record.ConfigSnapshot?.ChunkingEnabled,
            ChunkSizePages = record.ConfigSnapshot?.ChunkSizePages,
            TotalChunks = record.TotalChunks,
            CompletedChunks = record.CompletedChunks,
            FailedChunks = record.FailedChunks,
            CancelledChunks = record.CancelledChunks,
            CurrentChunk = record.CurrentChunk,
            RequestedPages = record.RequestedPages,
            CompletedPages = record.CompletedPages,
            OverallProgressPercent = record.OverallProgressPercent,
            ActiveProcessingElapsedMs = record.ActiveProcessingElapsedMs,
            MergeElapsedMs = record.MergeElapsedMs,
            SliceElapsedMs = record.SliceElapsedMs,
            RetriedChunks = record.RetriedChunks,
            ChunkingApplied = record.ChunkingApplied,
            PhysicalSlicesCreated = record.PhysicalSlicesCreated
        });
    }

    public static async Task<IResult> DownloadTranslationAsync(
        Guid id,
        IJobStore jobStore,
        CancellationToken cancellationToken)
    {
        var record = await jobStore.GetAsync(id, cancellationToken);
        if (record is null)
        {
            return Results.NotFound(new ProblemResponse { Error = "NotFound", Detail = $"Job {id} not found." });
        }

        if (record.Status != JobStatus.Completed || string.IsNullOrEmpty(record.OutputFilePath) || !File.Exists(record.OutputFilePath))
        {
            return Results.Json(new ProblemResponse { Error = "NotReady", Detail = $"Job status is {record.Status}." }, statusCode: StatusCodes.Status409Conflict);
        }

        var stream = File.OpenRead(record.OutputFilePath);
        return Results.File(stream, "application/pdf", record.OutputFileName ?? record.OriginalFileName);
    }

    public static async Task<IResult> CancelTranslationAsync(
        Guid id,
        IJobStore jobStore,
        ITranslationQueue queue,
        CancellationToken cancellationToken)
    {
        var record = await jobStore.GetAsync(id, cancellationToken);
        if (record is null)
        {
            return Results.NotFound(new ProblemResponse { Error = "NotFound", Detail = $"Job {id} not found." });
        }

        if (record.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled)
        {
            return Results.Ok(new TranslationResponse
            {
                Id = record.Id,
                Status = record.Status.ToString(),
                FileName = record.OriginalFileName
            });
        }

        var cancelled = queue.TryCancel(id);
        record.Status = JobStatus.Cancelled;
        record.CompletedAt = DateTime.UtcNow;
        record.Error = record.Error ?? "Cancelled by user.";
        await jobStore.SaveAsync(record, CancellationToken.None);

        return Results.Ok(new TranslationResponse
        {
            Id = record.Id,
            Status = record.Status.ToString(),
            FileName = record.OriginalFileName
        });
    }

    public static async Task<IResult> ResumeTranslationAsync(
        Guid id,
        bool? confirm,
        IJobStore jobStore,
        ITranslationQueue queue,
        ILogger<TranslationResponse> logger,
        CancellationToken cancellationToken)
    {
        var record = await jobStore.GetAsync(id, cancellationToken);
        if (record is null)
        {
            return Results.NotFound(new ProblemResponse { Error = "NotFound", Detail = $"Job {id} not found." });
        }

        switch (record.Status)
        {
            case JobStatus.Completed:
                logger.LogInformation("JobResumeIdempotent {JobId} Status=Completed", record.Id);
                return Results.Ok(new TranslationResponse
                {
                    Id = record.Id,
                    Status = record.Status.ToString(),
                    FileName = record.OriginalFileName,
                    Error = record.Error
                });

            case JobStatus.Queued:
            case JobStatus.Processing:
                return Results.Json(new ProblemResponse
                {
                    Error = "AlreadyActive",
                    Detail = $"Job {record.Id} is already {record.Status}."
                }, statusCode: StatusCodes.Status409Conflict);

            case JobStatus.Cancelled:
                if (!confirm.GetValueOrDefault(false))
                {
                    return Results.Json(new ProblemResponse
                    {
                        Error = "ResumeRequiresConfirm",
                        Detail = "Pass ?confirm=true to requeue a cancelled job."
                    }, statusCode: StatusCodes.Status409Conflict);
                }
                break;

            case JobStatus.Failed:
                break;
        }

        record.Status = JobStatus.Queued;
        record.CompletedAt = null;
        record.Error = null;
        record.StartedAt = null;
        record.OutputFileName = null;
        record.OutputFilePath = null;
        await jobStore.SaveAsync(record, CancellationToken.None);
        await queue.EnqueueAsync(record.Id, CancellationToken.None);

        logger.LogInformation("JobResume {JobId} PreviousStatus={Previous}",
            record.Id, record.Status);

        return Results.Accepted($"/api/translations/{record.Id}", new TranslationResponse
        {
            Id = record.Id,
            Status = record.Status.ToString(),
            FileName = record.OriginalFileName
        });
    }

    public static async Task<IResult> DeleteTranslationAsync(
        Guid id,
        IJobStore jobStore,
        CancellationToken cancellationToken)
    {
        var record = await jobStore.GetAsync(id, cancellationToken);
        if (record is null)
        {
            return Results.NoContent();
        }

        if (!string.IsNullOrWhiteSpace(record.InputFilePath) && File.Exists(record.InputFilePath))
        {
            try { File.Delete(record.InputFilePath); } catch { }
        }

        await jobStore.DeleteAsync(id, CancellationToken.None);
        return Results.NoContent();
    }

    private static bool HasFileContentDisposition(ContentDispositionHeaderValue cd)
        => cd is not null && cd.DispositionType.Equals("form-data")
            && (!string.IsNullOrWhiteSpace(cd.FileName.Value) || !string.IsNullOrWhiteSpace(cd.FileNameStar.Value));

    private static bool HasFormDataContentDisposition(ContentDispositionHeaderValue cd)
        => cd is not null && cd.DispositionType.Equals("form-data")
            && string.IsNullOrWhiteSpace(cd.FileName.Value)
            && string.IsNullOrWhiteSpace(cd.FileNameStar.Value);

    private static async Task<StoredFile> SaveFileSectionAsync(
        MultipartSection section,
        Func<string, string> pathBuilder,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var contentDisposition = ContentDispositionHeaderValue.Parse(section.ContentDisposition);
        var originalName = HeaderUtilities.RemoveQuotes(contentDisposition.FileName)!.Value
            ?? HeaderUtilities.RemoveQuotes(contentDisposition.FileNameStar)!.Value;

        var storedName = $"{Guid.NewGuid():N}.pdf";
        var targetPath = pathBuilder(storedName);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        long total = 0;
        await using (var fs = File.Create(targetPath))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await section.Body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    fs.Close();
                    TryDelete(targetPath);
                    throw new InvalidDataException($"Uploaded file exceeds {maxBytes / (1024 * 1024)} MB limit.");
                }

                await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }

        return new StoredFile(targetPath, originalName ?? "document.pdf", section.ContentType, total);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed record StoredFile(string StoredPath, string OriginalFileName, string? ContentType, long Size);
}
