using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;

namespace PDFTraductor.Api.Services;

public interface IPdf2ZhExecutableResolver
{
    Pdf2ZhResolution Resolve();
    Pdf2ZhResolution Resolve(string configuredPath);
}

public sealed class Pdf2ZhResolution
{
    private Pdf2ZhResolution(bool found, string? resolvedPath, string configuredPath, string searched, string explanation, string? repositoryRoot)
    {
        Found = found;
        ResolvedPath = resolvedPath;
        ConfiguredPath = configuredPath;
        Searched = searched;
        Explanation = explanation;
        RepositoryRoot = repositoryRoot;
    }

    public bool Found { get; }
    public string? ResolvedPath { get; }
    public string ConfiguredPath { get; }
    public string Searched { get; }
    public string Explanation { get; }
    public string? RepositoryRoot { get; }

    public static Pdf2ZhResolution NotFound(string configuredPath, string searched, string explanation, string? repositoryRoot)
        => new(false, null, configuredPath, searched, explanation, repositoryRoot);

    public static Pdf2ZhResolution Ok(string resolvedPath, string configuredPath, string searched, string explanation, string? repositoryRoot)
        => new(true, resolvedPath, configuredPath, searched, explanation, repositoryRoot);
}

public sealed class Pdf2ZhExecutableResolver : IPdf2ZhExecutableResolver
{
    private readonly PdfTranslationOptions _options;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly Func<string, string?>? _environmentReader;
    private readonly bool _isWindows;
    private readonly object _repoRootLock = new();
    private string? _cachedRepositoryRoot;

    public Pdf2ZhExecutableResolver(
        IOptions<PdfTranslationOptions> options,
        IHostEnvironment hostEnvironment,
        Func<string, string?>? environmentReader = null)
    {
        _options = options.Value;
        _hostEnvironment = hostEnvironment;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _isWindows = OperatingSystem.IsWindows();
    }

    public Pdf2ZhResolution Resolve() => Resolve(_options.Pdf2ZhExecutable ?? string.Empty);

    public Pdf2ZhResolution Resolve(string configuredPath)
    {
        var configured = configuredPath ?? string.Empty;
        var repositoryRoot = GetOrDiscoverRepositoryRoot();

        if (string.IsNullOrWhiteSpace(configured))
        {
            return Pdf2ZhResolution.NotFound(configured, string.Empty,
                "PdfTranslation.Pdf2ZhExecutable is not configured.", repositoryRoot);
        }

        if (File.Exists(configured))
        {
            var absolute = Path.GetFullPath(configured);
            return Pdf2ZhResolution.Ok(absolute, configured, configured,
                $"Exact configured path resolved to '{absolute}'.", repositoryRoot);
        }

        if (Path.IsPathRooted(configured))
        {
            return Pdf2ZhResolution.NotFound(configured, configured,
                $"Configured rooted path '{configured}' does not exist.", repositoryRoot);
        }

        var contentRootCandidate = Path.Combine(_hostEnvironment.ContentRootPath, configured);
        if (File.Exists(contentRootCandidate))
        {
            var absolute = Path.GetFullPath(contentRootCandidate);
            return Pdf2ZhResolution.Ok(absolute, configured, contentRootCandidate,
                $"Relative path resolved against ContentRoot '{_hostEnvironment.ContentRootPath}'.", repositoryRoot);
        }

        if (!string.IsNullOrEmpty(repositoryRoot))
        {
            var repoCandidate = Path.Combine(repositoryRoot, configured);
            if (File.Exists(repoCandidate))
            {
                var absolute = Path.GetFullPath(repoCandidate);
                return Pdf2ZhResolution.Ok(absolute, configured, repoCandidate,
                    $"Relative path resolved against repository root '{repositoryRoot}'.", repositoryRoot);
            }
        }

        var fileName = Path.GetFileName(configured);
        if (string.IsNullOrEmpty(fileName))
        {
            return Pdf2ZhResolution.NotFound(configured, configured,
                $"Configured value '{configured}' has no file name component.", repositoryRoot);
        }

        var pathVar = _environmentReader!("PATH") ?? string.Empty;
        var candidates = new List<string>();
        foreach (var p in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var direct = Path.Combine(p, fileName);
                if (File.Exists(direct))
                {
                    var absolute = Path.GetFullPath(direct);
                    return Pdf2ZhResolution.Ok(absolute, configured, direct,
                        $"Resolved from PATH entry '{p}'.", repositoryRoot);
                }

                if (_isWindows && !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var withExe = Path.Combine(p, fileName + ".exe");
                    if (File.Exists(withExe))
                    {
                        var absolute = Path.GetFullPath(withExe);
                        return Pdf2ZhResolution.Ok(absolute, configured, withExe,
                            $"Resolved from PATH entry '{p}' (auto-appended .exe extension).", repositoryRoot);
                    }
                }

                candidates.Add(direct);
            }
            catch
            {
            }
        }

        return Pdf2ZhResolution.NotFound(configured, string.Join(", ", candidates),
            $"Configured '{configured}' not found at exact path, under ContentRoot, under the repository root, or anywhere in PATH.",
            repositoryRoot);
    }

    private string? GetOrDiscoverRepositoryRoot()
    {
        if (_cachedRepositoryRoot is not null)
        {
            return string.IsNullOrEmpty(_cachedRepositoryRoot) ? null : _cachedRepositoryRoot;
        }

        lock (_repoRootLock)
        {
            if (_cachedRepositoryRoot is not null)
            {
                return string.IsNullOrEmpty(_cachedRepositoryRoot) ? null : _cachedRepositoryRoot;
            }

            var discovered = DiscoverRepositoryRoot(_hostEnvironment.ContentRootPath);
            _cachedRepositoryRoot = discovered ?? string.Empty;
            return discovered;
        }
    }

    internal static string? DiscoverRepositoryRoot(string startDirectory)
        => RepositoryRootLocator.Discover(startDirectory);
}
