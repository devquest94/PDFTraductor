using System.Text;
using System.Text.RegularExpressions;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class PromptComposerTests : IDisposable
{
    private readonly string _root;

    public PromptComposerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_prompt_composer_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string WriteBasePrompt(string content)
    {
        var path = Path.Combine(_root, "base.txt");
        File.WriteAllText(path, content);
        return path;
    }

    private string WriteGlossary(string content)
    {
        var path = Path.Combine(_root, "glossary.txt");
        File.WriteAllText(path, content);
        return path;
    }

    private string OutputPath(Guid jobId)
        => Path.Combine(_root, "jobs", jobId.ToString("N"), "work", "generated-prompt.txt");

    private const string ValidBasePrompt =
        "You are translating technical prose.\n" +
        "Source language: ${lang_in}\n" +
        "Target language: ${lang_out}\n" +
        "Source Text:\n" +
        "${text}\n" +
        "Translated Text:";

    [Fact]
    public async Task Prompt_ContainsRequiredPdf2ZhPlaceholders()
    {
        var repoRoot = Path.Combine(Path.GetTempPath(), "pdftrad_translation_prompt_test_" + Guid.NewGuid().ToString("N"));
        var promptsDir = Path.Combine(repoRoot, "tools", "prompts");
        Directory.CreateDirectory(promptsDir);

        try
        {
            var sourcePath = Path.Combine(repoRoot, "tools", "prompts", "translation-prompt.txt");
            File.Copy(
                Path.Combine(RepositoryRootPath(), "tools", "prompts", "translation-prompt.txt"),
                sourcePath);

            var content = await File.ReadAllTextAsync(sourcePath);

            Assert.Contains("${lang_in}", content);
            Assert.Contains("${lang_out}", content);
            Assert.Contains("${text}", content);
        }
        finally
        {
            try { Directory.Delete(repoRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Prompt_DoesNotContainUnknownPlaceholders()
    {
        var repoRoot = Path.Combine(Path.GetTempPath(), "pdftrad_translation_prompt_unknown_" + Guid.NewGuid().ToString("N"));
        var promptsDir = Path.Combine(repoRoot, "tools", "prompts");
        Directory.CreateDirectory(promptsDir);

        try
        {
            var sourcePath = Path.Combine(repoRoot, "tools", "prompts", "translation-prompt.txt");
            File.Copy(
                Path.Combine(RepositoryRootPath(), "tools", "prompts", "translation-prompt.txt"),
                sourcePath);

            var content = await File.ReadAllTextAsync(sourcePath);
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "lang_in", "lang_out", "text" };

            var matches = Regex.Matches(content, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}");
            foreach (Match m in matches)
            {
                var name = m.Groups[1].Value;
                Assert.True(allowed.Contains(name),
                    $"Translation prompt contains unknown placeholder '${{{name}}}' that would reach pdf2zh.");
            }
        }
        finally
        {
            try { Directory.Delete(repoRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PromptComposer_PreservesRequiredPlaceholders()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.net\nblazor\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var result = await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var composed = await File.ReadAllTextAsync(outputPath);
        Assert.Contains("${lang_in}", composed);
        Assert.Contains("${lang_out}", composed);
        Assert.Contains("${text}", composed);
        Assert.False(string.IsNullOrEmpty(result.BasePromptSha256));
        Assert.False(string.IsNullOrEmpty(result.GlossarySha256));
        Assert.False(string.IsNullOrEmpty(result.ComposedPromptSha256));
    }

    [Fact]
    public async Task PromptComposer_InsertsGlossaryBeforeSourceText()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.net\nblazor\n");
        var outputPath = OutputPath(Guid.NewGuid());

        await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var composed = await File.ReadAllTextAsync(outputPath);
        var protectedIdx = composed.IndexOf("PROTECTED TERMS", StringComparison.Ordinal);
        var sourceIdx = composed.IndexOf("Source Text:", StringComparison.Ordinal);
        var textIdx = composed.IndexOf("${text}", StringComparison.Ordinal);

        Assert.True(protectedIdx >= 0, "Composed prompt must contain a 'PROTECTED TERMS' section.");
        Assert.True(sourceIdx >= 0, "Composed prompt must contain the base 'Source Text:' header.");
        Assert.True(textIdx >= 0, "Composed prompt must contain ${text} placeholder.");
        Assert.True(protectedIdx < sourceIdx, "PROTECTED TERMS must appear before the base Source Text: marker.");
        Assert.True(sourceIdx < textIdx, "Source Text: must appear before ${text}.");
    }

    [Fact]
    public async Task PromptComposer_DoesNotModifyBasePrompt()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.net\nblazor\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var baseHashBefore = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(await File.ReadAllTextAsync(basePath))));

        await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var baseHashAfter = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(await File.ReadAllTextAsync(basePath))));

        Assert.Equal(baseHashBefore, baseHashAfter);
        Assert.Contains("${text}", await File.ReadAllTextAsync(basePath));
    }

    [Fact]
    public async Task PromptComposer_HashIsDeterministic()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.net\nblazor\n");

        var jobId = Guid.NewGuid();
        var outputA = Path.Combine(_root, "jobs", jobId.ToString("N"), "work", "a.txt");
        var outputB = Path.Combine(_root, "jobs", jobId.ToString("N"), "work", "b.txt");

        var resultA = await composer.ComposeAsync(basePath, glossaryPath, outputA, CancellationToken.None);
        var resultB = await composer.ComposeAsync(basePath, glossaryPath, outputB, CancellationToken.None);

        Assert.Equal(resultA.BasePromptSha256, resultB.BasePromptSha256);
        Assert.Equal(resultA.GlossarySha256, resultB.GlossarySha256);
        Assert.Equal(resultA.ComposedPromptSha256, resultB.ComposedPromptSha256);
        Assert.Equal(resultA.PromptCharacters, resultB.PromptCharacters);
        Assert.Equal(resultA.PromptUtf8Bytes, resultB.PromptUtf8Bytes);
    }

    [Fact]
    public async Task PromptComposer_DoesNotExposeSecrets()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\nOPENAILIKED_API_KEY\nsk-cp-does-not-exist\nnormal term\n");
        var outputPath = OutputPath(Guid.NewGuid());

        await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var composed = await File.ReadAllTextAsync(outputPath);
        Assert.DoesNotContain("sk-cp-", composed, StringComparison.Ordinal);
        Assert.DoesNotContain("OPENAILIKED_API_KEY", composed, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer ", composed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptComposer_RejectsUnknownPdf2zhPlaceholder()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(
            "Translate ${lang_in} to ${lang_out}.\n" +
            "Source Text:\n" +
            "${text}\n" +
            "Translated Text:\n" +
            "Also use ${unknown_placeholder}.\n");
        var glossaryPath = WriteGlossary("c#\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<InvalidPromptException>(async () =>
            await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None));

        Assert.Contains("unknown_placeholder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptComposer_RejectsUnknownPdf2zhPlaceholder_ForUnknownName()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(
            "Translate ${lang_in} to ${lang_out}.\n" +
            "Source Text:\n${text}\nTranslated Text:\n" +
            "Mode: ${mode_variant}\n");
        var glossaryPath = WriteGlossary("c#\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<InvalidPromptException>(async () =>
            await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None));

        Assert.Contains("mode_variant", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptComposer_MissingBasePrompt_Throws()
    {
        var composer = new PromptComposer();
        var missingBase = Path.Combine(_root, "missing-base.txt");
        var glossaryPath = WriteGlossary("c#\n");
        var outputPath = OutputPath(Guid.NewGuid());

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await composer.ComposeAsync(missingBase, glossaryPath, outputPath, CancellationToken.None));
    }

    [Fact]
    public async Task PromptComposer_WritesOnlyAllowedUtf8()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.net\nblazor\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var result = await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var bytes = await File.ReadAllBytesAsync(outputPath);
        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var text = strict.GetString(bytes);

        Assert.True(result.PromptUtf8Bytes > 0);
        Assert.Equal(bytes.LongLength, result.PromptUtf8Bytes);
        Assert.Equal(text.Length, result.PromptCharacters);
        Assert.Equal(bytes.LongLength, strict.GetByteCount(text));
    }

    [Fact]
    public async Task PromptComposer_OutputSubfolder_DefinesWorkDir()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary("c#\n.blazor\n");
        var jobId = Guid.NewGuid();
        var outputPath = Path.Combine(_root, "jobs", jobId.ToString("N"), "work", "generated-prompt.txt");

        var result = await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(outputPath), Path.GetFullPath(result.OutputPath));
        Assert.True(Directory.Exists(Path.Combine(_root, "jobs", jobId.ToString("N"), "work")));
        Assert.True(File.Exists(outputPath));
    }

    [Fact]
    public async Task PromptComposer_GlossaryTermsAreLowercased_AndCaseInsensitive()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var glossaryPath = WriteGlossary(
            "# Section header (ignored)\n\n" +
            "C#\n" +
            ".NET\n" +
            "Blazor\n" +
            "  RAZOR  \n" +
            "blazor\n" +
            "\n");
        var outputPath = OutputPath(Guid.NewGuid());

        var result = await composer.ComposeAsync(basePath, glossaryPath, outputPath, CancellationToken.None);

        var composed = await File.ReadAllTextAsync(outputPath);
        Assert.Contains("- c#", composed);
        Assert.Contains("- .net", composed);
        Assert.Contains("- blazor", composed);
        Assert.Contains("- razor", composed);
        Assert.DoesNotContain("- C#", composed);
        Assert.DoesNotContain("- .NET", composed);
        Assert.DoesNotContain("- Blazor", composed);
        Assert.DoesNotContain("- RAZOR", composed);
        Assert.False(string.IsNullOrEmpty(result.GlossarySha256));
    }

    [Fact]
    public async Task PromptComposer_NoGlossary_FallsBackToBasePrompt()
    {
        var composer = new PromptComposer();
        var basePath = WriteBasePrompt(ValidBasePrompt);
        var missingGlossary = Path.Combine(_root, "does-not-exist.txt");
        var outputPath = OutputPath(Guid.NewGuid());

        var result = await composer.ComposeAsync(basePath, missingGlossary, outputPath, CancellationToken.None);

        var composed = await File.ReadAllTextAsync(outputPath);
        Assert.Contains("PROTECTED TERMS", composed);
        Assert.Contains("(no glossary file was provided", composed);
        Assert.True(result.PromptUtf8Bytes > ValidBasePrompt.Length);
        Assert.Equal(string.Empty, result.GlossarySha256);
    }

    private static string RepositoryRootPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PDFTraductor.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root.");
    }
}
