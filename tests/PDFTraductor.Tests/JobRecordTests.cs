using PDFTraductor.Api.Models;

namespace PDFTraductor.Tests;

public class JobRecordTests
{
    [Fact]
    public void NewJob_DefaultsToQueued()
    {
        var job = new JobRecord
        {
            OriginalFileName = "doc.pdf",
            SourceLanguage = "en",
            TargetLanguage = "es"
        };
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.True((DateTime.UtcNow - job.CreatedAt).TotalSeconds < 10);
    }

    [Theory]
    [InlineData(JobStatus.Queued, JobStatus.Processing)]
    [InlineData(JobStatus.Processing, JobStatus.Completed)]
    [InlineData(JobStatus.Processing, JobStatus.Failed)]
    [InlineData(JobStatus.Queued, JobStatus.Cancelled)]
    [InlineData(JobStatus.Processing, JobStatus.Cancelled)]
    public void StatusCanTransitionBetweenAllowedStates(JobStatus from, JobStatus to)
    {
        var job = new JobRecord { Status = from };
        job.Status = to;
        Assert.Equal(to, job.Status);
    }
}
