using System.Text.Json;
using System.Text.Json.Nodes;
using Strapontin.Core;

namespace Strapontin.Services;

/// Petites valeurs retenues d'une session à l'autre (l'équivalent d'UserDefaults sur Mac) : préférences par titre,
/// choix de qualité d'une chaîne, pays d'« En direct »… Un seul fichier, defaults.json, mêmes clés que le Mac.
public static class Defaults
{
    static readonly string FilePath = AppPaths.File("defaults.json");
    static readonly Lock Gate = new();
    static readonly JsonObject Values = Json.Load<JsonObject>(FilePath) ?? [];

    public static T? Get<T>(string key)
    {
        lock (Gate)
        {
            if (Values[key] is not { } n) return default;
            try { return n.Deserialize<T>(Json.Options); } catch { return default; }
        }
    }

    public static bool Has(string key) { lock (Gate) return Values.ContainsKey(key); }

    public static void Set<T>(string key, T? value)
    {
        lock (Gate)
        {
            if (value is null) Values.Remove(key);
            else Values[key] = JsonSerializer.SerializeToNode(value, Json.Options);
            try { Json.Save(FilePath, Values); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static void Remove(string key) => Set<object>(key, null);
}
