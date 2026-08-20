using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;

namespace PDFTraductor.Tests;

public class ChunkingOptionsTests
{
    [Fact]
    public void Defaults_MatchSpec()
    {
        var opts = new ChunkingOptions();
        Assert.True(opts.Enabled);
        Assert.Equal(50, opts.ChunkSizePages);
        Assert.Equal(1, opts.MaxConcurrentChunks);
        Assert.True(opts.ResumeIncompleteJobs);
        Assert.Equal(2, opts.MaxChunkAttempts);
        Assert.Equal(5, opts.RetryBaseDelaySeconds);
        Assert.True(opts.DeleteChunkInputsAfterSuccess);
        Assert.False(opts.DeleteChunkOutputsAfterMerge);
    }

    [Fact]
    public void Validate_DefaultsPass()
    {
        var opts = new ChunkingOptions();
        opts.Validate();
    }

    [Fact]
    public void Validate_ChunkSizeZero_Throws()
    {
        var opts = new ChunkingOptions { ChunkSizePages = 0 };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("ChunkSizePages", ex.Message);
    }

    [Fact]
    public void Validate_ChunkSizeNegative_Throws()
    {
        var opts = new ChunkingOptions { ChunkSizePages = -1 };
        Assert.Throws<InvalidOperationException>(() => opts.Validate());
    }

    [Fact]
    public void Validate_MaxConcurrentChunksZero_Throws()
    {
        var opts = new ChunkingOptions { MaxConcurrentChunks = 0 };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("MaxConcurrentChunks", ex.Message);
    }

    [Fact]
    public void Validate_MaxConcurrentChunksNegative_Throws()
    {
        var opts = new ChunkingOptions { MaxConcurrentChunks = -1 };
        Assert.Throws<InvalidOperationException>(() => opts.Validate());
    }

    [Fact]
    public void Validate_MaxChunkAttemptsZero_Throws()
    {
        var opts = new ChunkingOptions { MaxChunkAttempts = 0 };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("MaxChunkAttempts", ex.Message);
    }

    [Fact]
    public void Validate_RetryBaseDelaySecondsNegative_Throws()
    {
        var opts = new ChunkingOptions { RetryBaseDelaySeconds = -1 };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("RetryBaseDelaySeconds", ex.Message);
    }

    [Fact]
    public void Validate_RetryBaseDelaySecondsZero_IsAllowed()
    {
        var opts = new ChunkingOptions { RetryBaseDelaySeconds = 0 };
        opts.Validate();
    }

    [Fact]
    public void PdfTranslationOptions_KeepsMaxConcurrentPdf2ZhProcessesAtRoot()
    {
        var opts = new PdfTranslationOptions();
        Assert.Equal(1, opts.MaxConcurrentPdf2ZhProcesses);
    }

    [Fact]
    public void PdfTranslationOptions_LegacyChunkSizePages_ForwardsToNested()
    {
        var opts = new PdfTranslationOptions
        {
            ChunkSizePages = 17
        };
        Assert.Equal(17, opts.Chunking.ChunkSizePages);
        Assert.Equal(17, opts.ChunkSizePages);

        opts.Chunking.ChunkSizePages = 23;
        Assert.Equal(23, opts.ChunkSizePages);
    }

    [Fact]
    public void PdfTranslationOptions_LegacyMaxConcurrentTranslationChunks_ForwardsToNested()
    {
        var opts = new PdfTranslationOptions
        {
            MaxConcurrentTranslationChunks = 3
        };
        Assert.Equal(3, opts.Chunking.MaxConcurrentChunks);
        Assert.Equal(3, opts.MaxConcurrentTranslationChunks);

        opts.Chunking.MaxConcurrentChunks = 2;
        Assert.Equal(2, opts.MaxConcurrentTranslationChunks);
    }

    [Fact]
    public void PdfTranslationOptions_Validate_DelegatesToChunking()
    {
        var opts = new PdfTranslationOptions
        {
            Chunking = new ChunkingOptions { ChunkSizePages = 0 }
        };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("ChunkSizePages", ex.Message);
    }

