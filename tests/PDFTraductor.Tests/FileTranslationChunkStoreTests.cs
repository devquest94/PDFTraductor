using Microsoft.Extensions.Logging.Abstractions;
using PDFTraductor.Api.Models;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class FileTranslationChunkStoreTests : IDisposable
{
    private readonly string _root;

    public FileTranslationChunkStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pdftrad_chunks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignored */ }
    }

    private FileTranslationChunkStore NewStore() => new(
        new JobsPathGuard(_root),
        NullLogger<FileTranslationChunkStore>.Instance);

    private static TranslationChunk MakeChunk(int index, TranslationChunkStatus status = TranslationChunkStatus.Pending)
    {
        return new TranslationChunk
        {
            Id = $"chunk-{index:D4}",
            ChunkIndex = index,
            OriginalStartPage = 1 + (index - 1) * 50,
            OriginalEndPage = index * 50,
            Status = status,
            AttemptCount = 0,
            InputPath = $"/work/chunks/chunk-{index:D4}/input.pdf",
            OutputPath = $"/work/chunks/chunk-{index:D4}/output.pdf"
        };
    }

    [Fact]
    public void GetChunksRoot_StaysUnderJobsGuard()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        var root = store.GetChunksRoot(jobId);

        Assert.StartsWith(_root, root);
        Assert.Contains(jobId.ToString("N"), root);
        Assert.EndsWith(Path.Combine("work", "chunks"), root);
    }

    [Fact]
    public void GetChunkDirectory_HasZeroPadded4DigitName()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();

        Assert.EndsWith("chunk-0001", store.GetChunkDirectory(jobId, 1));
        Assert.EndsWith("chunk-0042", store.GetChunkDirectory(jobId, 42));
        Assert.EndsWith("chunk-9999", store.GetChunkDirectory(jobId, 9999));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void GetChunkDirectory_RejectsInvalidIndex(int index)
    {
        var store = NewStore();
        Assert.Throws<ArgumentOutOfRangeException>(() => store.GetChunkDirectory(Guid.NewGuid(), index));
    }

    [Fact]
    public async Task SaveThenGet_RoundtripsAllFields()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        var chunk = new TranslationChunk
        {
            Id = "chunk-0001",
            ChunkIndex = 1,
            OriginalStartPage = 232,
            OriginalEndPage = 281,
            Status = TranslationChunkStatus.Preparing,
            AttemptCount = 1,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            StartedAt = new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc),
            InputPath = "work/chunks/chunk-0001/input.pdf",
            OutputPath = null,
            LastError = null,
            ExitCode = null,
            InputBytes = 1024,
            OutputSizeBytes = null
        };

        await store.SaveAsync(jobId, chunk, CancellationToken.None);

        var reloaded = await store.GetAsync(jobId, 1, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal("chunk-0001", reloaded!.Id);
        Assert.Equal(1, reloaded.ChunkIndex);
        Assert.Equal(new Api.Services.Chunking.PageRange(232, 281), reloaded.PageRange);
        Assert.Equal(TranslationChunkStatus.Preparing, reloaded.Status);
        Assert.Equal(1, reloaded.AttemptCount);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), reloaded.CreatedAt);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc), reloaded.StartedAt);
        Assert.Equal("work/chunks/chunk-0001/input.pdf", reloaded.InputPath);
        Assert.Equal(1024, reloaded.InputBytes);
    }

    [Fact]
    public async Task Save_CreatesIntermediateDirectories()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        var dir = store.GetChunkDirectory(jobId, 3);
        Assert.False(Directory.Exists(dir));

        await store.SaveAsync(jobId, MakeChunk(3), CancellationToken.None);
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "chunk.json")));
    }

    [Fact]
    public async Task Save_OverwritesExistingFile_Atomically()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();

        await store.SaveAsync(jobId, MakeChunk(1, TranslationChunkStatus.Preparing), CancellationToken.None);
        await store.SaveAsync(jobId, MakeChunk(1, TranslationChunkStatus.Completed), CancellationToken.None);

        var reloaded = await store.GetAsync(jobId, 1, CancellationToken.None);
        Assert.Equal(TranslationChunkStatus.Completed, reloaded!.Status);
    }

    [Fact]
    public async Task Save_NoLeftoverTempFilesAfterSuccess()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        await store.SaveAsync(jobId, MakeChunk(1), CancellationToken.None);
        var dir = store.GetChunkDirectory(jobId, 1);

        var tmpFiles = Directory.EnumerateFiles(dir, ".chunk.*.tmp").ToArray();
        Assert.Empty(tmpFiles);
        Assert.Single(Directory.EnumerateFiles(dir, "chunk.json"));
    }

    [Fact]
    public async Task List_ReturnsAllChunksSortedByIndex()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        await store.SaveAsync(jobId, MakeChunk(3), CancellationToken.None);
        await store.SaveAsync(jobId, MakeChunk(1), CancellationToken.None);
        await store.SaveAsync(jobId, MakeChunk(2), CancellationToken.None);

        var list = await store.ListAsync(jobId, CancellationToken.None);
        Assert.Equal(3, list.Count);
        Assert.Equal(1, list[0].ChunkIndex);
        Assert.Equal(2, list[1].ChunkIndex);
        Assert.Equal(3, list[2].ChunkIndex);
    }

    [Fact]
    public async Task List_Empty_WhenNoChunksSaved()
    {
        var store = NewStore();
        var list = await store.ListAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.Empty(list);
    }

    [Fact]
    public async Task List_IgnoresDirectoriesThatDoNotMatchNamingConvention()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        await store.SaveAsync(jobId, MakeChunk(1), CancellationToken.None);

        var root = store.GetChunksRoot(jobId);
        Directory.CreateDirectory(Path.Combine(root, "not-a-chunk"));
        Directory.CreateDirectory(Path.Combine(root, "chunk-99999"));
        Directory.CreateDirectory(Path.Combine(root, "chunk-bogus"));

        var list = await store.ListAsync(jobId, CancellationToken.None);
        Assert.Single(list);
        Assert.Equal(1, list[0].ChunkIndex);
    }

    [Fact]
    public async Task Delete_RemovesChunkDirectory()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        await store.SaveAsync(jobId, MakeChunk(5), CancellationToken.None);
        var dir = store.GetChunkDirectory(jobId, 5);
        Assert.True(Directory.Exists(dir));

        await store.DeleteAsync(jobId, 5, CancellationToken.None);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task GetAsync_ReturnsNull_WhenChunkNotYetPersisted()
    {
        var store = NewStore();
        var reloaded = await store.GetAsync(Guid.NewGuid(), 1, CancellationToken.None);
        Assert.Null(reloaded);
    }

    [Fact]
    public async Task GetAsync_ReturnsNull_OnCorruptFile()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        var dir = store.GetChunkDirectory(jobId, 1);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "chunk.json"), "{not valid json");

        var reloaded = await store.GetAsync(jobId, 1, CancellationToken.None);
        Assert.Null(reloaded);
    }

    [Fact]
    public async Task Save_RejectsInvalidIndex()
    {
        var store = NewStore();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SaveAsync(Guid.NewGuid(), MakeChunk(0), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SaveAsync(Guid.NewGuid(), MakeChunk(-5), CancellationToken.None));
    }

    [Fact]
    public async Task Save_RecordsInputPathAsProvided_NoValidation()
    {
        var store = NewStore();
        var jobId = Guid.NewGuid();
        var chunk = MakeChunk(1);
        chunk.InputPath = "../../../etc/passwd";

        await store.SaveAsync(jobId, chunk, CancellationToken.None);

        var dir = store.GetChunkDirectory(jobId, 1);
        var saved = await File.ReadAllTextAsync(Path.Combine(dir, "chunk.json"));
        Assert.Contains("etc/passwd", saved);
    }
}
