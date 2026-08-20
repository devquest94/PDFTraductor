namespace PDFTraductor.Api.Configuration;

public sealed class ChunkingOptions
{
    public const string SectionName = "Chunking";

    public bool Enabled { get; set; } = true;

    public int ChunkSizePages { get; set; } = 50;

    public int MaxConcurrentChunks { get; set; } = 1;

    public bool ResumeIncompleteJobs { get; set; } = true;

    public int MaxChunkAttempts { get; set; } = 2;

    public int RetryBaseDelaySeconds { get; set; } = 5;

    public bool DeleteChunkInputsAfterSuccess { get; set; } = true;

    public bool DeleteChunkOutputsAfterMerge { get; set; } = false;

    public List<string>? PreserveOriginalPageRanges { get; set; }

    public int ProviderOverloadCooldownSeconds { get; set; } = 30;

    public void Validate()
    {
        if (ChunkSizePages < 1)
        {
            throw new InvalidOperationException(
                "PdfTranslation:Chunking:ChunkSizePages must be >= 1.");
        }
        if (MaxConcurrentChunks < 1)
        {
            throw new InvalidOperationException(
                "PdfTranslation:Chunking:MaxConcurrentChunks must be >= 1.");
        }
        if (MaxChunkAttempts < 1)
        {
            throw new InvalidOperationException(
                "PdfTranslation:Chunking:MaxChunkAttempts must be >= 1.");
        }
        if (RetryBaseDelaySeconds < 0)
        {
            throw new InvalidOperationException(
                "PdfTranslation:Chunking:RetryBaseDelaySeconds must be >= 0.");
        }
        if (ProviderOverloadCooldownSeconds < 0)
        {
            throw new InvalidOperationException(
                "PdfTranslation:Chunking:ProviderOverloadCooldownSeconds must be >= 0.");
        }
        if (PreserveOriginalPageRanges is not null)
        {
            foreach (var entry in PreserveOriginalPageRanges)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    try
                    {
                        _ = PDFTraductor.Api.Services.PhysicalPageSlicing.PageRangeParser.Parse(entry);
                    }
                    catch (FormatException ex)
                    {
                        throw new InvalidOperationException(
                            $"PdfTranslation:Chunking:PreserveOriginalPageRanges contains invalid entry '{entry}': {ex.Message}",
                            ex);
                    }
                }
            }
        }
    }
}
