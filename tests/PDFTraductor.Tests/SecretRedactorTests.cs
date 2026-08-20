using PDFTraductor.Api.Logging;

namespace PDFTraductor.Tests;

public class SecretRedactorTests
{
    private readonly SecretRedactor _sut = new();

    [Theory]
    [InlineData("MINIMAX_API_KEY=sk-cp-AbCdEf1234567890")]
    [InlineData("OPENAILIKED_API_KEY=sk-cp-XXXX")]
    [InlineData("Bearer sk-cp-AbcDefGhiJklMnoPqrStuVwxYz0123456789")]
    [InlineData("Authorization: Bearer sk-cp-AbcDefGhiJklMnoPqrStuVwxYz0123456789")]
    public void RedactsKnownSensitiveTokens(string input)
    {
        var result = _sut.Redact(input);
        Assert.NotEqual(input, result);
        Assert.Contains("[REDACTED]", result);
        var withoutRedacted = result.Replace("[REDACTED]", "");
        Assert.DoesNotContain("sk-cp-", withoutRedacted);
        Assert.DoesNotContain("Bearer abc123XYZ", withoutRedacted);
    }

    [Fact]
    public void PreservesNonSensitiveText()
    {
        var result = _sut.Redact("Just a log message without secrets.");
        Assert.Equal("Just a log message without secrets.", result);
    }

    [Fact]
    public void RedactsBearerHeader()
    {
        var input = "Authorization: Bearer abc123XYZ";
        var result = _sut.Redact(input);
        Assert.DoesNotContain("abc123XYZ", result);
    }
}
