using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class Pdf2ZhExecutableResolverTests : IDisposable
{
    private readonly string _contentRoot;
    private readonly string _repoRoot;
    private readonly string _pathDir;
    private readonly FakeHostEnvironment _environment;

    public Pdf2ZhExecutableResolverTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), "pdftrad_repo_" + Guid.NewGuid().ToString("N"));
        _contentRoot = Path.Combine(_repoRoot, "src", "PDFTraductor.Api");
        _pathDir = Path.Combine(Path.GetTempPath(), "pdftrad_path_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_contentRoot);
        Directory.CreateDirectory(_repoRoot);
        Directory.CreateDirectory(_pathDir);
        _environment = new FakeHostEnvironment { ContentRootPath = _contentRoot };
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoRoot))
        {
            Directory.Delete(_repoRoot, recursive: true);
        }
        if (Directory.Exists(_pathDir))
        {
            Directory.Delete(_pathDir, recursive: true);
        }
    }

    private IPdf2ZhExecutableResolver Build(
        string configured,
        Dictionary<string, string>? envVars = null)
    {
        var options = Options.Create(new PdfTranslationOptions
        {
            Pdf2ZhExecutable = configured
        });
        return new Pdf2ZhExecutableResolver(
            options,
            _environment,
            varName => envVars != null && envVars.TryGetValue(varName, out var value) ? value : null);
    }

    [Fact]
    public void ReturnsFound_WhenConfiguredAbsolutePathExists()
    {
        var exe = Path.Combine(_pathDir, "pdf2zh.exe");
        File.WriteAllText(exe, "fake");

        var resolver = Build(exe);
        var result = resolver.Resolve();

        Assert.True(result.Found);
        Assert.Equal(exe, result.ResolvedPath);
    }

    [Fact]
    public void ResolvesConfiguredRelativePath_AgainstRepositoryRoot_WhenExecutableLivesOutsideContentRoot()
    {
        var buildDir = Path.Combine(_repoRoot, "tools", "pdf2zh", "build");
        Directory.CreateDirectory(buildDir);
        var exe = Path.Combine(buildDir, "pdf2zh.exe");
        File.WriteAllText(exe, "fake");

        File.WriteAllText(Path.Combine(_repoRoot, "PDFTraductor.slnx"), "<solution></solution>");

        var resolver = Build("tools/pdf2zh/build/pdf2zh.exe");
        var result = resolver.Resolve();

        Assert.True(result.Found);
        Assert.Equal(exe, result.ResolvedPath);
        Assert.Equal(_repoRoot, result.RepositoryRoot);
        Assert.Contains("repository root", result.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolvesConfiguredRelativePath_AgainstContentRoot_WhenRepositoryRootCannotBeFound()
    {
        var toolsDir = Path.Combine(_contentRoot, "tools", "pdf2zh", "build");
        Directory.CreateDirectory(toolsDir);
        var exe = Path.Combine(toolsDir, "pdf2zh.exe");
        File.WriteAllText(exe, "fake");

        var resolver = Build("tools/pdf2zh/build/pdf2zh.exe");
        var result = resolver.Resolve();

        Assert.True(result.Found);
        Assert.Equal(exe, result.ResolvedPath);
        Assert.Contains("ContentRoot", result.Explanation);
    }

    [Fact]
    public void FallsBackToPathLookup_WhenRelativePathDoesNotExist_AndBinaryExistsInPath()
    {
        var exeInPath = Path.Combine(_pathDir, "pdf2zh.exe");
        File.WriteAllText(exeInPath, "fake");

        var envVars = new Dictionary<string, string> { ["PATH"] = _pathDir };
        var resolver = Build("nonexistent/build/pdf2zh.exe", envVars);

        var result = resolver.Resolve();

        Assert.True(result.Found);
        Assert.Equal(exeInPath, result.ResolvedPath);
        Assert.Contains("PATH", result.Explanation);
    }

    [Fact]
    public void ReturnsNotFound_WhenConfiguredAbsolutePathIsMissing()
    {
        var missing = Path.Combine(_pathDir, "missing.exe");
        var resolver = Build(missing);

        var result = resolver.Resolve();

        Assert.False(result.Found);
        Assert.Null(result.ResolvedPath);
        Assert.Equal(missing, result.ConfiguredPath);
        Assert.Contains("does not exist", result.Explanation);
    }

    [Fact]
    public void ReturnsNotFound_WhenNothingExists_Anywhere()
    {
        var resolver = Build("totally/missing/build/pdf2zh.exe",
            new Dictionary<string, string> { ["PATH"] = _pathDir });

        var result = resolver.Resolve();

        Assert.False(result.Found);
        Assert.Null(result.ResolvedPath);
        Assert.NotEmpty(result.Explanation);
    }

    [Fact]
    public void ReturnsNotFound_WhenConfiguredIsEmpty()
    {
        var options = Options.Create(new PdfTranslationOptions { Pdf2ZhExecutable = "" });
        var resolver = new Pdf2ZhExecutableResolver(options, _environment);

        var result = resolver.Resolve();

        Assert.False(result.Found);
        Assert.Contains("not configured", result.Explanation);
    }

    [Fact]
    public void ConfiguredExeExtension_IsRespected_NoAutoAppend()
    {
        var withExe = Path.Combine(_pathDir, "pdf2zh.exe");
        File.WriteAllText(withExe, "fake");

        var envVars = new Dictionary<string, string> { ["PATH"] = _pathDir };
        var resolver = Build("pdf2zh.exe", envVars);

        var result = resolver.Resolve();

        Assert.True(result.Found);
        Assert.Equal(withExe, result.ResolvedPath);
    }

    [Fact]
    public void AppSettings_DefaultsExecutableToWindowsRelativePathInsideBuild()
    {
        var options = Options.Create(new PdfTranslationOptions());
        Assert.Equal("tools/pdf2zh/build/pdf2zh.exe", options.Value.Pdf2ZhExecutable);
    }

    [Fact]
    public void DiscoverRepositoryRoot_FindsSlnxMarker_ByAscendingFromContentRoot()
    {
        File.WriteAllText(Path.Combine(_repoRoot, "PDFTraductor.slnx"), "<solution></solution>");
        File.WriteAllText(Path.Combine(_repoRoot, "README.md"), "# test");

        var discovered = Pdf2ZhExecutableResolver.DiscoverRepositoryRoot(_contentRoot);

        Assert.Equal(_repoRoot, discovered);
    }

    [Fact]
    public void DiscoverRepositoryRoot_FallsBackToGitMarker_WhenSlnxIsMissing()
    {
        Directory.CreateDirectory(Path.Combine(_repoRoot, ".git"));

        var discovered = Pdf2ZhExecutableResolver.DiscoverRepositoryRoot(_contentRoot);

        Assert.Equal(_repoRoot, discovered);
    }

    [Fact]
    public void DiscoverRepositoryRoot_ReturnsNull_WhenNoMarkerFound()
    {
        var standalone = Path.Combine(Path.GetTempPath(), "pdftrad_isolated_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(standalone);
        try
        {
            var discovered = Pdf2ZhExecutableResolver.DiscoverRepositoryRoot(standalone);
            Assert.Null(discovered);
        }
        finally
        {
            Directory.Delete(standalone, recursive: true);
        }
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "PDFTraductor.Api";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider
        {
            get => new NullFileProvider();
            set { }
        }
    }
}
