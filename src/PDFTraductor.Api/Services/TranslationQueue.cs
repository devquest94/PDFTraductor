using System.Collections.Concurrent;
using System.Threading.Channels;

namespace PDFTraductor.Api.Services;

public interface ITranslationQueue
{
    ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken);
    ValueTask<Guid> DequeueAsync(CancellationToken cancellationToken);
    bool TryCancel(Guid jobId);
    int ApproxCount { get; }
}

public sealed class ChannelTranslationQueue : ITranslationQueue
{
    private readonly Channel<Guid> _channel;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new();
    private readonly ILogger<ChannelTranslationQueue> _logger;

    public ChannelTranslationQueue(int capacity, ILogger<ChannelTranslationQueue> logger)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        }

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public int ApproxCount => _cancellations.Count;

    public async ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var cts = new CancellationTokenSource();
        _cancellations[jobId] = cts;

        try
        {
            await _channel.Writer.WriteAsync(jobId, cancellationToken);
        }
        catch
        {
            _cancellations.TryRemove(jobId, out _);
            cts.Dispose();
            throw;
        }
    }

    public ValueTask<Guid> DequeueAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAsync(cancellationToken);

    public bool TryCancel(Guid jobId)
    {
        if (_cancellations.TryGetValue(jobId, out var cts))
        {
            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }

                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        return false;
    }

    internal void CompleteRegistration(Guid jobId)
    {
        if (_cancellations.TryGetValue(jobId, out var cts))
        {
            cts.Dispose();
            _cancellations.TryRemove(jobId, out _);
        }
    }
}
