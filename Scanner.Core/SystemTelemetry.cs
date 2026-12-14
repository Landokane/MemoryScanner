namespace MemoryScanner.Core;

/// <summary>A read-only diagnostic source. IDs identify a source and its metrics across samples.</summary>
public interface ISystemTelemetryProvider
{
    string Id { get; }
    string Name { get; }
    Task<TelemetrySample> CaptureAsync();
}

public sealed record TelemetryMetric(string Id, string Name, string Unit, long Value);
public sealed record TelemetrySample(string ProviderId, DateTimeOffset CapturedAt, IReadOnlyList<TelemetryMetric> Metrics);
public sealed record TelemetryComparison(TelemetryMetric Metric, long? Baseline, decimal? Change)
{
    public static IReadOnlyList<TelemetryComparison> Compare(TelemetrySample sample, TelemetrySample? baseline)
    {
        var previous = baseline is not null && baseline.ProviderId == sample.ProviderId
            ? baseline.Metrics.ToDictionary(metric => (metric.Id, metric.Unit))
            : new Dictionary<(string, string), TelemetryMetric>();

        return sample.Metrics.Select(metric => previous.TryGetValue((metric.Id, metric.Unit), out var prior)
            ? new TelemetryComparison(metric, prior.Value, (decimal)metric.Value - prior.Value)
            : new TelemetryComparison(metric, null, null)).ToArray();
    }
}