    [Fact]
    public void PdfTranslationOptions_Validate_AllDefaultsPass()
    {
        var opts = new PdfTranslationOptions();
        opts.Validate();
    }

    [Fact]
    public void PdfTranslationOptions_Validate_MaxConcurrentPdf2ZhProcessesZero_Throws()
    {
        var opts = new PdfTranslationOptions { MaxConcurrentPdf2ZhProcesses = 0 };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("MaxConcurrentPdf2ZhProcesses", ex.Message);
    }

    [Fact]
    public void IOptions_BindsNestedChunkingSection()
    {
        var dict = new Dictionary<string, string?>
        {
            ["PdfTranslation:MaxConcurrentPdf2ZhProcesses"] = "1",
            ["PdfTranslation:Chunking:Enabled"] = "true",
            ["PdfTranslation:Chunking:ChunkSizePages"] = "75",
            ["PdfTranslation:Chunking:MaxConcurrentChunks"] = "2",
            ["PdfTranslation:Chunking:MaxChunkAttempts"] = "4",
            ["PdfTranslation:Chunking:RetryBaseDelaySeconds"] = "3",
            ["PdfTranslation:Chunking:ResumeIncompleteJobs"] = "false",
            ["PdfTranslation:Chunking:DeleteChunkInputsAfterSuccess"] = "false",
            ["PdfTranslation:Chunking:DeleteChunkOutputsAfterMerge"] = "true",
            ["PdfTranslation:Chunking:PreserveOriginalPageRanges:0"] = "8-12",
            ["PdfTranslation:Chunking:PreserveOriginalPageRanges:1"] = "100-105",
        };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();
        var options = config.GetSection(PdfTranslationOptions.SectionName).Get<PdfTranslationOptions>()!;

        Assert.True(options.Chunking.Enabled);
        Assert.Equal(75, options.Chunking.ChunkSizePages);
        Assert.Equal(2, options.Chunking.MaxConcurrentChunks);
        Assert.Equal(4, options.Chunking.MaxChunkAttempts);
        Assert.Equal(3, options.Chunking.RetryBaseDelaySeconds);
        Assert.False(options.Chunking.ResumeIncompleteJobs);
        Assert.False(options.Chunking.DeleteChunkInputsAfterSuccess);
        Assert.True(options.Chunking.DeleteChunkOutputsAfterMerge);
        Assert.Equal(1, options.MaxConcurrentPdf2ZhProcesses);
        Assert.NotNull(options.Chunking.PreserveOriginalPageRanges);
        Assert.Equal(new[] { "8-12", "100-105" }, options.Chunking.PreserveOriginalPageRanges);
    }

    [Fact]
    public void Validate_PreserveOriginalPageRangesInvalid_Throws()
    {
        var opts = new ChunkingOptions
        {
            PreserveOriginalPageRanges = new List<string> { "abc" }
        };
        var ex = Assert.Throws<InvalidOperationException>(() => opts.Validate());
        Assert.Contains("PreserveOriginalPageRanges", ex.Message);
    }

    [Fact]
    public void Validate_PreserveOriginalPageRangesValid_DoesNotThrow()
    {
        var opts = new ChunkingOptions
        {
            PreserveOriginalPageRanges = new List<string> { "1-5", "8-12" }
        };
        opts.Validate();
        Assert.Equal(new[] { "1-5", "8-12" }, opts.PreserveOriginalPageRanges);
    }

    [Fact]
    public void IOptions_DefaultValues_WhenChunkingSectionMissing()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PdfTranslation:MaxConcurrentPdf2ZhProcesses"] = "1",
            })
            .Build();
        var options = config.GetSection(PdfTranslationOptions.SectionName).Get<PdfTranslationOptions>()!;

        Assert.NotNull(options.Chunking);
        Assert.Equal(50, options.Chunking.ChunkSizePages);
        Assert.Equal(1, options.Chunking.MaxConcurrentChunks);
        Assert.True(options.Chunking.Enabled);
    }
}
