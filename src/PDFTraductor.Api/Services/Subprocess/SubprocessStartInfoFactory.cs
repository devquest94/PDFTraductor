using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Services.PhysicalPageSlicing;

namespace PDFTraductor.Api.Services.Subprocess;

/// <summary>
/// Single source of truth for the way PDFTraductor talks to a pdf2zh
/// subprocess. Both <see cref="PdfMathTranslateEngine"/> in production and
/// the benchmark harness instantiate the same
/// <see cref="System.Diagnostics.ProcessStartInfo"/> via this factory so
/// the two paths never drift apart in flags, environment propagation or
/// argument ordering.
/// </summary>
public interface ISubprocessStartInfoFactory
{
    /// <summary>
    /// Builds a fully-configured <see cref="System.Diagnostics.ProcessStartInfo"/>
    /// for the pdf2zh executable, with <see cref="ProcessStartInfo.ArgumentList"/>
    /// populated, environment variables populated and
    /// <see cref="ProcessStartInfo.WorkingDirectory"/> set to the executable's
    /// directory so the portable PyStand distribution can resolve
    /// <c>runtime/</c>, <c>site-packages/</c> and offline assets.
    /// </summary>
    System.Diagnostics.ProcessStartInfo Build(
        string executablePath,
        IReadOnlyList<string> arguments,
        Func<string, string?>? environmentReader = null);
}

public sealed class SubprocessStartInfoFactory : ISubprocessStartInfoFactory
{
    private readonly PdfTranslationOptions _options;
    private readonly MiniMaxOptions _miniMaxOptions;
    private readonly ISensitiveValueProvider _secrets;

    public SubprocessStartInfoFactory(
        IOptions<PdfTranslationOptions> options,
        IOptions<MiniMaxOptions> miniMaxOptions,
        ISensitiveValueProvider secrets)
    {
        _options = options.Value;
        _miniMaxOptions = miniMaxOptions.Value;
        _secrets = secrets;
    }

    public System.Diagnostics.ProcessStartInfo Build(
        string executablePath,
        IReadOnlyList<string> arguments,
        Func<string, string?>? environmentReader = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path is required.", nameof(executablePath));
        }
        if (arguments is null)
        {
            throw new ArgumentNullException(nameof(arguments));
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? "."
        };

        foreach (var a in arguments)
        {
            startInfo.ArgumentList.Add(a);
        }

        var envReader = environmentReader ?? DefaultEnvReader;
        foreach (var kv in PdfMathTranslateEngine.BuildSubprocessEnvironment(
            _secrets, _miniMaxOptions, envReader))
        {
            startInfo.Environment[kv.Key] = kv.Value;
        }

        return startInfo;
    }

    private static string? DefaultEnvReader(string key) => Environment.GetEnvironmentVariable(key);
}
