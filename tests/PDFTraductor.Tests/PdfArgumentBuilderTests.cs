using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class PdfArgumentBuilderTests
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
    public void BuildIncludesMandatoryFlags()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "data/jobs/abcd/in.pdf",
            OutputDirectory = "data/jobs/abcd/out",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Threads = 4,
            Service = "openailiked",
            PromptPath = "tools/prompts/translation-prompt.txt"
        };

        var args = sut.BuildArguments(fields);

        Assert.Contains("-li", args);
        Assert.Contains("en", args);
        Assert.Contains("-lo", args);
        Assert.Contains("es", args);
        Assert.Contains("-s", args);
        Assert.Contains("openailiked", args);
        Assert.Contains("-o", args);
        Assert.Contains("data/jobs/abcd/out", args);
        Assert.Contains("--prompt", args);
        Assert.Contains("tools/prompts/translation-prompt.txt", args);
        Assert.Contains("-t", args);
        Assert.Contains("4", args);
        Assert.DoesNotContain("-p", args);
    }

    [Fact]
    public void BuildIncludesPagesFlagWhenProvided()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            Pages = "1-3,5",
            PromptPath = "p.txt"
        };

        var args = sut.BuildArguments(fields);

        var pIndex = IndexOf(args, "-p");
        Assert.True(pIndex >= 0, "Expected -p flag.");
        Assert.Equal("1-3,5", args[pIndex + 1]);
    }

    [Theory]
    [InlineData("1-3,5")]
    [InlineData("1,3,7-10")]
    [InlineData("42")]
    public void AcceptsValidPageExpressions(string pages)
    {
        var sut = new PdfArgumentBuilder();
        var args = sut.BuildArguments(new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            Pages = pages,
            PromptPath = "p.txt"
        });

        Assert.Equal(pages, args[IndexOf(args, "-p") + 1]);
    }

    [Fact]
    public void DoesNotEscapeSpacesBySettingArgumentListSafely()
    {
        var sut = new PdfArgumentBuilder();
        var fields = new TranslationRequestFields
        {
            InputPath = @"data\jobs with spaces\in.pdf",
            OutputDirectory = @"data\jobs with spaces\out",
            PromptPath = "prompt.txt"
        };

        var args = sut.BuildArguments(fields);

        Assert.Equal(@"data\jobs with spaces\in.pdf", args[0]);
        Assert.Equal(@"data\jobs with spaces\out", args[8]);
    }

    [Fact]
    public void ThrowsOnMissingInputPath()
    {
        var sut = new PdfArgumentBuilder();
        Assert.Throws<ArgumentException>(() => sut.BuildArguments(new TranslationRequestFields
        {
            OutputDirectory = "out",
            PromptPath = "p.txt"
        }));
    }

    [Fact]
    public void ThrowsOnMissingPromptPath()
    {
        var sut = new PdfArgumentBuilder();
        Assert.Throws<ArgumentException>(() => sut.BuildArguments(new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = ""
        }));
    }

    [Fact]
    public void DoesNotLogTheKey()
    {
        var sut = new PdfArgumentBuilder();
        var logged = sut.ComposeCommandLine(new[]
        {
            "in.pdf",
            "-li",
            "en",
            "-lo",
            "es",
            "-s",
            "openailiked"
        });
        Assert.DoesNotContain("sk-cp", logged);
        Assert.Contains("-li", logged);
    }
}
