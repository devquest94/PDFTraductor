namespace PDFTraductor.Api.Performance;

public interface IThroughputCalculator
{
    double? Success(int? requestedPages, TimeSpan activeElapsed);
    double? Failure(int? observedCompletedPages, TimeSpan activeElapsed);
}

public sealed class ThroughputCalculator : IThroughputCalculator
{
    public static readonly ThroughputCalculator Instance = new();

    public double? Success(int? requestedPages, TimeSpan activeElapsed)
    {
        if (requestedPages is null || requestedPages.Value <= 0) return null;
        var minutes = activeElapsed.TotalMinutes;
        if (minutes <= 0) return null;
        return Math.Round(requestedPages.Value / minutes, 4);
    }

    public double? Failure(int? observedCompletedPages, TimeSpan activeElapsed)
    {
        if (observedCompletedPages is null || observedCompletedPages.Value <= 0) return null;
        var minutes = activeElapsed.TotalMinutes;
        if (minutes <= 0) return null;
        return Math.Round(observedCompletedPages.Value / minutes, 4);
    }

    public static double? PagesPerMinute(int? pages, double? activeMinutes)
    {
        if (pages is null || pages.Value <= 0) return null;
        if (activeMinutes is null || activeMinutes.Value <= 0) return null;
        return pages.Value / activeMinutes.Value;
    }

    public static double? PagesPerMinute(long? pages, double? activeMinutes)
    {
        if (pages is null || pages.Value <= 0) return null;
        if (activeMinutes is null || activeMinutes.Value <= 0) return null;
        return pages.Value / activeMinutes.Value;
    }
}