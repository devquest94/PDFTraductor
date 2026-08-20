namespace PDFTraductor.Api.Services;

public interface IPromptPathResolver
{
    /// <summary>
    /// Resolves the configured translation-prompt path to an absolute path that
    /// exists on disk. Throws <see cref="FileNotFoundException"/> with a clear
    /// message when the file is missing or unreachable.
    /// </summary>
    /// <param name="configuredPath">
    /// The raw value of <c>PdfTranslation:PromptPath</c>. May be absolute or
    /// relative to the repository root or to <paramref name="contentRootPath"/>.
    /// </param>
    /// <param name="contentRootPath">
    /// The ASP.NET Core ContentRoot path (typically <c>src/PDFTraductor.Api</c>),
    /// used as a fallback when the repository root cannot be discovered.
    /// </param>
    string Resolve(string configuredPath, string contentRootPath);
}

public sealed class PromptPathResolver : IPromptPathResolver
{
    /// <summary>
    /// Resolution order:
    ///   1. Absolute path: use as-is when it exists.
    ///   2. Relative path: try <c>&lt;RepositoryRoot&gt; / &lt;configured&gt;</c>.
    ///   3. Fallback: try <c>&lt;ContentRoot&gt; / &lt;configured&gt;</c>.
    ///   4. Otherwise throw FileNotFoundException with a message that mentions
    ///      the configured path, the repository root (or "&lt;not found&gt;") and
    ///      the content root, so the operator can see exactly where the lookup
    ///      walked.
    /// </summary>
    public string Resolve(string configuredPath, string contentRootPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new FileNotFoundException(
                "PdfTranslation:PromptPath is empty.");
        }

        if (Path.IsPathRooted(configuredPath))
        {
            if (File.Exists(configuredPath))
            {
                return configuredPath;
            }

            throw new FileNotFoundException(
                $"Translation prompt file not found at absolute path '{configuredPath}'.");
        }

        var repoRoot = RepositoryRootLocator.Discover(contentRootPath);
        if (!string.IsNullOrEmpty(repoRoot))
        {
            var candidate = Path.Combine(repoRoot, configuredPath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (!string.IsNullOrEmpty(contentRootPath))
        {
            var candidate = Path.Combine(contentRootPath, configuredPath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"Translation prompt file not found at configured path '{configuredPath}'. " +
            $"Searched under repository root '{repoRoot ?? "<not found>"}' and under ContentRoot '{contentRootPath}'.");
    }
}
