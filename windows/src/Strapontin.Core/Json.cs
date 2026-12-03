using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Strapontin.Core;

/// Options JSON communes : clés en camelCase et énumérations en texte (« movie », « notFound »), comme les fichiers
/// écrits par la version Mac.
public static class Json
{
    public static readonly JsonSerializerOptions Options = Make(indented: false);
    public static readonly JsonSerializerOptions Pretty = Make(indented: true);

    static JsonSerializerOptions Make(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    public static string Serialize<T>(T value, bool pretty = false) => JsonSerializer.Serialize(value, pretty ? Pretty : Options);
    public static T? Deserialize<T>(string s) => JsonSerializer.Deserialize<T>(s, Options);

    /// Lit un fichier JSON ; null s'il manque ou s'il est illisible (jamais d'exception au démarrage).
    public static T? Load<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null; }
        catch { return null; }
    }

    /// Écrit de façon atomique (fichier temporaire puis remplacement).
    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Pretty));
        File.Move(tmp, path, overwrite: true);
    }

    public static JsonNode? ParseNode(string s)
    {
        try { return JsonNode.Parse(s); } catch { return null; }
    }
}

/// Accès tolérants à un JsonNode : l'équivalent des `as? String`, `as? Int` de la version Mac.
public static class JsonNodeExt
{
    public static string? Str(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(this JsonNode? n, string key)
    {
        if (n is not JsonObject o || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < int.MaxValue) return (int)d;
        return null;
    }

    public static long? Long(this JsonNode? n, string key)
    {
        if (n is not JsonObject o || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d)) return (long)d;
        return null;
    }

    public static double? Dbl(this JsonNode? n, string key)
    {
        if (n is not JsonObject o || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        return null;
    }

    public static bool? Bool(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static JsonObject? Obj(this JsonNode? n, string key) => n is JsonObject o ? o[key] as JsonObject : null;

    public static List<JsonObject> Objs(this JsonNode? n, string key) =>
        n is JsonObject o && o[key] is JsonArray a ? a.OfType<JsonObject>().ToList() : [];

    public static List<int> Ints(this JsonNode? n, string key) =>
        n is JsonObject o && o[key] is JsonArray a
            ? a.Select(x => x is JsonValue v && v.TryGetValue<int>(out var i) ? (int?)i : null).OfType<int>().ToList()
            : [];

    public static int? FirstInt(this JsonNode? n, string key) => n.Ints(key) is { Count: > 0 } l ? l[0] : null;

    /// Valeur d'un JSON brut sans échappement ni guillemets (nombres, chaînes, booléens).
    public static string? AsText(this JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => null,
    };
}
