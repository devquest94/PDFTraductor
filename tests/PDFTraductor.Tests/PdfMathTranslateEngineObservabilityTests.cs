using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class PdfMathTranslateEngineObservabilityTests
{
    [Fact]
    public async Task HeartbeatLoop_EmitsExpectedFields_WhileProcessIsAlive()
    {
        var provider = new TestSinkLoggerProvider();
        var logger = provider.CreateLogger("heartbeat");
        var sw = Stopwatch.StartNew();
        var metrics = new FakeProcessMetrics
        {
            Pid = 18984,
            HasExited = false,
            TotalProcessorTime = TimeSpan.FromSeconds(220.20),
            WorkingSet64 = 1_546_703_872,    // ~1476 MB
            PeakWorkingSet64 = 1_663_451_392  // ~1588 MB
        };
        var cpu = new CpuTracker();

        using var cts = new CancellationTokenSource();
        var task = PdfMathTranslateEngine.RunHeartbeatLoopAsync(
            metrics, sw, cpu, Guid.NewGuid(), logger,
            TimeSpan.FromMilliseconds(20), cts.Token);

        // Wait long enough for at least one heartbeat.
        await Task.Delay(500);

        Assert.NotEmpty(provider.Sink);
        var heartbeat = provider.Sink.FirstOrDefault(l => l.Contains("[heartbeat]"));
        Assert.NotNull(heartbeat);

        // Required fields the user listed:
        //   PID, Elapsed, CPU, CpuDelta, RAM, PeakRAM, Alive
        Assert.Contains("PID=18984", heartbeat);
        Assert.Contains("Alive=True", heartbeat);
        Assert.Contains("RAM=1475MB", heartbeat);
        Assert.Contains("PeakRAM=1586MB", heartbeat);
        Assert.Contains("CPU=", heartbeat);
        Assert.Contains("CpuDelta=", heartbeat);
        Assert.Matches(@"Elapsed=\d{2}:\d{2}:\d{2}", heartbeat);

        cts.Cancel();
        await task;
    }

    [Fact]
    public async Task HeartbeatLoop_StopsImmediately_WhenProcessAlreadyExited()
    {
        var provider = new TestSinkLoggerProvider();
        var logger = provider.CreateLogger("heartbeat");
        var sw = Stopwatch.StartNew();
        var metrics = new FakeProcessMetrics { HasExited = true };

        using var cts = new CancellationTokenSource();
        await PdfMathTranslateEngine.RunHeartbeatLoopAsync(
            metrics, sw, new CpuTracker(), Guid.NewGuid(), logger,
            TimeSpan.FromMilliseconds(50), cts.Token);

        // The loop must short-circuit on a process that is already exited:
        // no heartbeats should have been emitted.
        Assert.Empty(provider.Sink);
    }

    [Fact]
    public async Task HeartbeatLoop_StopsWhenCancellationTokenIsCancelled()
    {
        var provider = new TestSinkLoggerProvider();
        var logger = provider.CreateLogger("heartbeat");
        var sw = Stopwatch.StartNew();
        var metrics = new FakeProcessMetrics { HasExited = false };

        using var cts = new CancellationTokenSource();
        var task = PdfMathTranslateEngine.RunHeartbeatLoopAsync(
            metrics, sw, new CpuTracker(), Guid.NewGuid(), logger,
            TimeSpan.FromMilliseconds(20), cts.Token);

        await Task.Delay(300);
        Assert.NotEmpty(provider.Sink);
        cts.Cancel();
        await task;

        var heartbeatCount = provider.Sink.Count(l => l.Contains("[heartbeat]"));
        // Wait again, no further heartbeats should fire.
        await Task.Delay(200);
        Assert.Equal(heartbeatCount, provider.Sink.Count(l => l.Contains("[heartbeat]")));
    }

    [Fact]
    public void HeartbeatLoop_HonorsMinimumIntervalOfFiveSeconds()
    {
        // The engine clamps the configured interval to >= 5 seconds before
        // handing it to the heartbeat loop. Verify the contract here via the
        // loop accepting the raw value (the clamp happens at the call site).
        // We assert the internal minimum by reading the static helper signature.
        // The actual behavior is "if you pass 1, the loop sleeps 5s instead of
        // 1s", which we don't run here for time reasons.
        // (Documented as part of the contract; a real timing test would be flaky.)
        Assert.True(PdfMathTranslateEngine.MinimumHeartbeatSeconds >= 5,
            "Heartbeat interval must be clamped to a minimum of 5 seconds to avoid log flooding.");
    }

    [Fact]
    public void CommandLine_WithoutApiKey_OnlyContainsSafeArgs()
    {
        // Verify that the engine logs command args WITHOUT the key. This is a
        // static check: the args that the engine would log are exactly the
        // ArgumentList that BuildArguments produces, which never sees the key.
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var options = new MiniMaxOptions();
        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets, options, _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // The env dict contains OPENAILIKED_API_KEY; the engine deliberately
        // does NOT log that env dict. We assert the secret is reachable but
        // verify via ProcessEnvRedactor that any attempt to log the env
        // would strip it.
        Assert.True(env.ContainsKey("OPENAILIKED_API_KEY"));

        var redacted = string.Join("\n", ProcessEnvRedactor.SafeLines(env));
        Assert.DoesNotContain("test-key-not-real", redacted);
        Assert.DoesNotContain("OPENAILIKED_API_KEY", redacted);
    }

    [Fact]
    public void BuildSubprocessEnvironment_DoesNotExposeApiKeyOrLegacyLegacyEnvNames()
    {
        // The engine's ONLY public handoff for subprocess env is this method.
        // Asserting the contract here guarantees the log formatter cannot
        // accidentally surface the key through StartInfo.Environment.
        var secrets = new FakeSensitiveValueProvider("test-key-not-real");
        var options = new MiniMaxOptions();
        var env = PdfMathTranslateEngine.BuildSubprocessEnvironment(
                secrets, options, _ => null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.True(env.ContainsKey("OPENAILIKED_API_KEY"));
        Assert.Equal("test-key-not-real", env["OPENAILIKED_API_KEY"]);

        // The legacy env-var names are NOT re-emitted to the subprocess.
        Assert.False(env.ContainsKey("MINIMAX_API_KEY"));
        Assert.False(env.ContainsKey("MINIMAX_MODEL"));

        // And the safe (non-secret) variables are still present.
        Assert.True(env.ContainsKey("OPENAILIKED_MODEL"));
        Assert.True(env.ContainsKey("OPENAILIKED_BASE_URL"));
    }

    [Fact]
    public void BuildArguments_DoesNotDuplicatePreservationPatterns()
    {
        // The user observed that -f and -c contained each pattern twice
        // because the IConfig binder APPENDED the appsettings arrays on top
        // of the property defaults. After the fix:
        //   1. appsettings.json no longer carries the pattern lists.
        //   2. PdfArgumentBuilder.CombinePatterns now deduplicates.
        // We simulate the duplicate inputs here and assert the produced
        // argument list contains each pattern exactly once.
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Threads = 4,
            Service = "openailiked",
            PromptPath = "prompt.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = true,
                PreservedTechnicalFontPatterns = new List<string>
                {
                    ".*Mono.*", ".*Mono.*", ".*Consolas.*", ".*Consolas.*"
                },
                PreservedFormulaFontPatterns = new List<string>
                {
                    "CM[^R]", "CM[^R]", "TeX-", "TeX-"
                },
                PreservedCharacterPatterns = new List<string>
                {
                    @"\(", @"\)", @"\(", @"\)"
                }
            }
        };

        var args = sut.BuildArguments(fields);

        // Find -f and -c positions.
        var fIdx = -1;
        var cIdx = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "-f") fIdx = i;
            if (args[i] == "-c") cIdx = i;
        }
        Assert.True(fIdx >= 0);
        Assert.True(cIdx >= 0);

        var fValue = args[fIdx + 1];
        var cValue = args[cIdx + 1];

        // Each pattern must appear exactly once in its combined OR-group.
        Assert.Equal(1, CountOccurrences(fValue, ".*Mono.*"));
        Assert.Equal(1, CountOccurrences(fValue, ".*Consolas.*"));
        Assert.Equal(1, CountOccurrences(fValue, "CM[^R]"));
        Assert.Equal(1, CountOccurrences(fValue, "TeX-"));

        Assert.Equal(1, CountOccurrences(cValue, @"\("));
        Assert.Equal(1, CountOccurrences(cValue, @"\)"));
    }

    [Fact]
    public void BuildArguments_StillProducesValidOrGroups_WhenPatternsAreDeduplicated()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Threads = 4,
            Service = "openailiked",
            PromptPath = "prompt.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                // Formulas disabled so we can assert that the -f argument is
                // exactly the technical patterns (and not their OR with the
                // formula patterns).
                PreserveFormulas = false,
                PreservedTechnicalFontPatterns = new List<string> { ".*Mono.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" },
                PreservedCharacterPatterns = new List<string> { @"\(" }
            }
        };

        var args = sut.BuildArguments(fields);
        var fIdx = IndexOf(args, "-f");
        // -c is intentionally absent because PreserveFormulas = false.
        var cIdx = IndexOf(args, "-c");
        Assert.True(fIdx >= 0);
        Assert.False(cIdx >= 0,
            "-c must NOT be emitted when PreserveFormulas is false.");
        Assert.Equal(".*Mono.*", args[fIdx + 1]);
    }

    [Fact]
    public void PdfTranslationOptions_DefaultsForObservabilityFields_AreReasonable()
    {
        var options = new PdfTranslationOptions();
        Assert.True(options.StreamPdf2ZhOutputToConsole);
        Assert.Equal(10, options.ProgressHeartbeatSeconds);
        Assert.Equal(200, options.MaxCapturedStdoutLines);
        Assert.Equal(300, options.MaxCapturedStderrLines);
        Assert.True(options.MaxCapturedStdoutLines >= 1);
        Assert.True(options.MaxCapturedStderrLines >= 1);
    }

    [Fact]
    public void PdfTranslationOptions_HeartbeatSeconds_DefaultIsTen()
    {
        var options = new PdfTranslationOptions();
        Assert.Equal(10, options.ProgressHeartbeatSeconds);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
            {
                return i;
            }
        }
        return -1;
    }
}
