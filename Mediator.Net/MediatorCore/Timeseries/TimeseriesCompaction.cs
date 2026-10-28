// Licensed to ifak e.V. under one or more agreements.
// ifak e.V. licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ifak.Fast.Mediator.Timeseries;

/// <summary>
/// Compact storage representation for values of DataType.Timeseries (array of TimeseriesEntry).
/// Equidistant series are stored as start time + interval + values:
///   constant values: {"s":"2026-09-14T17:10Z","i":"5min","n":24,"v":0}
///   varying values:  {"s":"2026-09-14T17:10Z","i":"5min","v":[1.2,3.4,null]}
/// All other values are stored unchanged. Entry values are copied as raw JSON text
/// (System.Text.Json GetRawText) so that compaction is lossless.
/// </summary>
public static class TimeseriesCompaction
{
    public static DataValue Encode(DataValue value) {

        if (!value.IsArray) return value;

        try {
            using JsonDocument doc = JsonDocument.Parse(value.JSON);
            JsonElement array = doc.RootElement;
            int count = array.GetArrayLength();
            if (count < 2) return value;

            var times = new long[count];
            var values = new string[count];
            int k = 0;
            foreach (JsonElement entry in array.EnumerateArray()) {
                if (!TryReadEntry(entry, out times[k], out values[k])) return value;
                k += 1;
            }

            long interval = times[1] - times[0];
            if (interval <= 0) return value;

            bool allEqual = true;
            for (k = 1; k < count; ++k) {
                if (times[k] - times[k - 1] != interval) return value;
                if (allEqual && values[k] != values[0]) {
                    allEqual = false;
                }
            }

            // Raw values come from GetRawText of the parsed document, so they need no validation:
            const bool skipValidation = true;
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer)) {
                writer.WriteStartObject();
                writer.WriteString("s", FormatTimestamp(Timestamp.FromJavaTicks(times[0])));
                writer.WriteString("i", Duration.FromMilliseconds(interval).ToString().Replace(" ", ""));
                if (allEqual) {
                    writer.WriteNumber("n", count);
                    writer.WritePropertyName("v");
                    writer.WriteRawValue(values[0], skipValidation);
                }
                else {
                    writer.WriteStartArray("v");
                    foreach (string v in values) {
                        writer.WriteRawValue(v, skipValidation);
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            return DataValue.FromJSON(Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        catch (Exception) {
            // e.g. invalid JSON or NaN/Infinity literals, which System.Text.Json rejects
            return value;
        }
    }

    // Accepts only entries that TimeseriesEntryConverter would read without losing information:
    // an object with exactly the properties "Time" (ISO 8601 string or Java ticks) and "Value".
    private static bool TryReadEntry(JsonElement entry, out long time, out string value) {
        time = 0;
        value = "";
        if (entry.ValueKind != JsonValueKind.Object) return false;

        bool hasTime = false;
        bool hasValue = false;
        foreach (JsonProperty prop in entry.EnumerateObject()) {
            if (prop.Name == "Time" && !hasTime) {
                JsonElement t = prop.Value;
                if (t.ValueKind == JsonValueKind.String) {
                    time = Timestamp.FromISO8601(t.GetString()!).JavaTicks;
                }
                else if (t.ValueKind != JsonValueKind.Number || !t.TryGetInt64(out time)) {
                    return false;
                }
                hasTime = true;
            }
            else if (prop.Name == "Value" && !hasValue) {
                value = prop.Value.GetRawText();
                hasValue = true;
            }
            else {
                return false;
            }
        }
        return hasTime && hasValue;
    }

    public static DataValue Decode(DataValue value) {

        if (!value.IsObject) return value;

        try {
            using JsonDocument doc = JsonDocument.Parse(value.JSON);
            JsonElement obj = doc.RootElement;
            if (!obj.TryGetProperty("s", out JsonElement sElem) || sElem.ValueKind != JsonValueKind.String ||
                !obj.TryGetProperty("i", out JsonElement iElem) || iElem.ValueKind != JsonValueKind.String ||
                !obj.TryGetProperty("v", out JsonElement vElem)) {
                return value;
            }

            Timestamp start = Timestamp.FromISO8601(sElem.GetString()!);
            long interval = Duration.Parse(iElem.GetString()!).TotalMilliseconds;

            TimeseriesEntry[] entries;
            if (obj.TryGetProperty("n", out JsonElement nElem)) {
                int n = nElem.GetInt32();
                DataValue v = DataValue.FromJSON(vElem.GetRawText());
                entries = new TimeseriesEntry[n];
                for (int k = 0; k < n; ++k) {
                    entries[k] = new TimeseriesEntry(Timestamp.FromJavaTicks(start.JavaTicks + k * interval), v);
                }
            }
            else if (vElem.ValueKind == JsonValueKind.Array) {
                entries = new TimeseriesEntry[vElem.GetArrayLength()];
                int k = 0;
                foreach (JsonElement item in vElem.EnumerateArray()) {
                    entries[k] = new TimeseriesEntry(Timestamp.FromJavaTicks(start.JavaTicks + k * interval), DataValue.FromJSON(item.GetRawText()));
                    k += 1;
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
