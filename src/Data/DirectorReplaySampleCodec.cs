using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace VSDirector.Data;

/// <summary>Each segment starts from a default pose. Objects contain changed fields,
/// including explicit clears. Sample timestamps live in the seek index.</summary>
internal static class DirectorReplaySampleCodec
{
    private static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonPropertyInfo[] Fields = Options.GetTypeInfo(typeof(DirectorReplayActorSample)).Properties
        .Where(p => p.Name != nameof(DirectorReplayActorSample.TimeSeconds)).ToArray();
    private static readonly Dictionary<string, JsonPropertyInfo> ByName = Fields.ToDictionary(p => p.Name);
    private static readonly JsonPropertyInfo[] AnimationFields = Options.GetTypeInfo(typeof(DirectorReplayAnimationSample)).Properties.ToArray();
    private static readonly DirectorReplayActorSample Defaults = new();
    private static readonly long[] DefaultSizes = Fields.Select(field =>
        (long)System.Text.Encoding.UTF8.GetByteCount(field.Name) + 3
        + JsonSerializer.SerializeToUtf8Bytes(field.Get!(Defaults), field.PropertyType, Options).Length).ToArray();

    internal static long Write(Stream output, DirectorReplayActorSample[] samples)
    {
        using var writer = new Utf8JsonWriter(output);
        var previous = new object?[Fields.Length];
        for (int j = 0; j < Fields.Length; j++) previous[j] = Fields[j].Get!(Defaults);
        var sizes = (long[])DefaultSizes.Clone();
        long expanded = 0;
        writer.WriteStartArray();
        for (int i = 0; i < samples.Length; i++)
        {
            writer.WriteStartObject();
            for (int j = 0; j < Fields.Length; j++)
            {
                var field = Fields[j];
                object? value = field.Get!(samples[i]);
                if (!Equal(previous[j], value))
                {
                    long start = writer.BytesCommitted + writer.BytesPending;
                    writer.WritePropertyName(field.Name);
                    JsonSerializer.Serialize(writer, value, field.PropertyType, Options);
                    sizes[j] = writer.BytesCommitted + writer.BytesPending - start;
                    previous[j] = value;
                }
                expanded += sizes[j];
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        return expanded;
    }

    private static bool Equal(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        return (a, b) switch
        {
            (double x, double y) => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y),
            (float x, float y) => BitConverter.SingleToInt32Bits(x) == BitConverter.SingleToInt32Bits(y),
            (byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y),
            (List<byte[]> x, List<byte[]> y) => ByteListsEqual(x, y),
            (List<string> x, List<string> y) => StringListsEqual(x, y),
            (List<DirectorReplayAnimationSample> x, List<DirectorReplayAnimationSample> y) => AnimationsEqual(x, y),
            (Dictionary<string, float> x, Dictionary<string, float> y) => FloatDictionariesEqual(x, y),
            (Dictionary<string, int> x, Dictionary<string, int> y) => IntDictionariesEqual(x, y),
            _ => Equals(a, b)
        };
    }

    private static bool AnimationsEqual(List<DirectorReplayAnimationSample> left, List<DirectorReplayAnimationSample> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (ReferenceEquals(left[i], right[i])) continue;
            if (left[i] is null || right[i] is null) return false;
            foreach (var field in AnimationFields)
                if (!Equal(field.Get!(left[i]), field.Get!(right[i]))) return false;
        }
        return true;
    }

    private static bool ByteListsEqual(List<byte[]> left, List<byte[]> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!ReferenceEquals(left[i], right[i]) && (left[i] is null || right[i] is null || !left[i].AsSpan().SequenceEqual(right[i]))) return false;
        return true;
    }

    private static bool StringListsEqual(List<string> left, List<string> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }

    // Preserve enumeration order and bitwise float comparisons from the original codec.
    private static bool FloatDictionariesEqual(Dictionary<string, float> left, Dictionary<string, float> right)
    {
        if (left.Count != right.Count) return false;
        using var a = left.GetEnumerator();
        using var b = right.GetEnumerator();
        while (a.MoveNext() && b.MoveNext())
            if (a.Current.Key != b.Current.Key || BitConverter.SingleToInt32Bits(a.Current.Value) != BitConverter.SingleToInt32Bits(b.Current.Value)) return false;
        return true;
    }

    private static bool IntDictionariesEqual(Dictionary<string, int> left, Dictionary<string, int> right)
    {
        if (left.Count != right.Count) return false;
        using var a = left.GetEnumerator();
        using var b = right.GetEnumerator();
        while (a.MoveNext() && b.MoveNext())
            if (a.Current.Key != b.Current.Key || a.Current.Value != b.Current.Value) return false;
        return true;
    }

    internal static DirectorReplayActorSample[] Read(Stream stream, double[] times)
    {
        using var json = JsonDocument.Parse(stream);
        if (json.RootElement.GetArrayLength() != times.Length || times.Length == 0)
            throw new InvalidDataException("Replay segment length differs from its time index.");
        var result = new DirectorReplayActorSample[times.Length];
        int i = 0;
        foreach (var row in json.RootElement.EnumerateArray())
        {
            var sample = i == 0 ? new DirectorReplayActorSample() : result[i - 1].DeepClone();
            foreach (var field in row.EnumerateObject())
            {
                if (!ByName.TryGetValue(field.Name, out var property))
                    throw new InvalidDataException("Unknown replay sample field: " + field.Name);
                property.Set!(sample, field.Value.Deserialize(property.PropertyType, Options));
            }
            sample.TimeSeconds = times[i];
            result[i++] = sample;
        }
        return result;
    }
}
