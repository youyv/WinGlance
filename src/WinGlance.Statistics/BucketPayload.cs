using System.Buffers;
using System.Text;
using System.Text.Json;
using WinGlance.Core;

namespace WinGlance.Statistics;

// Each metric tuple starts with its metric number and presence bits. Common durations and
// exact constant-rate integrals can be reconstructed without storing another JSON number.
internal static class BucketPayload
{
    [Flags]
    private enum Fields { Seconds = 1, Integral = 2, Peak = 4, PeakTime = 8, Bytes = 16, Cpu = 32, Attribution = 64 }

    internal static string Encode(BucketData data, long start, bool system)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("v", 3);
        writer.WriteNumber("o", data.ObservedSeconds);
        writer.WriteStartArray("m");
        foreach (var (metric, value) in data.Metrics.OrderBy(pair => pair.Key))
        {
            if (value.ValidSeconds == 0 && value.Integral == 0 && value.Peak is null && value.PeakUtc is null &&
                value.Bytes is null && value.CpuTicks is null && value.Attribution is null) continue;
            Fields fields = 0;
            if (value.ValidSeconds != data.ObservedSeconds) fields |= Fields.Seconds;
            if (value.Integral != (value.Peak ?? 0) * value.ValidSeconds) fields |= Fields.Integral;
            if (value.Peak.HasValue) fields |= Fields.Peak;
            if (value.PeakUtc.HasValue) fields |= Fields.PeakTime;
            if (value.Bytes.HasValue) fields |= Fields.Bytes;
            if (value.CpuTicks.HasValue) fields |= Fields.Cpu;
            if (value.Attribution is not null) fields |= Fields.Attribution;
            writer.WriteStartArray();
            writer.WriteNumberValue((int)metric);
            writer.WriteNumberValue((int)fields);
            if (fields.HasFlag(Fields.Seconds)) writer.WriteNumberValue(value.ValidSeconds);
            if (fields.HasFlag(Fields.Integral)) writer.WriteNumberValue(value.Integral);
            if (value.Peak is { } peak) writer.WriteNumberValue(peak);
            if (value.PeakUtc is { } at) writer.WriteNumberValue(at.UtcTicks - start);
            if (value.Bytes is { } bytes) writer.WriteNumberValue(bytes);
            if (value.CpuTicks is { } ticks) writer.WriteNumberValue(ticks);
            if (value.Attribution is { } attribution) JsonSerializer.Serialize(writer, attribution, StatisticsJsonContext.Default.SpikeAttribution);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        if (system && data.System is { } details)
        {
            writer.WritePropertyName("s");
            JsonSerializer.Serialize(writer, details, StatisticsJsonContext.Default.BucketSystemData);
        }
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static BucketData Decode(string json, long start, long finish, bool systemEntity = false)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("v", out var version))
        {
            var legacy = root.Deserialize(StatisticsJsonContext.Default.LegacyBucketData) ?? throw new JsonException();
            legacy.EtwStateTicks ??= finish;
            return new() { ObservedSeconds = legacy.ObservedSeconds, Metrics = legacy.Metrics, System = systemEntity ? legacy : null };
        }
        if (version.GetInt32() != 3) throw new JsonException("Unknown statistics payload version.");
        var data = new BucketData();
        if (root.TryGetProperty("s", out var system))
            data.System = system.Deserialize(StatisticsJsonContext.Default.BucketSystemData) ?? throw new JsonException();
        data.ObservedSeconds = root.GetProperty("o").GetDouble();
        foreach (var tuple in root.GetProperty("m").EnumerateArray())
        {
            var metric = (StatisticMetric)tuple[0].GetInt32();
            var fields = (Fields)tuple[1].GetInt32();
            var value = data.Metric(metric);
            int i = 2;
            value.ValidSeconds = fields.HasFlag(Fields.Seconds) ? tuple[i++].GetDouble() : data.ObservedSeconds;
            double? integral = fields.HasFlag(Fields.Integral) ? tuple[i++].GetDouble() : null;
            if (fields.HasFlag(Fields.Peak)) value.Peak = tuple[i++].GetDouble();
            value.Integral = integral ?? (value.Peak ?? 0) * value.ValidSeconds;
            if (fields.HasFlag(Fields.PeakTime)) value.PeakUtc = new(checked(start + tuple[i++].GetInt64()), TimeSpan.Zero);
            if (fields.HasFlag(Fields.Bytes)) value.Bytes = tuple[i++].GetInt64();
            if (fields.HasFlag(Fields.Cpu)) value.CpuTicks = tuple[i++].GetInt64();
            if (fields.HasFlag(Fields.Attribution)) value.Attribution = tuple[i++].Deserialize(StatisticsJsonContext.Default.SpikeAttribution);
            if (i != tuple.GetArrayLength()) throw new JsonException("Invalid statistics metric tuple.");
        }
        return data;
    }
}
