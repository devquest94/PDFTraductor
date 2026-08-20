namespace PDFTraductor.Api.Services;

/// <summary>
/// Locates the workspace repository root by walking upward from a starting
/// directory and looking for a project marker (<c>PDFTraductor.slnx</c>,
/// <c>PDFTraductor.sln</c>, or the <c>.git</c> directory).
/// </summary>
/// <remarks>
/// Shared between <see cref="Pdf2ZhExecutableResolver"/> and the prompt-path
/// resolver so that both follow the exact same discovery strategy without
/// embedding duplicate copies of the marker list.
/// </remarks>
internal static class RepositoryRootLocator
{
    public static readonly string[] Markers = { "PDFTraductor.slnx", "PDFTraductor.sln", ".git" };

    /// <summary>
    /// Walks upward from <paramref name="startDirectory"/> looking for a
    /// directory containing one of the configured repository markers. Returns
    /// the absolute path of the first match, or <c>null</c> if nothing is found.
    /// </summary>
    public static string? Discover(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        try
        {
            var dir = new DirectoryInfo(startDirectory);
            while (dir is not null)
            {
                foreach (var marker in Markers)
                {
                    var candidate = Path.Combine(dir.FullName, marker);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        return dir.FullName;
                    }
                }

                dir = dir.Parent;
            }
        }
        catch
        {
            // Permission errors while walking up: stop searching and return null.
        }

        return null;
    }
}
