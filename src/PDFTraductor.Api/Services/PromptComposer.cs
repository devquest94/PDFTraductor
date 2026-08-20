using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PDFTraductor.Api.Services;

public sealed record PromptCompositionResult(
    string BasePath,
    string GlossaryPath,
    string OutputPath,
    string BasePromptSha256,
    string GlossarySha256,
    string ComposedPromptSha256,
    long PromptCharacters,
    long PromptUtf8Bytes);

public sealed class InvalidPromptException : Exception
{
    public InvalidPromptException(string message) : base(message)
    {
    }

    public InvalidPromptException(string message, Exception inner) : base(message, inner)
    {
    }
}

public interface IPromptComposer
{
    Task<PromptCompositionResult> ComposeAsync(
        string basePromptPath,
        string glossaryPath,
        string outputPath,
        CancellationToken cancellationToken);
}

public sealed class PromptComposer : IPromptComposer
{
    private static readonly Regex PlaceholderRegex = new(
        @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
        RegexOptions.Compiled);

    private static readonly Regex SecretPattern = new(
        @"(?i)(\bsk-[A-Za-z0-9_\-]{4,}|\bauthorization\b|\bapikey\b|\bapi_key\b|\bbearer\s+[A-Za-z0-9._\-]+|(_api_key|_secret|_token|_password)\b|^[A-Z][A-Z0-9_]{2,}=[^\s]+)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedPlaceholders = new(StringComparer.Ordinal)
    {
        "lang_in",
        "lang_out",
        "text"
    };

    private const string ProtectedTermsHeader = "PROTECTED TERMS (do not translate; preserve verbatim):";
    private const string GlossaryMissingMarker = "(no glossary file was provided; the prompt is unchanged from the base template.)";

    public async Task<PromptCompositionResult> ComposeAsync(
        string basePromptPath,
        string glossaryPath,
        string outputPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(basePromptPath))
        {
            throw new ArgumentException("Base prompt path is required.", nameof(basePromptPath));
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        if (!File.Exists(basePromptPath))
        {
            throw new FileNotFoundException($"Base prompt file not found at '{basePromptPath}'.", basePromptPath);
        }

        var baseText = await File.ReadAllTextAsync(basePromptPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        ValidateBasePrompt(baseText);

        var baseSha = ComputeSha256(baseText);

        var hasGlossary = !string.IsNullOrWhiteSpace(glossaryPath) && File.Exists(glossaryPath);
        string? glossaryText = null;
        string? glossarySha = null;
        if (hasGlossary)
        {
            glossaryText = await File.ReadAllTextAsync(glossaryPath!, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            glossarySha = ComputeSha256(glossaryText!);
        }

        var composed = ComposeText(baseText, hasGlossary, glossaryText);
        ValidateComposedPrompt(composed);

        var outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var composedBytes = Encoding.UTF8.GetBytes(composed);
        await File.WriteAllBytesAsync(outputPath, composedBytes, cancellationToken).ConfigureAwait(false);

        var composedSha = ComputeSha256Bytes(composedBytes);

        var result = new PromptCompositionResult(
            BasePath: Path.GetFullPath(basePromptPath),
            GlossaryPath: hasGlossary ? Path.GetFullPath(glossaryPath!) : string.Empty,
            OutputPath: Path.GetFullPath(outputPath),
            BasePromptSha256: baseSha,
            GlossarySha256: glossarySha ?? string.Empty,
            ComposedPromptSha256: composedSha,
            PromptCharacters: composed.Length,
            PromptUtf8Bytes: composedBytes.LongLength);

        return result;
    }

    private static string ComposeText(string baseText, bool hasGlossary, string? glossaryText)
    {
        var sb = new StringBuilder(capacity: baseText.Length + 512);
        sb.Append(ProtectedTermsHeader);
        sb.Append('\n');

        if (!hasGlossary || string.IsNullOrEmpty(glossaryText))
        {
            sb.Append(GlossaryMissingMarker);
            sb.Append('\n');
        }
        else
        {
            var terms = ParseGlossary(glossaryText);
            if (terms.Count == 0)
            {
                sb.Append(GlossaryMissingMarker);
                sb.Append('\n');
            }
            else
            {
                foreach (var term in terms)
                {
                    sb.Append("- ").Append(term).Append('\n');
                }
            }
        }

        sb.Append('\n');
        sb.Append(baseText);
        return sb.ToString();
    }

    private static List<string> ParseGlossary(string glossaryText)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        using var reader = new StringReader(glossaryText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (trimmed.StartsWith('#'))
            {
                continue;
            }
            if (SecretPattern.IsMatch(trimmed))
            {
                continue;
            }
            var lower = trimmed.ToLowerInvariant();
            if (seen.Add(lower))
            {
                ordered.Add(lower);
            }
        }
        return ordered;
    }

    private static void ValidateBasePrompt(string baseText)
    {
        foreach (var required in AllowedPlaceholders)
        {
            var token = $"${{{required}}}";
            if (!baseText.Contains(token, StringComparison.Ordinal))
            {
                throw new InvalidPromptException(
                    $"Base prompt is missing required placeholder '{token}'.");
            }
        }

        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PlaceholderRegex.Matches(baseText))
        {
            if (m.Groups.Count > 1 && m.Groups[1].Success)
            {
                found.Add(m.Groups[1].Value);
            }
        }

        foreach (var name in found)
        {
            if (!AllowedPlaceholders.Contains(name))
            {
                throw new InvalidPromptException(
                    $"Base prompt contains unknown placeholder '${{{name}}}' which would be forwarded to pdf2zh.");
            }
        }
    }

    private static void ValidateComposedPrompt(string composed)
    {
        foreach (Match m in PlaceholderRegex.Matches(composed))
        {
            if (m.Groups.Count > 1 && m.Groups[1].Success)
            {
                var name = m.Groups[1].Value;
                if (!AllowedPlaceholders.Contains(name))
                {
                    throw new InvalidPromptException(
                        $"Composed prompt contains unknown placeholder '${{{name}}}' which would be forwarded to pdf2zh.");
                }
            }
        }
    }

    private static string ComputeSha256(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return ComputeSha256Bytes(bytes);
    }

    private static string ComputeSha256Bytes(byte[] bytes)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(bytes);
        return Convert.ToHexString(hash);
    }
}
