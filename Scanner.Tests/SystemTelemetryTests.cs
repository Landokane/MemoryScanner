using MemoryScanner.Core;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class SystemTelemetryTests
{
    [TestMethod]
    public void BaselinesMatchStableMetricIdsAndUnitsWithinTheSameProvider()
    {
        var now = DateTimeOffset.UtcNow;
        var prior = new TelemetrySample("test", now,
            [new("stable", "Old label", "bytes", long.MinValue), new("scaled", "Scaled", "count", 15)]);
        var current = new TelemetrySample("test", now,
            [new("stable", "New label", "bytes", long.MaxValue), new("scaled", "Scaled", "bytes", 15)]);
        var comparison = TelemetryComparison.Compare(current, prior);

        Assert.AreEqual(18_446_744_073_709_551_615m, comparison[0].Change);
        Assert.IsNull(comparison[1].Change);
        Assert.IsTrue(TelemetryComparison.Compare(current with { ProviderId = "other" }, prior).All(row => row.Change is null));
    }
}
