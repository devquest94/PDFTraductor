using PDFTraductor.Api.Services.Progress;

namespace PDFTraductor.Api.Services.Chunking;

public interface IChunkProgressTracker
{
    int MaxObservedCurrent { get; }
    int MaxObservedTotal { get; }
    double? MaxObservedPercent { get; }
    bool HasObservation { get; }
    ChunkProgressObservation Observe(Pdf2ZhProgressSample sample, int chunkPageCount);
}

public readonly record struct ChunkProgressObservation(
    int AppliedCurrent,
    int AppliedTotal,
    double? AppliedPercent,
    bool CurrentUpdated,
    bool TotalUpdated,
    bool PercentUpdated);

public sealed class ChunkProgressTracker : IChunkProgressTracker
{
    private readonly object _gate = new();
    private int _maxCurrent;
    private int _maxTotal;
    private double? _maxPercent;

    public int MaxObservedCurrent
    {
        get
        {
            lock (_gate) return _maxCurrent;
        }
    }

    public int MaxObservedTotal
    {
        get
        {
            lock (_gate) return _maxTotal;
        }
    }

    public double? MaxObservedPercent
    {
        get
        {
            lock (_gate) return _maxPercent;
        }
    }

    public bool HasObservation
    {
        get
        {
            lock (_gate) return _maxCurrent > 0 || _maxTotal > 0 || _maxPercent.HasValue;
        }
    }

    public ChunkProgressObservation Observe(Pdf2ZhProgressSample sample, int chunkPageCount)
    {
        var maxChunkPage = chunkPageCount > 0 ? chunkPageCount : int.MaxValue;

        bool currentUpdated;
        bool totalUpdated;
        bool percentUpdated;
        int appliedCurrent;
        int appliedTotal;
        double? appliedPercent;

        lock (_gate)
        {
            currentUpdated = false;
            totalUpdated = false;
            percentUpdated = false;

            if (sample.Current.HasValue && sample.Current.Value > 0)
            {
                var raw = sample.Current.Value;
                if (raw > int.MaxValue) raw = int.MaxValue;
                var clamped = raw > maxChunkPage ? maxChunkPage : (int)raw;
                if (clamped > _maxCurrent)
                {
                    _maxCurrent = clamped;
                    currentUpdated = true;
                }
            }
            appliedCurrent = _maxCurrent;

            if (sample.Total.HasValue && sample.Total.Value > 0)
            {
                var rawTotal = sample.Total.Value;
                if (rawTotal > int.MaxValue) rawTotal = int.MaxValue;
                var clampedTotal = rawTotal > maxChunkPage ? maxChunkPage : (int)rawTotal;
                if (clampedTotal > _maxTotal)
                {
                    _maxTotal = clampedTotal;
                    totalUpdated = true;
                }
            }
            appliedTotal = _maxTotal;

            if (sample.Percent.HasValue)
            {
                if (!_maxPercent.HasValue || sample.Percent.Value > _maxPercent.Value)
                {
                    _maxPercent = sample.Percent.Value;
                    percentUpdated = true;
                }
            }
            appliedPercent = _maxPercent;
        }

        return new ChunkProgressObservation(
            appliedCurrent,
            appliedTotal,
            appliedPercent,
            currentUpdated,
            totalUpdated,
            percentUpdated);
    }
}