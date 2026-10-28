#nullable enable

using System.IO;
using System.Linq;
using Ifak.Fast.Mediator;
using Ifak.Fast.Mediator.Timeseries;
using Ifak.Fast.Mediator.Timeseries.SQLite;
using Xunit;

namespace MediatorLib_Test.Timeseries;

public sealed class Test_TimeseriesCompaction
{
    private static readonly Timestamp Start = Timestamp.FromISO8601("2026-09-14T17:10:00Z");

    private static DataValue MakeSeries(int count, Duration interval, System.Func<int, DataValue> value) {
        TimeseriesEntry[] entries = Enumerable.Range(0, count)
            .Select(k => new TimeseriesEntry(Start + Duration.FromMilliseconds(k * interval.TotalMilliseconds), value(k)))
            .ToArray();
        return DataValue.FromObject(entries);
    }

    private static void AssertRoundTrip(DataValue original) {
        DataValue decoded = TimeseriesCompaction.Decode(TimeseriesCompaction.Encode(original));
        Assert.Equal(original.Object<TimeseriesEntry[]>(), decoded.Object<TimeseriesEntry[]>());
    }

    [Fact]
    public void ConstantEquidistantSeries() {
        DataValue series = MakeSeries(24, Duration.FromMinutes(5), _ => DataValue.FromInt(0));
        DataValue encoded = TimeseriesCompaction.Encode(series);
        Assert.Equal("{\"s\":\"2026-09-14T17:10Z\",\"i\":\"5min\",\"n\":24,\"v\":0}", encoded.JSON);
        AssertRoundTrip(series);
    }

    [Fact]
    public void VaryingEquidistantSeries() {
        DataValue series = MakeSeries(4, Duration.FromHours(1), k => k == 2 ? DataValue.Empty : DataValue.FromDouble(k + 0.5));
        DataValue encoded = TimeseriesCompaction.Encode(series);
        Assert.Equal("{\"s\":\"2026-09-14T17:10Z\",\"i\":\"1h\",\"v\":[0.5,1.5,null,3.5]}", encoded.JSON);
        AssertRoundTrip(series);
    }

    [Fact]
    public void ComplexValues() {
        AssertRoundTrip(MakeSeries(3, Duration.FromSeconds(30), _ => DataValue.FromJSON("[1,2]")));
        AssertRoundTrip(MakeSeries(3, Duration.FromSeconds(30), k => DataValue.FromJSON($"{{\"a\":{k},\"b\":\"2026-01-01T00:00:00Z\"}}")));
        AssertRoundTrip(MakeSeries(3, Duration.FromSeconds(30), k => DataValue.FromString("x" + k)));
    }

    [Fact]
    public void MillisecondInterval() {
        DataValue series = MakeSeries(5, Duration.FromMilliseconds(250), k => DataValue.FromInt(k));
        Assert.Contains("\"i\":\"250ms\"", TimeseriesCompaction.Encode(series).JSON);
        AssertRoundTrip(series);
    }

    [Fact]
    public void StartWithSecondsAndMillis() {
        TimeseriesEntry[] entries = [
            new(Timestamp.FromISO8601("2026-09-14T17:10:05.123Z"), 1.0),
            new(Timestamp.FromISO8601("2026-09-14T17:10:06.123Z"), 2.0),
        ];
        DataValue series = DataValue.FromObject(entries);
        Assert.Contains("\"s\":\"2026-09-14T17:10:05.123Z\"", TimeseriesCompaction.Encode(series).JSON);
        AssertRoundTrip(series);
    }

    [Fact]
    public void NonCompactableValuesUnchanged() {
        TimeseriesEntry[] irregular = [
            new(Start, 1.0),
            new(Start + Duration.FromMinutes(5), 2.0),
            new(Start + Duration.FromMinutes(15), 3.0),
        ];
        DataValue[] values = [
            DataValue.FromObject(irregular),
            DataValue.FromJSON("[]"),
            MakeSeries(1, Duration.FromMinutes(5), _ => DataValue.FromInt(1)),
            DataValue.Empty,
            DataValue.FromJSON("{\"x\":1}"),
            DataValue.FromJSON("3.5"),
        ];
        foreach (DataValue v in values) {
            Assert.Equal(v, TimeseriesCompaction.Encode(v));
            Assert.Equal(v, TimeseriesCompaction.Decode(v));
        }
    }

    [Fact]
    public void ValueTextPreservedExactly() {
        DataValue series = DataValue.FromJSON(
            "[{\"Time\":\"2026-09-14T17:10:00Z\",\"Value\":1.10}," +
            "{\"Time\":\"2026-09-14T17:15:00Z\",\"Value\":0.12345678901234567890123}," +
            "{\"Time\":\"2026-09-14T17:20:00Z\",\"Value\":1e5}]");
        DataValue encoded = TimeseriesCompaction.Encode(series);
        Assert.Equal("{\"s\":\"2026-09-14T17:10Z\",\"i\":\"5min\",\"v\":[1.10,0.12345678901234567890123,1e5]}", encoded.JSON);
        Assert.Contains("\"Value\":0.12345678901234567890123", TimeseriesCompaction.Decode(encoded).JSON);
    }

    [Fact]
    public void EntriesWithExtraPropertiesUnchanged() {
        DataValue series = DataValue.FromJSON(
            "[{\"Time\":\"2026-09-14T17:10:00Z\",\"Value\":1,\"Q\":\"Bad\"}," +
            "{\"Time\":\"2026-09-14T17:15:00Z\",\"Value\":2,\"Q\":\"Good\"}]");
        Assert.Equal(series, TimeseriesCompaction.Encode(series));
    }

    [Fact]
    public void ChannelStoresCompactAndReadsExpanded() {
        using var folder = new TemporaryFolder();
        var db = new SQLiteTimeseriesDB();
        db.Open(new TimeSeriesDB.OpenParams(
            Name: "Test",
            ConnectionString: $"Data Source={Path.Combine(folder.Path, "timeseries.sqlite")}",
            ReadWriteMode: TimeSeriesDB.Mode.ReadWrite));

        try {
            Channel raw = db.CreateChannel(new ChannelInfo("Object", "Value", DataType.Timeseries));
            Assert.Equal(DataType.Timeseries, db.GetChannelInfo("Object", "Value")?.Type);

            var channel = new TimeseriesCompactChannel(raw);
            DataValue series = MakeSeries(24, Duration.FromMinutes(5), _ => DataValue.FromInt(0));
            Timestamp t = Timestamp.FromISO8601("2026-09-14T00:00:00Z");

            channel.Insert([VTQ.Make(series, t, Quality.Good)]);

            Assert.Equal("{\"s\":\"2026-09-14T17:10Z\",\"i\":\"5min\",\"n\":24,\"v\":0}", raw.GetLatest()!.Value.V.JSON);

            DataValue read = channel.ReadData(t, t, 10, Ifak.Fast.Mediator.Timeseries.BoundingMethod.TakeLastN, Ifak.Fast.Mediator.Timeseries.QualityFilter.ExcludeNone).Single().V;
            Assert.Equal(series.Object<TimeseriesEntry[]>(), read.Object<TimeseriesEntry[]>());
            Assert.Equal(series.Object<TimeseriesEntry[]>(), channel.GetLatest()!.Value.V.Object<TimeseriesEntry[]>());
        }
        finally {
            db.Close();
        }
    }

    private sealed class TemporaryFolder : System.IDisposable
    {
        public TemporaryFolder() {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"MediatorNet-TimeseriesCompaction-{System.Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() {
            Directory.Delete(Path, recursive: true);
        }
    }
}
