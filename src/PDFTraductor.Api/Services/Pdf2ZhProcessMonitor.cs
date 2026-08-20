using System.Collections;
using System.Diagnostics;
using System.Text;

namespace PDFTraductor.Api.Services;

/// <summary>
/// Small helpers used by <see cref="PdfMathTranslateEngine"/> to stream and
/// capture pdf2zh subprocess output in real time, classify stderr severity,
/// format elapsed time, and redact secrets from any process env that might
/// reach the logs. All members are internal so the dedicated observability
/// tests can exercise them directly without spawning a real process.
/// </summary>
internal static class ElapsedFormat
{
    public static string Format(TimeSpan elapsed)
    {
        var total = (long)elapsed.TotalSeconds;
        if (total < 0) total = 0;
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        return $"{h:D2}:{m:D2}:{s:D2}";
    }
}

internal sealed class BoundedLineBuffer
{
    private readonly int _maxLines;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();
    private int _lineCount;

    public BoundedLineBuffer(int maxLines)
    {
        if (maxLines < 1) maxLines = 1;
        _maxLines = maxLines;
    }

    public int LineCount
    {
        get { lock (_gate) return _lineCount; }
    }

    public void Append(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line);
            _lineCount++;
            while (_lines.Count > _maxLines)
            {
                _lines.Dequeue();
                _lineCount--;
            }
        }
    }

    public string SnapshotTail(int take)
    {
        if (take <= 0) return string.Empty;
        lock (_gate)
        {
            if (_lines.Count == 0) return string.Empty;
            var start = Math.Max(0, _lines.Count - take);
            var result = new StringBuilder();
            var i = 0;
            var first = true;
            foreach (var line in _lines)
            {
                if (i++ < start) continue;
                if (!first) result.AppendLine();
                first = false;
                result.Append(line);
            }
            return result.ToString();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            _lineCount = 0;
        }
    }
}

internal sealed class LastLineDedup
{
    private string? _lastLine;

    public bool ShouldEmit(string? line)
    {
        if (string.IsNullOrEmpty(line)) return false;
        if (string.Equals(_lastLine, line, StringComparison.Ordinal)) return false;
        _lastLine = line;
        return true;
    }

    public void Reset()
    {
        _lastLine = null;
    }
}

public static class StdErrSeverity
{
    public enum Level
    {
        Information,
        Warning,
        Error
    }

    public static Level Classify(string? line)
    {
        if (string.IsNullOrEmpty(line)) return Level.Information;

        // Token-by-token classification: any of these substrings is enough
        // to escalate to Error. The matches are case-insensitive because many
        // Python logging handlers emit "WARNING" / "WARN" interchangeably.
        if (ContainsAny(line, "Traceback", "Exception", "ERROR", "FATAL"))
            return Level.Error;

        if (ContainsAny(line, "WARNING", "WARN"))
            return Level.Warning;

        return Level.Information;
    }

    private static bool ContainsAny(string line, params string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (line.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

internal static class ProcessEnvRedactor
{
    private static readonly string[] SecretTokens =
    {
        "KEY", "TOKEN", "SECRET", "PASSWORD", "AUTH", "CREDENTIAL"
    };

    /// <summary>
    /// Returns a safe-to-log textual snapshot of an environment dictionary.
    /// Any variable whose name contains one of <see cref="SecretTokens"/>
    /// (case-insensitive) is omitted.
    /// </summary>
    public static IEnumerable<string> SafeLines(IDictionary env)
    {
        if (env is null) yield break;

        var keys = new List<string>(env.Count);
        foreach (string k in env.Keys) keys.Add(k);
        keys.Sort(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (IsSensitive(key)) continue;
            var value = env[key]?.ToString();
            if (string.IsNullOrEmpty(value)) continue;
            yield return $"{key}={value}";
        }
    }

    /// <summary>
    /// Returns true when a variable name is sensitive (likely to carry a
    /// secret). The comparison is case-insensitive and uses substring match
    /// (e.g. <c>OPENAILIKED_API_KEY</c>, <c>OPENAILIKED_TOKEN</c>).
    /// </summary>
    public static bool IsSensitive(string keyName)
    {
        foreach (var token in SecretTokens)
        {
            if (keyName.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

internal sealed class CpuTracker
{
    private TimeSpan _lastCpu;

    public TimeSpan UpdateAndDelta(TimeSpan current)
    {
        var delta = current - _lastCpu;
        _lastCpu = current;
        return delta;
    }

    public TimeSpan Last => _lastCpu;
}

internal interface IProcessMetrics
{
    int Pid { get; }
    bool HasExited { get; }
    TimeSpan TotalProcessorTime { get; }
    long WorkingSet64 { get; }
    long PeakWorkingSet64 { get; }
}

internal sealed class RealProcessMetrics : IProcessMetrics
{
    private readonly Process _p;

    public RealProcessMetrics(Process process)
    {
        _p = process;
    }

    public int Pid => SafeInt(() => _p.Id);
    public bool HasExited => SafeBool(() => _p.HasExited);
    public TimeSpan TotalProcessorTime => SafeTs(() => _p.TotalProcessorTime);
    public long WorkingSet64 => SafeLong(() => _p.WorkingSet64);
    public long PeakWorkingSet64 => SafeLong(() => _p.PeakWorkingSet64);

    private static int SafeInt(Func<int> read)
    {
        try { return read(); } catch { return -1; }
    }

    private static bool SafeBool(Func<bool> read)
    {
        try { return read(); } catch { return true; }
    }

    private static TimeSpan SafeTs(Func<TimeSpan> read)
    {
        try { return read(); } catch { return TimeSpan.Zero; }
    }

    private static long SafeLong(Func<long> read)
    {
        try { return read(); } catch { return 0L; }
    }
}
