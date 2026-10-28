// Licensed to ifak e.V. under one or more agreements.
// ifak e.V. licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Ifak.Fast.Json;
using Ifak.Fast.Json.Linq;

namespace Ifak.Fast.Mediator.Timeseries;

/// <summary>
/// Compact storage representation for values of DataType.Timeseries (array of TimeseriesEntry).
/// Equidistant series are stored as start time + interval + values:
///   constant values: {"s":"2026-09-14T17:10Z","i":"5min","n":24,"v":0}
///   varying values:  {"s":"2026-09-14T17:10Z","i":"5min","v":[1.2,3.4,null]}
/// All other values are stored unchanged.
/// </summary>
public static class TimeseriesCompaction
{
    public static DataValue Encode(DataValue value) {

        TimeseriesEntry[]? entries;
        try {
            entries = value.Object<TimeseriesEntry[]>();
        }
        catch (Exception) {
            return value;
        }

        if (entries == null || entries.Length < 2) return value;

        Timestamp start = entries[0].Time;
        long interval = entries[1].Time.JavaTicks - start.JavaTicks;
        if (interval <= 0) return value;

        string firstValue = entries[0].Value.JSON;
        bool allEqual = true;

        for (int k = 1; k < entries.Length; ++k) {
            if (entries[k].Time.JavaTicks - entries[k - 1].Time.JavaTicks != interval) return value;
            if (allEqual && entries[k].Value.JSON != firstValue) {
                allEqual = false;
            }
        }

        var sw = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = new JsonTextWriter(sw)) {
            writer.WriteStartObject();
            writer.WritePropertyName("s");
            writer.WriteValue(FormatTimestamp(start));
            writer.WritePropertyName("i");
            writer.WriteValue(Duration.FromMilliseconds(interval).ToString().Replace(" ", ""));
            if (allEqual) {
                writer.WritePropertyName("n");
                writer.WriteValue(entries.Length);
                writer.WritePropertyName("v");
                writer.WriteRawValue(firstValue);
            }
            else {
                writer.WritePropertyName("v");
                writer.WriteStartArray();
                foreach (TimeseriesEntry entry in entries) {
                    writer.WriteRawValue(entry.Value.JSON);
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return DataValue.FromJSON(sw.ToString());
    }

    public static DataValue Decode(DataValue value) {

        string json = value.JSON;
        if (!StartsWithObject(json)) return value;

        try {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            JObject obj = JObject.Load(reader);
            if (obj["s"] is not JValue sToken || obj["i"] is not JValue iToken || !obj.TryGetValue("v", out JToken? vToken)) {
                return value;
            }

            Timestamp start = Timestamp.FromISO8601((string)sToken!);
            long interval = Duration.Parse((string)iToken!).TotalMilliseconds;

            TimeseriesEntry[] entries;
            if (obj.TryGetValue("n", out JToken? nToken)) {
                int n = (int)nToken;
                DataValue v = ToDataValue(vToken);
                entries = new TimeseriesEntry[n];
                for (int k = 0; k < n; ++k) {
                    entries[k] = new TimeseriesEntry(Timestamp.FromJavaTicks(start.JavaTicks + k * interval), v);
                }
            }
            else if (vToken is JArray array) {
                entries = new TimeseriesEntry[array.Count];
                for (int k = 0; k < array.Count; ++k) {
                    entries[k] = new TimeseriesEntry(Timestamp.FromJavaTicks(start.JavaTicks + k * interval), ToDataValue(array[k]));
                }
            }
            else {
                return value;
            }

            return DataValue.FromObject(entries);
        }
        catch (Exception) {
            return value;
        }
    }

    public static VTQ[] Encode(VTQ[] data) => Array.ConvertAll(data, x => x.WithValue(Encode(x.V)));

    public static VTQ Encode(VTQ x) => x.WithValue(Encode(x.V));

    public static VTTQ Decode(VTTQ x) {
        x.V = Decode(x.V);
        return x;
    }

    public static VTTQ? Decode(VTTQ? x) => x.HasValue ? Decode(x.Value) : null;

    public static List<VTTQ> Decode(List<VTTQ> data) {
        for (int i = 0; i < data.Count; ++i) {
            data[i] = Decode(data[i]);
        }
        return data;
    }

    public static List<VTQ> Decode(List<VTQ> data) {
        for (int i = 0; i < data.Count; ++i) {
            VTQ x = data[i];
            data[i] = x.WithValue(Decode(x.V));
        }
        return data;
    }

    private static DataValue ToDataValue(JToken token) => DataValue.FromJSON(token.ToString(Formatting.None));

    private static bool StartsWithObject(string json) {
        foreach (char c in json) {
            if (!char.IsWhiteSpace(c)) return c == '{';
        }
        return false;
    }

    internal static string FormatTimestamp(Timestamp t) {
        DateTime d = t.ToDateTime();
        long ticks = t.JavaTicks;
        string format =
            ticks % 1000 != 0 ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'" :
            ticks % 60_000 != 0 ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'" :
            "yyyy'-'MM'-'dd'T'HH':'mm'Z'";
        return d.ToString(format, CultureInfo.InvariantCulture);
    }
}
