using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

// Preserve the app's field-based data contracts and numeric/array conventions.
// Incoming JSON never selects a CLR type. Readers control their own size limits.
internal sealed class JuboJson
{
    internal int MaxJsonLength { get; set; } = 2097152;
    internal int RecursionLimit { get; set; } = 100;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, JsonSerializerOptions> Cache = new();

    private JsonSerializerOptions Options => Cache.GetOrAdd(RecursionLimit, depth =>
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info => {
            if (info.Kind == JsonTypeInfoKind.Object && info.CreateObject == null && !info.Type.IsAbstract &&
                info.Type.GetConstructor(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null) != null)
                info.CreateObject = () => Activator.CreateInstance(info.Type, true);
        });
        var options = new JsonSerializerOptions {
            IncludeFields = true, PropertyNameCaseInsensitive = true, MaxDepth = depth,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            TypeInfoResolver = resolver, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        options.Converters.Add(new ObjectValues());
        return options;
    });

    private sealed class ObjectValues : JsonConverter<object>
    {
        public override object Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String: return reader.GetString();
                case JsonTokenType.True: return true;
                case JsonTokenType.False: return false;
                case JsonTokenType.Null: return null;
                case JsonTokenType.Number:
                    if (reader.TryGetInt32(out int small)) return small;
                    if (reader.TryGetInt64(out long number)) return number;
                    if (reader.TryGetDecimal(out decimal exact)) return exact;
                    return reader.GetDouble();
                case JsonTokenType.StartArray:
                    var items = new List<object>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) items.Add(Read(ref reader, type, options));
                    if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException();
                    return items.ToArray();
                case JsonTokenType.StartObject:
                    var map = new Dictionary<string,object>(StringComparer.Ordinal);
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                        string key = reader.GetString();
                        if (!reader.Read()) throw new JsonException();
                        map[key] = Read(ref reader, type, options);
                    }
                    if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException();
                    return map;
                default: throw new JsonException();
            }
        }
        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            if (value.GetType() == typeof(object)) { writer.WriteStartObject(); writer.WriteEndObject(); return; }
            JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }

    private string Checked(string json)
    {
        if (json == null || json.Length > MaxJsonLength) throw new ArgumentException("JSON 内容为空或过大。");
        return json;
    }
    internal T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(Checked(json), Options);
    internal object DeserializeObject(string json) => Deserialize<object>(json);
    internal string Serialize(object value) => Checked(JsonSerializer.Serialize(value, Options));
}
