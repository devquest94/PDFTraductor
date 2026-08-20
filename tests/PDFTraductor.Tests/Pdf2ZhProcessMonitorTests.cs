using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class Pdf2ZhProcessMonitorTests
{
    [Fact]
    public void ElapsedFormat_FormatsAsZeroPaddedHhMmSs()
    {
        Assert.Equal("00:00:00", ElapsedFormat.Format(TimeSpan.Zero));
        Assert.Equal("00:00:42", ElapsedFormat.Format(TimeSpan.FromSeconds(42)));
        Assert.Equal("00:01:23", ElapsedFormat.Format(TimeSpan.FromSeconds(83)));
        Assert.Equal("01:02:03", ElapsedFormat.Format(new TimeSpan(1, 2, 3)));
        Assert.Equal("00:00:00", ElapsedFormat.Format(TimeSpan.FromMilliseconds(-5)));
    }

    [Fact]
    public void BoundedLineBuffer_EvictsOldestLinesBeyondCapacity()
    {
        var buffer = new BoundedLineBuffer(3);
        Assert.Equal(0, buffer.LineCount);

        buffer.Append("a");
        buffer.Append("b");
        buffer.Append("c");
        Assert.Equal(3, buffer.LineCount);

        buffer.Append("d");
        Assert.Equal(3, buffer.LineCount);

        var tail = buffer.SnapshotTail(10);
        Assert.Contains("b", tail);
        Assert.Contains("c", tail);
        Assert.Contains("d", tail);
        Assert.DoesNotContain("\na\n", tail);  // 'a' evicted
    }

    [Fact]
    public void BoundedLineBuffer_SnapshotTail_RespectsTakeLimit()
    {
        var buffer = new BoundedLineBuffer(10);
        for (var i = 0; i < 7; i++) buffer.Append($"line{i}");

        Assert.Equal("line4" + Environment.NewLine + "line5" + Environment.NewLine + "line6",
            buffer.SnapshotTail(3));
    }

    [Fact]
    public void LastLineDedup_FirstEmission_AlwaysReturned()
    {
        var dedup = new LastLineDedup();
        Assert.True(dedup.ShouldEmit("hello"));
    }

    [Fact]
    public void LastLineDedup_ConsecutiveDuplicateLinesAreThrottled()
    {
        var dedup = new LastLineDedup();
        Assert.True(dedup.ShouldEmit("Reading page 5/10"));
        Assert.False(dedup.ShouldEmit("Reading page 5/10"));
        Assert.False(dedup.ShouldEmit("Reading page 5/10"));
        Assert.True(dedup.ShouldEmit("Reading page 6/10"));
        Assert.False(dedup.ShouldEmit("Reading page 6/10"));
        Assert.True(dedup.ShouldEmit("Done."));
    }

    [Fact]
    public void LastLineDedup_EmptyLinesAreIgnored()
    {
        var dedup = new LastLineDedup();
        Assert.False(dedup.ShouldEmit(""));
        Assert.False(dedup.ShouldEmit(null));
    }

    [Theory]
    [InlineData("INFO - pdfminer: starting", StdErrSeverity.Level.Information)]
    [InlineData("INFO: starting", StdErrSeverity.Level.Information)]
    [InlineData("WARN - this is a warning", StdErrSeverity.Level.Warning)]
    [InlineData("WARNING: deprecated", StdErrSeverity.Level.Warning)]
    [InlineData("ERROR: fatal", StdErrSeverity.Level.Error)]
    [InlineData("Traceback (most recent call last):", StdErrSeverity.Level.Error)]
    [InlineData("ValueError: missing key", StdErrSeverity.Level.Error)]
    [InlineData("System.Net.Http.HttpRequestException: timeout", StdErrSeverity.Level.Error)]
    public void StdErrSeverity_ClassifiesLineCorrectly(string line, StdErrSeverity.Level expected)
    {
        Assert.Equal(expected, StdErrSeverity.Classify(line));
    }

    [Fact]
    public void StdErrSeverity_EmptyLineIsInformation()
    {
        Assert.Equal(StdErrSeverity.Level.Information, StdErrSeverity.Classify(""));
        Assert.Equal(StdErrSeverity.Level.Information, StdErrSeverity.Classify(null));
    }

    [Fact]
    public void ProcessEnvRedactor_SafeLines_StripsAnythingContainingKeyOrToken()
    {
        var env = new Dictionary<string, string>
        {
            ["PATH"] = "C:\\Windows",
            ["MINIMAX_API_KEY"] = "sk-cp-test-secret-value",
            ["OPENAILIKED_API_KEY"] = "sk-cp-another-secret",
            ["AUTHORIZATION"] = "Bearer sk-cp-bearer-secret",
            ["GITHUB_TOKEN"] = "ghp_secret",
            ["OPENAILIKED_MODEL"] = "MiniMax-M3",
            ["OPENAILIKED_BASE_URL"] = "https://api.minimax.io/v1",
            ["HF_ENDPOINT"] = "https://hf-mirror.com"
        };

        var lines = ProcessEnvRedactor.SafeLines(env).ToList();

        Assert.Contains(lines, l => l.StartsWith("PATH="));
        Assert.Contains(lines, l => l.StartsWith("OPENAILIKED_MODEL="));
        Assert.Contains(lines, l => l.StartsWith("OPENAILIKED_BASE_URL="));
        Assert.Contains(lines, l => l.StartsWith("HF_ENDPOINT="));

        Assert.DoesNotContain(lines, l => l.Contains("sk-cp-test-secret-value"));
        Assert.DoesNotContain(lines, l => l.Contains("sk-cp-another-secret"));
        Assert.DoesNotContain(lines, l => l.Contains("sk-cp-bearer-secret"));
        Assert.DoesNotContain(lines, l => l.Contains("ghp_secret"));

        Assert.DoesNotContain(lines, l => l.Contains("MINIMAX_API_KEY"));
        Assert.DoesNotContain(lines, l => l.Contains("OPENAILIKED_API_KEY"));
        Assert.DoesNotContain(lines, l => l.Contains("AUTHORIZATION"));
        Assert.DoesNotContain(lines, l => l.Contains("GITHUB_TOKEN"));
    }

    [Fact]
    public void ProcessEnvRedactor_IsSensitive_DetectsAllKnownSensitiveSubstrings()
    {
        Assert.True(ProcessEnvRedactor.IsSensitive("OPENAILIKED_API_KEY"));
        Assert.True(ProcessEnvRedactor.IsSensitive("MINIMAX_API_KEY"));
        Assert.True(ProcessEnvRedactor.IsSensitive("AUTHORIZATION"));
        Assert.True(ProcessEnvRedactor.IsSensitive("HTTP_PROXY_TOKEN"));
        Assert.True(ProcessEnvRedactor.IsSensitive("DB_PASSWORD"));
        Assert.True(ProcessEnvRedactor.IsSensitive("GITLAB_SECRET"));

        Assert.False(ProcessEnvRedactor.IsSensitive("PATH"));
        Assert.False(ProcessEnvRedactor.IsSensitive("OPENAILIKED_MODEL"));
        Assert.False(ProcessEnvRedactor.IsSensitive("OPENAILIKED_BASE_URL"));
        Assert.False(ProcessEnvRedactor.IsSensitive("HF_ENDPOINT"));
        Assert.False(ProcessEnvRedactor.IsSensitive("TEMP"));
    }

    [Fact]
    public void CpuTracker_ReportsDeltaBetweenSuccessiveValues()
    {
        var tracker = new CpuTracker();
        Assert.Equal(TimeSpan.FromSeconds(10),
            tracker.UpdateAndDelta(TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(5),
            tracker.UpdateAndDelta(TimeSpan.FromSeconds(15)));
        Assert.Equal(TimeSpan.FromSeconds(0),
            tracker.UpdateAndDelta(TimeSpan.FromSeconds(15)));
    }
}

public class FakeProcessMetrics : IProcessMetrics
{
    public int Pid { get; set; } = 18984;
    public bool HasExited { get; set; }
    public TimeSpan TotalProcessorTime { get; set; } = TimeSpan.FromSeconds(220.20);
    public long WorkingSet64 { get; set; } = 1_546_703_872;   // ~1476 MB
    public long PeakWorkingSet64 { get; set; } = 1_663_451_392;  // ~1588 MB
}

public class TestSinkLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Sink { get; } = new();

    public ILogger CreateLogger(string categoryName) => new TestSinkLogger(Sink);
    public void Dispose() { }
}

internal sealed class TestSinkLogger : ILogger
{
    private readonly ConcurrentQueue<string> _sink;

    public TestSinkLogger(ConcurrentQueue<string> sink)
    {
        _sink = sink;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _sink.Enqueue($"{logLevel}:{formatter(state, exception)}");
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
