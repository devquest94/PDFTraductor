namespace PDFTraductor.Api.Services.Chunking;

public enum ChunkRetryDecision
{
    RetryTransient,
    FatalNoRetry,
    ExceededAttempts
}

public sealed record ChunkRetryClassification(
    ChunkRetryDecision Decision,
    string Reason,
    bool Transient);

public static class ChunkRetryClassifier
{
    public static ChunkRetryClassification Classify(
        ChunkAttemptOutcome outcome,
        int attemptsSoFar,
        int maxAttempts)
    {
        if (attemptsSoFar < 1)
        {
            attemptsSoFar = 1;
        }

        if (maxAttempts < 1)
        {
            return new ChunkRetryClassification(ChunkRetryDecision.FatalNoRetry, "MaxAttempts must be >= 1.", false);
        }

        if (outcome.FatalCode is not null)
        {
            return new ChunkRetryClassification(
                ChunkRetryDecision.FatalNoRetry,
                $"{outcome.FatalCode}: {outcome.ErrorDetail ?? "fatal failure"}",
                false);
        }

        if (outcome.Transient)
        {
            if (attemptsSoFar >= maxAttempts)
            {
                return new ChunkRetryClassification(
                    ChunkRetryDecision.ExceededAttempts,
                    $"Transient failure but {attemptsSoFar}/{maxAttempts} attempts exhausted.",
                    true);
            }

            return new ChunkRetryClassification(
                ChunkRetryDecision.RetryTransient,
                outcome.ErrorDetail ?? "transient failure",
                true);
        }

        return new ChunkRetryClassification(
            ChunkRetryDecision.FatalNoRetry,
            outcome.ErrorDetail ?? "non-transient failure",
            false);
    }
}

public sealed record ChunkAttemptOutcome(
    bool Success,
    string? ErrorDetail,
    int? ExitCode,
    bool Transient,
    string? FatalCode);
