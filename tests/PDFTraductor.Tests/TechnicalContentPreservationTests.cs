using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class TechnicalContentPreservationTests
{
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

    [Fact]
    public void Defaults_AreEnabled_TechnicalOn_FormulasOn()
    {
        var options = new TechnicalContentPreservationOptions();

        Assert.True(options.Enabled);
        Assert.True(options.PreserveTechnicalContent);
        Assert.True(options.PreserveFormulas);
        Assert.NotEmpty(options.PreservedTechnicalFontPatterns);
        Assert.NotEmpty(options.PreservedFormulaFontPatterns);
        Assert.NotEmpty(options.PreservedCharacterPatterns);
    }

    [Fact]
    public void Defaults_DoNotIncludeItalicAsAWayToDetectCode()
    {
        var options = new TechnicalContentPreservationOptions();

        Assert.DoesNotContain(options.PreservedTechnicalFontPatterns,
            p => p.Contains("Ital", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(options.PreservedFormulaFontPatterns,
            p => p.Contains("Ital", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(".*Consolas.*")]
    [InlineData(".*Mono.*")]
    [InlineData(".*Courier.*")]
    [InlineData(".*Cascadia.*")]
    public void Defaults_IncludeCoreMonospaceFamilyPatterns(string expected)
    {
        var options = new TechnicalContentPreservationOptions();
        Assert.Contains(expected, options.PreservedTechnicalFontPatterns);
    }

    [Fact]
    public void FormulaDefaults_AreScopedSeparately_AndDoNotIncludeItalic()
    {
        var options = new TechnicalContentPreservationOptions();

        Assert.Contains(options.PreservedFormulaFontPatterns, p => p == "CM[^R]");
        Assert.Contains(options.PreservedFormulaFontPatterns, p => p == "TeX-");
        Assert.Contains(options.PreservedFormulaFontPatterns, p => p == ".*Math.*");
        Assert.DoesNotContain(options.PreservedFormulaFontPatterns,
            p => p.Contains("Consolas", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(options.PreservedFormulaFontPatterns,
            p => p.Contains("Ital", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Builder_DoesNotEmitFlags_WhenDisabled()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions { Enabled = false }
        };

        var args = sut.BuildArguments(fields);

        Assert.DoesNotContain("-f", args);
        Assert.DoesNotContain("-c", args);
    }

    [Fact]
    public void Builder_DoesNotEmitFontFlag_WhenTechnicalContentDisabled_AndFormulasOff()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = false,
                PreserveFormulas = false
            }
        };

        var args = sut.BuildArguments(fields);

        Assert.DoesNotContain("-f", args);
        Assert.DoesNotContain("-c", args);
    }

    [Fact]
    public void Builder_DoesNotEmitFormulaPatterns_WhenPreserveFormulasFalse()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = false,
                PreservedTechnicalFontPatterns = new List<string> { ".*Consolas.*", ".*Mono.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]", "TeX-" }
            }
        };

        var args = sut.BuildArguments(fields);

        var fIndex = IndexOf(args, "-f");
        Assert.True(fIndex >= 0, "Expected a -f flag with the technical patterns.");
        Assert.Equal(".*Consolas.*|.*Mono.*", args[fIndex + 1]);
        Assert.DoesNotContain("CM[^R]", args);
        Assert.DoesNotContain("TeX-", args);
        Assert.DoesNotContain("-c", args);
    }

    [Fact]
    public void Builder_DoesNotEmitTechnicalPatterns_WhenPreserveTechnicalContentFalse()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = false,
                PreserveFormulas = true,
                PreservedTechnicalFontPatterns = new List<string> { ".*Consolas.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" }
            }
        };

        var args = sut.BuildArguments(fields);

        var fIndex = IndexOf(args, "-f");
        Assert.True(fIndex >= 0, "Expected a -f flag with the formula patterns.");
        Assert.Equal("CM[^R]", args[fIndex + 1]);
        Assert.DoesNotContain("Consolas", args);
        var cIndex = IndexOf(args, "-c");
        Assert.True(cIndex >= 0, "Expected a -c flag because PreserveFormulas is on.");
    }

    [Fact]
    public void Builder_CombinesTechnicalAndFormulaPatterns_WhenBothEnabled()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = true,
                PreservedTechnicalFontPatterns = new List<string> { ".*Consolas.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" }
            }
        };

        var args = sut.BuildArguments(fields);

        var fIndex = IndexOf(args, "-f");
        Assert.True(fIndex >= 0);
        Assert.Equal(".*Consolas.*|CM[^R]", args[fIndex + 1]);
    }

    [Fact]
    public void Builder_SkipsEmptyPatterns()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = true,
                PreservedTechnicalFontPatterns = new List<string> { ".*Consolas.*", "", "  ", null!, ".*Mono.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" },
                PreservedCharacterPatterns = new List<string>()
            }
        };

        var args = sut.BuildArguments(fields);

        var fIndex = IndexOf(args, "-f");
        Assert.True(fIndex >= 0);
        Assert.Equal(".*Consolas.*|.*Mono.*|CM[^R]", args[fIndex + 1]);
    }

    [Fact]
    public void Builder_CombinedPatternIsSingleArgument_NotConcatenatedAcrossArgs()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = true,
                PreservedTechnicalFontPatterns = new List<string> { ".*Consolas.*", ".*Mono.*" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" }
            }
        };

        var args = sut.BuildArguments(fields);

        Assert.Equal(1, args.Count(a => a == "-f"));
        Assert.Equal(1, args.Count(a => a == "-c"));

        var fIndex = IndexOf(args, "-f");
        Assert.True(args[fIndex + 1].StartsWith(".*Consolas.*|.*Mono.*"),
            $"Combined -f pattern should start with the OR of all patterns; got: {args[fIndex + 1]}");
    }

    [Fact]
    public void Builder_PatternsArePassedThroughArgumentList_NoShellInterpolation()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                Enabled = true,
                PreserveTechnicalContent = true,
                PreserveFormulas = false,
                PreservedTechnicalFontPatterns = new List<string> { @".*\$Strange.*", "(CM[^R]|.*Mono.*)" },
                PreservedFormulaFontPatterns = new List<string> { "CM[^R]" }
            }
        };

        var args = sut.BuildArguments(fields);

        var fIndex = IndexOf(args, "-f");
        Assert.True(fIndex >= 0);
        var combined = args[fIndex + 1];

        Assert.Contains(@".*\$Strange.*", combined);
        Assert.Contains("(CM[^R]|.*Mono.*)", combined);
        Assert.DoesNotContain(" ", combined);
    }

    [Fact]
    public void PromptFile_ContainsExplicitPreservationRules_AndRequiredPlaceholders()
    {
        var promptPath = ResolvePromptPath();
        Assert.True(File.Exists(promptPath), $"Prompt not found at '{promptPath}'.");

        var content = File.ReadAllText(promptPath);

        Assert.Contains("${lang_in}", content);
        Assert.Contains("${lang_out}", content);
        Assert.Contains("${text}", content);

        Assert.DoesNotContain("${lang_in1}", content);
        Assert.DoesNotContain("${input}", content);

        Assert.Contains("source code", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("identifier", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("regex", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("URL", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stack trace", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("comment", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("string literal", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configuration", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PromptFile_DoesNotInventVariables_BeyondKnownPdf2ZhPlaceholders()
    {
        var promptPath = ResolvePromptPath();
        Assert.True(File.Exists(promptPath), $"Prompt not found at '{promptPath}'.");

        var content = File.ReadAllText(promptPath);
        var allowed = new[] { "${lang_in}", "${lang_out}", "${text}" };
        var matches = System.Text.RegularExpressions.Regex.Matches(
            content,
            @"\$\{[A-Za-z_]+\}",
            System.Text.RegularExpressions.RegexOptions.None);
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            Assert.Contains(m.Value, allowed);
        }
    }

    [Fact]
    public void AppSettings_Binds_TechnicalContentPreservation_SectionCorrectly()
    {
        var path = ResolveAppSettingsPath();
        Assert.True(File.Exists(path), $"appsettings.json not found at '{path}'.");

        using var stream = File.OpenRead(path);
        using var doc = System.Text.Json.JsonDocument.Parse(stream);

        Assert.True(doc.RootElement.TryGetProperty("TechnicalContentPreservation", out var tcp));
        Assert.True(tcp.GetProperty("Enabled").GetBoolean());
        Assert.True(tcp.GetProperty("PreserveTechnicalContent").GetBoolean());
        Assert.True(tcp.GetProperty("PreserveFormulas").GetBoolean());

        // Pattern lists are intentionally NOT in appsettings.json anymore.
        // Default values live in TechnicalContentPreservationOptions and the
        // builder now deduplicates via CombinePatterns(), so we no longer ship
        // a second copy of the same list (which previously caused the IConfig
        // binder to APPEND rather than REPLACE, producing the doubled -f
        // patterns reported by the user). We assert the keys are absent.
        var patternKeys = new[] {
            "PreservedTechnicalFontPatterns",
            "PreservedFormulaFontPatterns",
            "PreservedCharacterPatterns"
        };
        foreach (var key in patternKeys)
        {
            Assert.False(tcp.TryGetProperty(key, out _),
                $"Key '{key}' should NOT be in appsettings.json: the property defaults in " +
                "TechnicalContentPreservationOptions are the single source of truth.");
        }

        var legacyKeys = new[] {
            "PreserveCodeBlocks", "PreserveConsoleOutput", "PreserveLogs",
            "PreserveStackTraces", "PreserveConfiguration", "PreserveInlineTechnicalIdentifiers",
            "PreservedFontPatterns"
        };
        foreach (var key in legacyKeys)
        {
            Assert.False(tcp.TryGetProperty(key, out _),
                $"Legacy key '{key}' should have been removed from appsettings.json.");
        }
    }

    private static string ResolvePromptPath()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "tools", "prompts", "translation-prompt.txt");
        if (File.Exists(direct))
        {
            return direct;
        }
        var srcRelative = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "prompts", "translation-prompt.txt");
        var resolved = Path.GetFullPath(srcRelative);
        if (File.Exists(resolved))
        {
            return resolved;
        }
        return direct;
    }

    private static string ResolveAppSettingsPath()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(direct))
        {
            return direct;
        }
        var srcRelative = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "PDFTraductor.Api", "appsettings.json");
        var resolved = Path.GetFullPath(srcRelative);
        return resolved;
    }
}
