using Microsoft.Extensions.Configuration;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Preservation;

namespace PDFTraductor.Tests;

public class VCharProfileTests
{
    private static string BuildVCharArgument(VCharProfile profile)
    {
        var sut = new PdfArgumentBuilder(new VCharProfileFactory());
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions { VCharProfile = profile }
        };

        var args = sut.BuildArguments(fields);
        var index = args.ToList().IndexOf("-c");
        Assert.True(index >= 0, "Expected a -c flag on the pdf2zh command line.");
        return args[index + 1];
    }

    [Fact]
    public void DefaultUnicodeBlock_Covers_U2019_ByCodePointArithmetic()
    {
        const char rightSingleQuote = '\u2019';

        Assert.True(rightSingleQuote >= '\u0080');
        Assert.True(rightSingleQuote <= '\ufaff');
        Assert.Contains(VCharProfileFactory.CurrentUnicodeBlockPattern,
            TechnicalContentPreservationOptions.DefaultCharacterPatterns());
    }

    [Fact]
    public void CurrentVCharRegex_MatchesU2019()
    {
        var pattern = BuildVCharArgument(VCharProfile.Current);

        Assert.Matches(pattern, "\u2019");
        Assert.Matches(pattern, "don\u2019t");
    }

    [Fact]
    public void ApostropheFriendlyRegex_DoesNotMatchU2019_DoesMatchU00B0()
    {
        var pattern = BuildVCharArgument(VCharProfile.ApostropheFriendly);

        Assert.DoesNotMatch(pattern, "\u2019");
        Assert.Matches(pattern, "\u00b0");
    }

    [Fact]
    public void ApostropheFriendlyRegex_DoesNotMatchU2018()
    {
        var pattern = BuildVCharArgument(VCharProfile.ApostropheFriendly);

        Assert.DoesNotMatch(pattern, "\u2018");
        Assert.DoesNotMatch(pattern, "\u201a");
        Assert.DoesNotMatch(pattern, "\u201b");
        Assert.Matches(pattern, "\u2017");
        Assert.Matches(pattern, "\u201c");
        Assert.Matches(pattern, "\u201d");
    }

    [Theory]
    [InlineData("\u03c0")]
    [InlineData("\u2264")]
    [InlineData("\u2265")]
    [InlineData("\u2192")]
    [InlineData("\u2211")]
    [InlineData("\u221a")]
    public void FormulaCharacters_RemainProtected(string formulaCharacter)
    {
        var current = BuildVCharArgument(VCharProfile.Current);
        var apostropheFriendly = BuildVCharArgument(VCharProfile.ApostropheFriendly);

        Assert.Matches(current, formulaCharacter);
        Assert.Matches(apostropheFriendly, formulaCharacter);
    }

    [Fact]
    public void TechnicalRegex_IsNotDuplicatedAcrossComponents()
    {
        var sut = new PdfArgumentBuilder(new VCharProfileFactory());
        var fields = new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = new TechnicalContentPreservationOptions
            {
                VCharProfile = VCharProfile.ApostropheFriendly
            }
        };

        var args = sut.BuildArguments(fields);

        Assert.Equal(1, args.Count(a => a == "-c"));
        Assert.Equal(1, args.Count(a => a == "-f"));

        var cValue = args[args.ToList().IndexOf("-c") + 1];
        Assert.DoesNotContain(VCharProfileFactory.CurrentUnicodeBlockPattern, cValue);
        Assert.Contains(VCharProfileFactory.ApostropheFriendlyUnicodeBlockPattern, cValue);

        var alternatives = cValue.Split('|');
        Assert.Equal(alternatives.Length, alternatives.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void VCharProfile_ApostropheFriendly_IsOffByDefault()
    {
        var options = new TechnicalContentPreservationOptions();

        Assert.Equal(VCharProfile.Current, options.VCharProfile);

        var pattern = BuildVCharArgument(options.VCharProfile);
        Assert.Contains(VCharProfileFactory.CurrentUnicodeBlockPattern, pattern);
        Assert.DoesNotContain(VCharProfileFactory.ApostropheFriendlyUnicodeBlockPattern, pattern);
        Assert.Matches(pattern, "\u2019");
    }

    [Fact]
    public void VCharProfile_ApostropheFriendly_RoundTripsThroughConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TechnicalContentPreservation:VCharProfile"] = "ApostropheFriendly"
            })
            .Build();

        var options = config
            .GetSection(TechnicalContentPreservationOptions.SectionName)
            .Get<TechnicalContentPreservationOptions>()!;

        Assert.Equal(VCharProfile.ApostropheFriendly, options.VCharProfile);

        var sut = new PdfArgumentBuilder(new VCharProfileFactory());
        var args = sut.BuildArguments(new TranslationRequestFields
        {
            InputPath = "in.pdf",
            OutputDirectory = "out",
            PromptPath = "p.txt",
            Preservation = options
        });

        var cValue = args[args.ToList().IndexOf("-c") + 1];
        Assert.DoesNotMatch(cValue, "\u2019");
        Assert.Matches(cValue, "\u00b0");
    }

    [Fact]
    public void Factory_LeavesNonUnicodeBlockPatternsUntouched()
    {
        var factory = new VCharProfileFactory();
        var basePatterns = TechnicalContentPreservationOptions.DefaultCharacterPatterns();

        var current = factory.Create(VCharProfile.Current, basePatterns);
        var friendly = factory.Create(VCharProfile.ApostropheFriendly, basePatterns);

        Assert.Equal(basePatterns, current.CharacterPatterns);
        Assert.Equal(basePatterns.Count, friendly.CharacterPatterns.Count);

        foreach (var pattern in basePatterns.Where(p => p != VCharProfileFactory.CurrentUnicodeBlockPattern))
        {
            Assert.Contains(pattern, friendly.CharacterPatterns);
        }

        Assert.DoesNotContain(VCharProfileFactory.CurrentUnicodeBlockPattern, friendly.CharacterPatterns);
        Assert.Contains(VCharProfileFactory.ApostropheFriendlyUnicodeBlockPattern, friendly.CharacterPatterns);
        Assert.Equal(
            new[] { '\u2018', '\u2019', '\u201a', '\u201b' },
            VCharProfileFactory.ApostropheFriendlyExcludedCharacters);
    }

    [Fact]
    public void Factory_ReturnsEmptySet_WhenNoBasePatterns()
    {
        var factory = new VCharProfileFactory();

        Assert.Empty(factory.Create(VCharProfile.Current, null).CharacterPatterns);
        Assert.Empty(factory.Create(VCharProfile.ApostropheFriendly, Array.Empty<string>()).CharacterPatterns);
    }
}
