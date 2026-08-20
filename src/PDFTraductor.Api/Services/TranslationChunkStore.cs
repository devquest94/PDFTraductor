using System.Text.Json;
using System.Text.Json.Serialization;
using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public interface ITranslationChunkStore
{
    string GetChunksRoot(Guid jobId);
    string GetChunkDirectory(Guid jobId, int chunkIndex);
    Task<TranslationChunk?> GetAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken);
    Task SaveAsync(Guid jobId, TranslationChunk chunk, CancellationToken cancellationToken);
    Task<IReadOnlyList<TranslationChunk>> ListAsync(Guid jobId, CancellationToken cancellationToken);
    Task DeleteAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken);
}

public sealed class FileTranslationChunkStore : ITranslationChunkStore
{
    private readonly IJobsPathGuard _jobsGuard;
    private readonly ILogger<FileTranslationChunkStore> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public FileTranslationChunkStore(IJobsPathGuard jobsGuard, ILogger<FileTranslationChunkStore> logger)
    {
        _jobsGuard = jobsGuard ?? throw new ArgumentNullException(nameof(jobsGuard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetChunksRoot(Guid jobId) => _jobsGuard.Combine(jobId.ToString("N"), "work", "chunks");

    public string GetChunkDirectory(Guid jobId, int chunkIndex)
    {
        ValidateIndex(chunkIndex);
        return _jobsGuard.Combine(jobId.ToString("N"), "work", "chunks", FormatChunkDirName(chunkIndex));
    }

    public async Task<TranslationChunk?> GetAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
    {
        ValidateIndex(chunkIndex);
        var file = Path.Combine(GetChunkDirectory(jobId, chunkIndex), "chunk.json");
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            await using var stream = File.OpenRead(file);
            return await JsonSerializer.DeserializeAsync<TranslationChunk>(stream, JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "ChunkFileCorrupt {JobId} {ChunkIndex}", jobId, chunkIndex);
            return null;
        }
    }

    public Task SaveAsync(Guid jobId, TranslationChunk chunk, CancellationToken cancellationToken)
    {
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        ValidateIndex(chunk.Index);
        var dir = GetChunkDirectory(jobId, chunk.Index);
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, "chunk.json");
        WriteAtomic(finalPath, chunk);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<TranslationChunk>> ListAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var root = GetChunksRoot(jobId);
        if (!Directory.Exists(root))
        {
            return Array.Empty<TranslationChunk>();
        }

        var results = new List<TranslationChunk>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (!TryParseChunkDirName(name, out var chunkIndex))
            {
                continue;
            }
            var chunk = await GetAsync(jobId, chunkIndex, cancellationToken);
            if (chunk is not null)
            {
                results.Add(chunk);
            }
        }
        results.Sort((a, b) => a.Index.CompareTo(b.Index));
        return results;
    }

    public Task DeleteAsync(Guid jobId, int chunkIndex, CancellationToken cancellationToken)
    {
        ValidateIndex(chunkIndex);
        var dir = GetChunkDirectory(jobId, chunkIndex);
        if (Directory.Exists(dir))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "ChunkDeleteFailed {JobId} {ChunkIndex}", jobId, chunkIndex);
            }
        }
        return Task.CompletedTask;
    }

    internal static string FormatChunkDirName(int chunkIndex) => $"chunk-{chunkIndex:D4}";

    internal static bool TryParseChunkDirName(string name, out int chunkIndex)
    {
        chunkIndex = 0;
        if (string.IsNullOrEmpty(name) || name.Length < 7)
        {
            return false;
        }
        if (!name.StartsWith("chunk-", StringComparison.Ordinal))
        {
            return false;
        }
        return int.TryParse(name.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out chunkIndex)
            && chunkIndex >= 1;
    }

    private static void ValidateIndex(int chunkIndex)
    {
        if (chunkIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkIndex), chunkIndex, "Chunk index must be >= 1.");
        }
    }

    private void WriteAtomic(string finalPath, TranslationChunk chunk)
    {
        var dir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".chunk.{Guid.NewGuid():N}.tmp");
        using (var stream = File.Create(tmp))
        {
            JsonSerializer.Serialize(stream, chunk, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, finalPath, overwrite: true);
    }
}
