namespace PDFTraductor.Api.Services;

public interface IFileNameSanitizer
{
    (string StoredFileName, string DownloadFileName) Sanitize(string? userProvidedFileName);
}

public sealed class FileNameSanitizer : IFileNameSanitizer
{
    private static readonly HashSet<char> InvalidFileNameChars = new(Path.GetInvalidFileNameChars())
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    };

    public (string StoredFileName, string DownloadFileName) Sanitize(string? userProvidedFileName)
    {
        var download = SanitizeDownloadName(userProvidedFileName);
        var stored = $"{Guid.NewGuid():N}.pdf";
        return (stored, download);
    }

    private static string SanitizeDownloadName(string? userProvidedFileName)
    {
        var fallback = "document";
        if (string.IsNullOrWhiteSpace(userProvidedFileName))
        {
            return fallback + ".pdf";
        }

        var name = Path.GetFileName(userProvidedFileName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback + ".pdf";
        }

        var baseName = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            return fallback + ".pdf";
        }

        var cleaned = new string(baseName.Where(c => !InvalidFileNameChars.Contains(c) && !char.IsControl(c)).ToArray())
            .Trim();

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback + ".pdf";
        }

        if (cleaned.Length > 100)
        {
            cleaned = cleaned[..100].TrimEnd('.', ' ');
        }

        return cleaned + ".pdf";
    }
}
