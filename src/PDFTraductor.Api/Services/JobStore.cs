using System.Text.Json;
using System.Text.Json.Serialization;
using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public interface IJobStore
{
    Task<JobRecord> CreateAsync(JobRecord record, CancellationToken cancellationToken);
    Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken);
    Task SaveAsync(JobRecord record, CancellationToken cancellationToken);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);
    string GetJobDirectory(Guid id);
}

public sealed class FileJobStore : IJobStore
{
    private readonly IJobsPathGuard _jobsGuard;
    private readonly ILogger<FileJobStore> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public FileJobStore(IJobsPathGuard jobsGuard, ILogger<FileJobStore> logger)
    {
        _jobsGuard = jobsGuard ?? throw new ArgumentNullException(nameof(jobsGuard));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetJobDirectory(Guid id) => _jobsGuard.Combine(id.ToString("N"));

    public Task<JobRecord> CreateAsync(JobRecord record, CancellationToken cancellationToken)
    {
        var dir = GetJobDirectory(record.Id);
        Directory.CreateDirectory(dir);
        var jobFile = Path.Combine(dir, "job.json");
        WriteAtomic(jobFile, record);
        _logger.LogDebug("JobCreated {JobId} {File}", record.Id, record.OriginalFileName);
        return Task.FromResult(record);
    }

    public async Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var jobFile = Path.Combine(GetJobDirectory(id), "job.json");
        if (!File.Exists(jobFile))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(jobFile);
            var record = await JsonSerializer.DeserializeAsync<JobRecord>(stream, JsonOptions, cancellationToken);
            return record;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "JobFileCorrupt {JobId}", id);
            return null;
        }
    }

    public Task SaveAsync(JobRecord record, CancellationToken cancellationToken)
    {
        var jobFile = Path.Combine(GetJobDirectory(record.Id), "job.json");
        WriteAtomic(jobFile, record);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var dir = GetJobDirectory(id);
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
                _logger.LogWarning(ex, "JobDeleteFailed {JobId}", id);
            }
        }

        return Task.CompletedTask;
    }

    private void WriteAtomic(string finalPath, JobRecord record)
    {
        var dir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".job.{Guid.NewGuid():N}.tmp");
        using (var stream = File.Create(tmp))
        {
            JsonSerializer.Serialize(stream, record, JsonOptions);
            stream.Flush();
        }

        File.Move(tmp, finalPath, overwrite: true);
    }
}
