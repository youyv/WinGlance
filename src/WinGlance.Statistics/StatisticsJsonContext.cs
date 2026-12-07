using System.Text.Json.Serialization;

namespace WinGlance.Statistics;

[JsonSerializable(typeof(BucketSystemData))]
[JsonSerializable(typeof(BucketData))]
[JsonSerializable(typeof(LegacyBucketData))]
[JsonSerializable(typeof(WinGlance.Core.SpikeAttribution))]
[JsonSerializable(typeof(ApplicationEntry))]
[JsonSerializable(typeof(ApplicationMetadata))]
internal partial class StatisticsJsonContext : JsonSerializerContext;
