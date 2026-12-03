using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Strapontin.Core;

/// Cache des réponses TMDb, partagé par tous les clients : en mémoire, sur disque (si un dossier est donné), avec une
/// durée de vie par type de requête, et une seule requête en vol pour une même adresse (deux pages qui demandent la
/// même fiche au même moment n'en font qu'une). La clé API ne fait pas partie de la clé du cache et n'est jamais écrite.
public sealed class TMDbCache
{
    public static readonly TMDbCache Shared = new();

    /// Dossier du cache disque. null = mémoire seulement (tests).
    public string? Directory { get; private set; }
    readonly ConcurrentDictionary<string, (DateTime Expires, byte[] Data)> memory = new();
    readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> inflight = new();

    public void SetDirectory(string? dir)
    {
        Directory = dir;
        if (dir != null) System.IO.Directory.CreateDirectory(dir);
    }

    public void Clear()
    {
        memory.Clear();
        if (Directory is { } d)
        {
            try { System.IO.Directory.Delete(d, true); } catch { }
            SetDirectory(d);
        }
    }

    /// La réponse pour `key`, depuis le cache si elle est encore fraîche, sinon via `fetch` (une seule fois en vol).
    public async Task<byte[]> Data(string key, TimeSpan ttl, Func<Task<byte[]>> fetch)
    {
        var now = DateTime.UtcNow;
        if (memory.TryGetValue(key, out var hit) && hit.Expires > now) return hit.Data;
        if (FilePath(key) is { } file && File.Exists(file))
        {
            var modified = File.GetLastWriteTimeUtc(file);
            if (modified + ttl > now)
            {
                try
                {
                    var data = await File.ReadAllBytesAsync(file);
                    memory[key] = (modified + ttl, data);
                    return data;
                }
                catch { }
            }
        }
        var lazy = inflight.GetOrAdd(key, _ => new Lazy<Task<byte[]>>(fetch));
        try
        {
            var data = await lazy.Value;
            memory[key] = (now + ttl, data);
            if (memory.Count > 600)
                foreach (var kv in memory.Where(kv => kv.Value.Expires <= now).ToList()) memory.TryRemove(kv.Key, out _);
            if (FilePath(key) is { } f)
            {
                try { await File.WriteAllBytesAsync(f, data); } catch { }
            }
            return data;
        }
        finally { inflight.TryRemove(key, out _); }
    }

    string? FilePath(string key)
    {
        if (Directory is not { } d) return null;
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(d, name + ".json");
    }
}
