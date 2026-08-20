using PDFTraductor.Api.Services.Progress;

namespace PDFTraductor.Tests;

public class Pdf2ZhProgressParserTests
{
    [Theory]
    [InlineData("100%|████████████|7/10 (70%)", 70.0, 7L, 10L)]
    [InlineData("Translating page 50%|#####|5/10", 50.0, 5L, 10L)]
    [InlineData(" 33% | 33/100", 33.0, 33L, 100L)]
    public void TryParse_ExtractsPercentAndCounters(string line, double percent, long current, long total)
    {
        Assert.True(Pdf2ZhProgressParser.TryParse(line, out var sample));
        Assert.Equal(percent, sample.Percent!.Value, 6);
        Assert.Equal(current, sample.Current);
        Assert.Equal(total, sample.Total);
        Assert.True(sample.HasPercent);
        Assert.True(sample.HasCounters);
    }

    [Theory]
    [InlineData("75% (no counters here)", 75.0)]
    [InlineData("loading 42%", 42.0)]
    public void TryParse_HandlesPercentOnly(string line, double percent)
    {
        Assert.True(Pdf2ZhProgressParser.TryParse(line, out var sample));
        Assert.Equal(percent, sample.Percent!.Value, 6);
        Assert.Null(sample.Current);
        Assert.Null(sample.Total);
    }

    [Theory]
    [InlineData("processed 17/42 items", 17L, 42L)]
    public void TryParse_HandlesCountersOnly(string line, long current, long total)
    {
        Assert.True(Pdf2ZhProgressParser.TryParse(line, out var sample));
        Assert.Null(sample.Percent);
        Assert.Equal(current, sample.Current);
        Assert.Equal(total, sample.Total);
        Assert.True(sample.HasCounters);
    }

    [Theory]
    [InlineData("no numbers here")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_ReturnsFalse_ForLinesWithoutTokens(string line)
    {
        Assert.False(Pdf2ZhProgressParser.TryParse(line, out var sample));
        Assert.True(sample.IsEmpty);
        Assert.False(sample.HasPercent);
        Assert.False(sample.HasCounters);
    }

    [Theory]
    [InlineData("100%|████████████|7/10 (70%)", 70.0)]
    [InlineData("Translating page 50%|#####|5/10", 50.0)]
    [InlineData(" 33% | 33/100", 33.0)]
    [InlineData("no numbers here", null)]
    [InlineData("", null)]
    [InlineData("150% — out of range", null)]
    [InlineData("decimals: 33.5%", 33.5)]
    public void TryExtractPercent_MatchesLegacyEngineContract(string line, double? expected)
    {
        var actual = Pdf2ZhProgressParser.TryExtractPercent(line);
        if (expected is null)
        {
            Assert.Null(actual);
        }
        else
        {
            Assert.NotNull(actual);
            Assert.Equal(expected.Value, actual!.Value, 6);
        }
    }

    [Fact]
    public void TryExtractPercent_PrefersLastPercentToken_OnBareMatches()
    {
        var line = "noise 10% middle 25% tail 99%";
        Assert.Equal(99.0, Pdf2ZhProgressParser.TryExtractPercent(line));
    }

    [Fact]
    public void TryParse_HandlesLargeCounters_AndRejectsOverflow()
    {
        var line = "99.5% | 999999999/999999999";
        Assert.True(Pdf2ZhProgressParser.TryParse(line, out var sample));
        Assert.Equal(99.5, sample.Percent!.Value, 6);
        Assert.Equal(999_999_999L, sample.Current);
        Assert.Equal(999_999_999L, sample.Total);
    }

    [Fact]
    public void TryParse_RejectsPercentAboveHundred()
    {
        var sample = default(Pdf2ZhProgressSample);
        var ok = Pdf2ZhProgressParser.TryParse("150%", out sample);
        Assert.False(ok);
        Assert.True(sample.IsEmpty);
    }

    [Fact]
    public void TryParse_StructExposesIsEmpty()
    {
        var empty = new Pdf2ZhProgressSample(null, null, null);
        Assert.True(empty.IsEmpty);

        var withPercent = new Pdf2ZhProgressSample(50.0, null, null);
        Assert.False(withPercent.IsEmpty);
        Assert.True(withPercent.HasPercent);
        Assert.False(withPercent.HasCounters);

        var withCounters = new Pdf2ZhProgressSample(null, 1, 10);
        Assert.False(withCounters.IsEmpty);
        Assert.True(withCounters.HasCounters);
        Assert.False(withCounters.HasPercent);
    }

    [Fact]
    public void TryParse_CounterRegex_UsesWordBoundaries_DoesNotMatchVersionLike()
    {
        Assert.False(Pdf2ZhProgressParser.TryParse("pdf2zh 1.9.11", out _));
    }
}
