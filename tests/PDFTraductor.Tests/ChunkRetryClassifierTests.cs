using PDFTraductor.Api.Services.Chunking;

namespace PDFTraductor.Tests;

public class ChunkRetryClassifierTests
{
    [Fact]
    public void TransientFailure_BelowAttempts_Retries()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "timeout reached", null, Transient: true, FatalCode: null),
            attemptsSoFar: 1,
            maxAttempts: 2);

        Assert.Equal(ChunkRetryDecision.RetryTransient, classification.Decision);
        Assert.True(classification.Transient);
        Assert.Contains("timeout", classification.Reason);
    }

    [Fact]
    public void TransientFailure_AtMaxAttempts_Exceeded()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "rate limit", null, Transient: true, FatalCode: null),
            attemptsSoFar: 2,
            maxAttempts: 2);

        Assert.Equal(ChunkRetryDecision.ExceededAttempts, classification.Decision);
        Assert.True(classification.Transient);
    }

    [Fact]
    public void FatalCode_AlwaysFatalNoRetry()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "prompt missing", null, Transient: false, FatalCode: "invalid_configuration"),
            attemptsSoFar: 1,
            maxAttempts: 5);

        Assert.Equal(ChunkRetryDecision.FatalNoRetry, classification.Decision);
        Assert.False(classification.Transient);
        Assert.Contains("invalid_configuration", classification.Reason);
    }

    [Fact]
    public void NonTransient_FatalNoRetry()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "weird", null, Transient: false, FatalCode: null),
            attemptsSoFar: 1,
            maxAttempts: 2);

        Assert.Equal(ChunkRetryDecision.FatalNoRetry, classification.Decision);
    }

    [Fact]
    public void MaxAttemptsZero_FatalNoRetry()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "x", null, Transient: true, FatalCode: null),
            attemptsSoFar: 1,
            maxAttempts: 0);

        Assert.Equal(ChunkRetryDecision.FatalNoRetry, classification.Decision);
    }

    [Fact]
    public void AttemptsBelowOne_ClampedToOne()
    {
        var classification = ChunkRetryClassifier.Classify(
            new ChunkAttemptOutcome(false, "x", null, Transient: true, FatalCode: null),
            attemptsSoFar: 0,
            maxAttempts: 1);

        Assert.Equal(ChunkRetryDecision.ExceededAttempts, classification.Decision);
    }
}
