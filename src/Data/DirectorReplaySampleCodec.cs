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
    private static readonly JsonPropertyInfo[] CompactFields = Fields
        .Where(p => p.Name != nameof(DirectorReplayActorSample.AnimationStates)).ToArray();
    private static readonly JsonPropertyInfo[] DetailFields = CompactFields
        .Where(p => p.Name is not (nameof(DirectorReplayActorSample.X) or nameof(DirectorReplayActorSample.Y)
            or nameof(DirectorReplayActorSample.Z) or nameof(DirectorReplayActorSample.Dimension))).ToArray();
    private static readonly JsonPropertyInfo[] PositionOnlyDetailFields = DetailFields
        .Where(p => p.Name is not (nameof(DirectorReplayActorSample.RightHandItem)
            or nameof(DirectorReplayActorSample.LeftHandItem)
            or nameof(DirectorReplayActorSample.EquipmentItems)
            or nameof(DirectorReplayActorSample.BackpackItems))).ToArray();
    private static readonly Dictionary<string, JsonPropertyInfo> CompactByName = CompactFields.ToDictionary(p => p.Name);
    private static readonly JsonPropertyInfo[] AnimationFields = Options.GetTypeInfo(typeof(DirectorReplayAnimationSample)).Properties.ToArray();
    private static readonly AnimationDefinitionComparer DefinitionComparer = new();
    private static readonly DirectorReplayActorSample Defaults = new();
    private static readonly long[] DefaultSizes = Fields.Select(field =>
        (long)System.Text.Encoding.UTF8.GetByteCount(field.Name) + 3
        + JsonSerializer.SerializeToUtf8Bytes(field.Get!(Defaults), field.PropertyType, Options).Length).ToArray();
    private static readonly DeltaLayout CompactLayout = new(CompactFields);
    private static readonly DeltaLayout DetailLayout = new(DetailFields);
    private static readonly DeltaLayout WithoutItemsLayout = new(PositionOnlyDetailFields);

    // Resolve the ordered JSON fields once. The numeric getters used by
    // JsonPropertyInfo.Get box even unchanged values on every sample.
    private delegate bool WriteChange(Utf8JsonWriter writer, DirectorReplayActorSample before, DirectorReplayActorSample after);

    private sealed class DeltaLayout(JsonPropertyInfo[] fields)
    {
        internal readonly WriteChange[] Writers = fields.Select(BindWriter).ToArray();
        internal readonly long[] Sizes = fields.Select(field => DefaultSizes[Array.IndexOf(Fields, field)]).ToArray();
    }

    private static WriteChange BindWriter(JsonPropertyInfo field)
    {
        JsonEncodedText name = JsonEncodedText.Encode(field.Name);
        if (field.AttributeProvider is System.Reflection.PropertyInfo { GetMethod: { } getter })
        {
            WriteChange Scalar<T>(Func<T, T, bool> equal, Action<Utf8JsonWriter, JsonEncodedText, T> write)
            {
                var read = getter.CreateDelegate<Func<DirectorReplayActorSample, T>>();
                return (writer, before, after) =>
                {
                    T value = read(after);
                    if (equal(read(before), value)) return false;
                    write(writer, name, value);
                    return true;
                };
            }

            if (field.PropertyType == typeof(double))
                return Scalar<double>(static (a, b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
                    static (w, key, value) => w.WriteNumber(key, value));
            if (field.PropertyType == typeof(float))
                return Scalar<float>(FloatEqual, static (w, key, value) => w.WriteNumber(key, value));
            if (field.PropertyType == typeof(long))
                return Scalar<long>(static (a, b) => a == b, static (w, key, value) => w.WriteNumber(key, value));
            if (field.PropertyType == typeof(int))
                return Scalar<int>(static (a, b) => a == b, static (w, key, value) => w.WriteNumber(key, value));
            if (field.PropertyType == typeof(bool))
                return Scalar<bool>(static (a, b) => a == b, static (w, key, value) => w.WriteBoolean(key, value));
        }
        // Keep the existing list/byte equality and serializer for reference
        // types, and a compatible fallback for any future field.
        return (writer, before, after) =>
        {
            object? value = field.Get!(after);
            if (Equal(field.Get!(before), value)) return false;
            writer.WritePropertyName(name);
            JsonSerializer.Serialize(writer, value, field.PropertyType, Options);
            return true;
        };
    }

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

    /// <summary>
    /// Writes a compact segment. Animation definitions are stored once per segment and
    /// samples carry a definition index plus their changing playback values. Segment
    /// boundaries remain self-contained, so seeking never needs an earlier page.
    /// </summary>
    internal static long WriteCompact(Stream output, DirectorReplayActorSample[] samples,
        bool omitPosition = false, bool omitItems = false)
    {
        var definitionIds = new Dictionary<DirectorReplayAnimationSample, int>(DefinitionComparer);
        var definitions = new List<DirectorReplayAnimationSample>();
        for (int i = 0; i < samples.Length; i++)
        {
            List<DirectorReplayAnimationSample>? states = samples[i].AnimationStates;
            if (states is null) continue;
            for (int j = 0; j < states.Count; j++)
            {
                DirectorReplayAnimationSample? state = states[j];
                if (state is null || definitionIds.ContainsKey(state)) continue;
                var frozen = CloneDefinition(state);
                int id = definitions.Count;
                definitions.Add(frozen);
                definitionIds.Add(frozen, id);
            }
        }
        var definitionSizes = new int[definitions.Count];
        for (int i = 0; i < definitions.Count; i++)
            definitionSizes[i] = JsonSerializer.SerializeToUtf8Bytes(definitions[i], Options).Length;

        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WritePropertyName("d");
        writer.WriteStartArray();
        for (int i = 0; i < definitions.Count; i++) WriteDefinition(writer, definitions[i]);
        writer.WriteEndArray();
        writer.WritePropertyName("s");
        writer.WriteStartArray();

        var layout = omitItems ? WithoutItemsLayout : omitPosition ? DetailLayout : CompactLayout;
        var sizes = (long[])layout.Sizes.Clone();
        int previousAnimationKind = 0; // Empty lists are the default sample value.
        long expanded = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            writer.WriteStartObject();
            var previous = i == 0 ? Defaults : samples[i - 1];
            for (int j = 0; j < layout.Writers.Length; j++)
            {
                long start = writer.BytesCommitted + writer.BytesPending;
                if (layout.Writers[j](writer, previous, samples[i]))
                    sizes[j] = writer.BytesCommitted + writer.BytesPending - start;
                expanded += sizes[j];
            }

            List<DirectorReplayAnimationSample>? animations = samples[i].AnimationStates;
            int animationKind = animations is null ? 2 : animations.Count == 0 ? 0 : 1;
            if (animationKind != 0 || animationKind != previousAnimationKind)
            {
                writer.WritePropertyName("a");
                if (animations is null) writer.WriteNullValue();
                else
                {
                    writer.WriteStartArray();
                    for (int j = 0; j < animations.Count; j++)
                    {
                        DirectorReplayAnimationSample? state = animations[j];
                        if (state is null) { writer.WriteNullValue(); expanded += 4; continue; }
                        writer.WriteStartArray();
                        writer.WriteNumberValue(definitionIds[state]);
                        writer.WriteNumberValue(state.Progress);
                        if (state.RecordedFrame is { } recordedFrame) writer.WriteNumberValue(recordedFrame); else writer.WriteNullValue();
                        writer.WriteNumberValue(state.EasingFactor);
                        writer.WriteNumberValue(state.BlendedWeight);
                        writer.WriteNumberValue(state.Iterations);
                        writer.WriteBooleanValue(state.IsActive);
                        writer.WriteBooleanValue(state.IsRunning);
                        writer.WriteBooleanValue(state.NowPlaying);
                        writer.WriteBooleanValue(state.ShouldRewind);
                        writer.WriteBooleanValue(state.ShouldPlayTillEnd);
                        writer.WriteNumberValue(state.Weight);
                        writer.WriteEndArray();
                        // Account for the reconstructed object graph when sizing the page cache.
                        // Definitions contain the strings and element maps repeated by each sample.
                        expanded += definitionSizes[definitionIds[state]] + 128;
                    }
                    writer.WriteEndArray();
                }
            }
            expanded += animationKind == 2 ? 4 : animationKind == 0 ? 2 : 0;
            previousAnimationKind = animationKind;
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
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

    internal static DirectorReplayActorSample[] ReadCompact(Stream stream, double[] times)
    {
        using var json = JsonDocument.Parse(stream);
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("d", out JsonElement definitionRows)
            || !root.TryGetProperty("s", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() != times.Length || times.Length == 0)
            throw new InvalidDataException("Invalid compact replay segment.");

        var definitions = new DirectorReplayAnimationSample[definitionRows.GetArrayLength()];
        int definitionIndex = 0;
        foreach (JsonElement row in definitionRows.EnumerateArray()) definitions[definitionIndex++] = ReadDefinition(row);

        var result = new DirectorReplayActorSample[times.Length];
        int i = 0;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid compact replay sample.");
            bool hasAnimationOverride = row.TryGetProperty("a", out JsonElement animationOverride);
            var sample = i == 0 ? new DirectorReplayActorSample()
                : result[i - 1].DeepClone(includeAnimationStates: !hasAnimationOverride);
            foreach (var field in row.EnumerateObject())
            {
                if (field.NameEquals("a")) sample.AnimationStates = ReadAnimationStates(animationOverride, definitions)!;
                else if (!CompactByName.TryGetValue(field.Name, out var property))
                    throw new InvalidDataException("Unknown compact replay sample field: " + field.Name);
                else property.Set!(sample, field.Value.Deserialize(property.PropertyType, Options));
            }
            sample.TimeSeconds = times[i];
            result[i++] = sample;
        }
        return result;
    }

    private static List<DirectorReplayAnimationSample>? ReadAnimationStates(JsonElement value, DirectorReplayAnimationSample[] definitions)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid compact animation state list.");
        var result = new List<DirectorReplayAnimationSample>(value.GetArrayLength());
        foreach (JsonElement row in value.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Null) { result.Add(null!); continue; }
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 12)
                throw new InvalidDataException("Invalid compact animation state.");
            int id = row[0].GetInt32();
            if ((uint)id >= (uint)definitions.Length) throw new InvalidDataException("Invalid compact animation definition index.");
            var state = CloneDefinition(definitions[id]);
            state.Progress = row[1].GetSingle();
            state.RecordedFrame = row[2].ValueKind == JsonValueKind.Null ? null : row[2].GetSingle();
            state.EasingFactor = row[3].GetSingle();
            state.BlendedWeight = row[4].GetSingle();
            state.Iterations = row[5].GetInt32();
            state.IsActive = row[6].GetBoolean();
            state.IsRunning = row[7].GetBoolean();
            state.NowPlaying = row[8].GetBoolean();
            state.ShouldRewind = row[9].GetBoolean();
            state.ShouldPlayTillEnd = row[10].GetBoolean();
            state.Weight = row[11].GetSingle();
            result.Add(state);
        }
        return result;
    }

    private static DirectorReplayAnimationSample ReadDefinition(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 8)
            throw new InvalidDataException("Invalid compact animation definition.");
        return new DirectorReplayAnimationSample
        {
            Code = row[0].GetString() ?? string.Empty,
            StateCode = row[1].GetString() ?? string.Empty,
            AnimationSpeed = row[2].GetSingle(),
            EaseInSpeed = row[3].GetSingle(),
            EaseOutSpeed = row[4].GetSingle(),
            BlendMode = row[5].GetInt32(),
            ElementWeights = row[6].Deserialize<Dictionary<string, float>>(Options) ?? new(StringComparer.OrdinalIgnoreCase),
            ElementBlendModes = row[7].Deserialize<Dictionary<string, int>>(Options) ?? new(StringComparer.OrdinalIgnoreCase)
        };
    }

    private static void WriteDefinition(Utf8JsonWriter writer, DirectorReplayAnimationSample state)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(state.Code);
        writer.WriteStringValue(state.StateCode);
        writer.WriteNumberValue(state.AnimationSpeed);
        writer.WriteNumberValue(state.EaseInSpeed);
        writer.WriteNumberValue(state.EaseOutSpeed);
        writer.WriteNumberValue(state.BlendMode);
        JsonSerializer.Serialize(writer, state.ElementWeights, Options);
        JsonSerializer.Serialize(writer, state.ElementBlendModes, Options);
        writer.WriteEndArray();
    }

    private static DirectorReplayAnimationSample CloneDefinition(DirectorReplayAnimationSample source)
    {
        var result = new DirectorReplayAnimationSample
        {
            Code = source.Code,
            StateCode = source.StateCode,
            AnimationSpeed = source.AnimationSpeed,
            EaseInSpeed = source.EaseInSpeed,
            EaseOutSpeed = source.EaseOutSpeed,
            BlendMode = source.BlendMode,
            ElementWeights = CloneDictionary(source.ElementWeights),
            ElementBlendModes = CloneDictionary(source.ElementBlendModes)
        };
        return result;
    }

    private static Dictionary<string, TValue> CloneDictionary<TValue>(Dictionary<string, TValue> source)
        => new(source, source.Comparer);

    private static bool FloatEqual(float a, float b)
        => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private sealed class AnimationDefinitionComparer : IEqualityComparer<DirectorReplayAnimationSample>
    {
        public bool Equals(DirectorReplayAnimationSample? a, DirectorReplayAnimationSample? b)
            => ReferenceEquals(a, b) || a is not null && b is not null
                && string.Equals(a.Code, b.Code, StringComparison.Ordinal)
                && string.Equals(a.StateCode, b.StateCode, StringComparison.Ordinal)
                && FloatEqual(a.AnimationSpeed, b.AnimationSpeed)
                && FloatEqual(a.EaseInSpeed, b.EaseInSpeed) && FloatEqual(a.EaseOutSpeed, b.EaseOutSpeed)
                && a.BlendMode == b.BlendMode && FloatDictionariesEqual(a.ElementWeights, b.ElementWeights)
                && IntDictionariesEqual(a.ElementBlendModes, b.ElementBlendModes);

        public int GetHashCode(DirectorReplayAnimationSample state)
        {
            var hash = new HashCode();
            hash.Add(state.Code, StringComparer.Ordinal);
            hash.Add(state.StateCode, StringComparer.Ordinal);
            hash.Add(BitConverter.SingleToInt32Bits(state.AnimationSpeed));
            hash.Add(BitConverter.SingleToInt32Bits(state.EaseInSpeed));
            hash.Add(BitConverter.SingleToInt32Bits(state.EaseOutSpeed));
            hash.Add(state.BlendMode);
            foreach (var item in state.ElementWeights)
            {
                hash.Add(item.Key, StringComparer.Ordinal);
                hash.Add(BitConverter.SingleToInt32Bits(item.Value));
            }
            foreach (var item in state.ElementBlendModes)
            {
                hash.Add(item.Key, StringComparer.Ordinal);
                hash.Add(item.Value);
            }
            return hash.ToHashCode();
        }
    }
}
