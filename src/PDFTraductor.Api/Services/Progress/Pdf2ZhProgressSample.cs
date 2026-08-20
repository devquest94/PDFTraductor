namespace PDFTraductor.Api.Services.Progress;

public readonly struct Pdf2ZhProgressSample
{
    public Pdf2ZhProgressSample(double? percent, long? current, long? total)
    {
        Percent = percent;
        Current = current;
        Total = total;
    }

    public double? Percent { get; }

    public long? Current { get; }

    public long? Total { get; }

    public bool HasPercent => Percent.HasValue;

    public bool HasCounters => Current.HasValue || Total.HasValue;

    public bool IsEmpty => !HasPercent && !HasCounters;
}
