using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Strapontin.Core;

/// Un torrent du moteur (vocabulaire d'états de qBittorrent, Transmission y est traduit).
public sealed record Torrent(string Hash, string Name, double Progress, string State, long Dlspeed, long Eta, long Size,
                             string SavePath, string ContentPath, double AddedOn)
{
    public string Id => Hash;

    static readonly HashSet<string> DoneStates = ["uploading", "stalledUP", "pausedUP", "stoppedUP", "queuedUP", "forcedUP"];
    public bool IsDone => Progress >= 1 && DoneStates.Contains(State);

    static readonly Dictionary<string, string> Labels = new()
    {
        ["downloading"] = "Téléchargement", ["stalledDL"] = "En attente de sources", ["metaDL"] = "Métadonnées",
        ["forcedDL"] = "Téléchargement", ["pausedDL"] = "En pause", ["stoppedDL"] = "En pause", ["queuedDL"] = "En file",
        ["checkingDL"] = "Vérification", ["uploading"] = "Terminé · partage", ["stalledUP"] = "Terminé",
        ["pausedUP"] = "Terminé", ["stoppedUP"] = "Terminé", ["queuedUP"] = "Terminé", ["forcedUP"] = "Terminé · partage",
        ["checkingUP"] = "Vérification", ["error"] = "Erreur", ["missingFiles"] = "Fichiers manquants",
        ["moving"] = "Déplacement",
    };
    public string StateLabel => Labels.GetValueOrDefault(State, State);
}

/// Ce dont Strapontin a besoin d'un client BitTorrent. Deux implémentations :
/// `TransmissionClient` (moteur intégré, par défaut) et `QbitClient` (qBittorrent déjà installé).
public interface ITorrentClient
{
    Task<string> Version();
    Task<List<Torrent>> Torrents();
    Task Add(TorrentPayload payload, string? savePath, bool paused = false);
    Task Pause(IEnumerable<string> hashes);
    Task Resume(IEnumerable<string> hashes);
    Task Delete(IEnumerable<string> hashes, bool deleteFiles);
}

public static class TorrentClientExt
{
    /// Glisser-déposer : un .torrent sur le disque.
    public static async Task AddFile(this ITorrentClient c, string path, string? savePath) =>
        await c.Add(new TorrentPayload.File(await File.ReadAllBytesAsync(path), Path.GetFileName(path)), savePath);

    public static async Task AddMagnets(this ITorrentClient c, IEnumerable<string> magnets, string? savePath)
    {
        foreach (var m in magnets) await c.Add(new TorrentPayload.MagnetLink(m), savePath);
    }

    public static async Task<HashSet<string>> KnownHashes(this ITorrentClient c) =>
        (await c.Torrents()).Select(t => t.Hash.ToLowerInvariant()).ToHashSet();
}

public static class TorrentPayloadExt
{
    /// Empreinte du torrent (SHA-1 du dictionnaire « info »), en hexadécimal minuscule : c'est l'identifiant
    /// que les moteurs affichent. Sert à retrouver la progression d'un envoi même quand l'indexeur ne la donne pas.
    public static string? InfoHash(this TorrentPayload p) => p switch
    {
        TorrentPayload.File f => InfoHashOfTorrent(f.Data),
        TorrentPayload.MagnetLink m => InfoHashOfMagnet(m.Uri),
        _ => null,
    };

    public static string? InfoHashOfTorrent(byte[] b)
    {
        if (b.Length == 0 || b[0] != (byte)'d') return null;
        var i = 1;
        while (i < b.Length && b[i] != (byte)'e')
        {
            if (Bencode.String(b, ref i) is not { } key) return null;
            var start = i;
            if (!Bencode.Skip(b, ref i)) return null;
            if (key.AsSpan().SequenceEqual("info"u8))
                return Convert.ToHexStringLower(SHA1.HashData(b.AsSpan(start, i - start)));
        }
        return null;
    }

    public static string? InfoHashOfMagnet(string magnet)
    {
        var at = magnet.IndexOf("urn:btih:", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var v = new string(magnet[(at + 9)..].TakeWhile(char.IsLetterOrDigit).ToArray());
        if (v.Length == 40) return v.ToLowerInvariant();
        if (v.Length != 32) return null;
        // forme base32 (32 caractères) → hexadécimal
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        int bits = 0, value = 0;
        var sb = new StringBuilder();
        foreach (var c in v.ToUpperInvariant())
        {
            var n = alphabet.IndexOf(c);
            if (n < 0) return null;
            value = (value << 5) | n;
            bits += 5;
            if (bits >= 8) { bits -= 8; sb.Append(((value >> bits) & 0xff).ToString("x2")); }
        }
        return sb.ToString();
    }
}

/// Lecture minimale du format bencode des .torrent (juste de quoi trouver le dictionnaire « info »).
internal static class Bencode
{
    public static byte[]? String(byte[] b, ref int i)
    {
        var len = 0;
        while (i < b.Length && b[i] >= 48 && b[i] <= 57) { len = len * 10 + (b[i] - 48); i++; }
        if (i >= b.Length || b[i] != (byte)':' || i + 1 + len > b.Length) return null;
        var s = b.AsSpan(i + 1, len).ToArray();
        i += 1 + len;
        return s;
    }

    public static bool Skip(byte[] b, ref int i)
    {
        if (i >= b.Length) return false;
        switch (b[i])
        {
            case (byte)'i':
            {
                var e = Array.IndexOf(b, (byte)'e', i);
                if (e < 0) return false;
                i = e + 1;
                return true;
            }
            case (byte)'l':
            case (byte)'d':
                i++;
                while (i < b.Length && b[i] != (byte)'e') if (!Skip(b, ref i)) return false;
                if (i >= b.Length) return false;
                i++;
                return true;
            default:
                return String(b, ref i) != null;
        }
    }
}

/// Un programme écoute-t-il déjà sur ce port local ? Sert à ne pas lancer un second moteur quand le premier
/// est seulement lent à répondre (vérification d'un gros torrent, disque occupé…).
public static class LocalPort
{
    public static bool IsListening(int port, string host = "127.0.0.1")
    {
        try
        {
            // connexion non bloquante puis attente sur le socket lui-même : ne dépend pas du pool de threads
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
            try { s.Connect(IPAddress.Parse(host), port); return true; }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress) { }
            // Windows signale un refus dans la liste « erreur », Linux et macOS dans la liste « écriture »
            var write = new List<Socket> { s };
            var error = new List<Socket> { s };
            Socket.Select(null, write, error, 1_000_000);
            if (write.Count == 0 || error.Count > 0) return false;
            return (int?)s.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) == 0;
        }
        catch { return false; }
    }
}

public sealed class TransmissionException(string message) : Exception(message)
{
    public static TransmissionException Unreachable() => new("Le moteur de téléchargement ne répond pas.");
    public static TransmissionException BadLogin() => new("Le moteur de téléchargement a refusé la connexion.");
    public static TransmissionException Rpc(string r) => new($"Moteur de téléchargement : {r}");
}

/// API RPC de Transmission (transmission-daemon), en local.
public sealed class TransmissionClient : ITorrentClient
{
    readonly Uri url;
    readonly string? auth;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
    string? sessionId;
    readonly SemaphoreSlim gate = new(1, 1);

    public TransmissionClient(string? username, string? password, string url = "http://127.0.0.1:9192/transmission/rpc")
    {
        this.url = new Uri(url);
        if (username != null && password != null)
            auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
    }

    /// Appel RPC. Transmission répond 409 au premier appel avec l'en-tête X-Transmission-Session-Id à renvoyer.
    internal async Task<JsonObject> Call(string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["method"] = method, ["arguments"] = args ?? [] }.ToJsonString();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (auth != null) req.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
            string? sid;
            await gate.WaitAsync();
            try { sid = sessionId; } finally { gate.Release(); }
            if (sid != null) req.Headers.TryAddWithoutValidation("X-Transmission-Session-Id", sid);
            HttpResponseMessage resp;
            try { resp = await http.SendAsync(req); } catch { throw TransmissionException.Unreachable(); }
            using (resp)
            {
                switch ((int)resp.StatusCode)
                {
                    case 409:
                        sessionId = resp.Headers.TryGetValues("X-Transmission-Session-Id", out var v) ? v.FirstOrDefault() : null;
                        continue;
                    case 401:
                    case 403:
                        throw TransmissionException.BadLogin();
                    case 200:
                    {
                        var j = Json.ParseNode(await resp.Content.ReadAsStringAsync()) as JsonObject ?? [];
                        var result = j.Str("result") ?? "?";
                        if (result != "success") throw TransmissionException.Rpc(result);
                        return j.Obj("arguments") ?? [];
                    }
                    case var c:
                        throw TransmissionException.Rpc($"HTTP {c}");
                }
            }
        }
        throw TransmissionException.Unreachable();
    }

    public async Task<string> Version() =>
        (await Call("session-get", new JsonObject { ["fields"] = new JsonArray("version") })).Str("version") ?? "?";

    public async Task SetSession(JsonObject args) => await Call("session-set", args);

    /// Ferme le démon proprement (il enregistre son état avant de partir).
    public async Task Shutdown() { try { await Call("session-close"); } catch { } }

    public async Task<List<Torrent>> Torrents()
    {
        string[] fields = ["hashString", "name", "percentDone", "status", "rateDownload", "eta", "sizeWhenDone",
                           "downloadDir", "addedDate", "error", "isFinished"];
        var args = new JsonObject { ["fields"] = new JsonArray(fields.Select(f => (JsonNode)f!).ToArray()) };
        var list = (await Call("torrent-get", args)).Objs("torrents");
        return list.Select(t =>
        {
            var progress = t.Dbl("percentDone") ?? 0;
            var dir = t.Str("downloadDir") ?? "";
            var name = t.Str("name") ?? "";
            var rate = t.Long("rateDownload") ?? 0;
            return new Torrent((t.Str("hashString") ?? "").ToLowerInvariant(), name, progress,
                State((int)(t.Long("status") ?? 0), progress, rate, (int)(t.Long("error") ?? 0)),
                rate, Math.Max(0, t.Long("eta") ?? 0), t.Long("sizeWhenDone") ?? 0,
                dir, dir.Length == 0 ? name : Path.Combine(dir, name), t.Dbl("addedDate") ?? 0);
        }).ToList();
    }

    /// États Transmission traduits dans le vocabulaire de qBittorrent, que `Torrent` sait déjà afficher.
    internal static string State(int status, double progress, long rate, int error)
    {
        if (error == 3) return "error";   // 3 = erreur locale (disque plein, droits…)
        return status switch
        {
            0 => progress >= 1 ? "stoppedUP" : "stoppedDL",
            1 or 2 => "checkingDL",
            3 => "queuedDL",
            4 => progress == 0 && rate == 0 ? "metaDL" : (rate == 0 ? "stalledDL" : "downloading"),
            5 => "queuedUP",
            6 => "uploading",
            _ => status.ToString(),
        };
    }

    /// Les fichiers d'un torrent et les morceaux déjà reçus : pour lire l'en-tête d'une vidéo avant la fin.
    public async Task<TorrentContent?> Content(string hash)
    {
        string[] fields = ["files", "pieces", "pieceSize", "pieceCount", "downloadDir", "sequential_download", "percentDone"];
        var args = new JsonObject { ["ids"] = new JsonArray(hash), ["fields"] = new JsonArray(fields.Select(f => (JsonNode)f!).ToArray()) };
        var list = (await Call("torrent-get", args)).Objs("torrents");
        if (list.Count == 0) return null;
        var t = list[0];
        var files = t.Objs("files").Select(f => new TorrentContent.File(f.Str("name") ?? "", f.Long("length") ?? 0, f.Long("bytesCompleted") ?? 0)).ToList();
        byte[] pieces;
        try { pieces = Convert.FromBase64String(t.Str("pieces") ?? ""); } catch (FormatException) { pieces = []; }
        return new TorrentContent(files, pieces, t.Long("pieceSize") ?? 0, t.Str("downloadDir") ?? "",
                                  t.Bool("sequential_download") ?? false, t.Dbl("percentDone") ?? 0);
    }

    /// Téléchargement dans l'ordre : le début des fichiers (et donc leurs pistes) arrive en premier.
    public async Task SetSequential(string hash, bool on) =>
        await Call("torrent-set", new JsonObject { ["ids"] = new JsonArray(hash), ["sequential_download"] = on });

    public async Task Add(TorrentPayload payload, string? savePath, bool paused = false)
    {
        var args = new JsonObject { ["paused"] = paused };
        if (savePath != null) args["download-dir"] = savePath;
        switch (payload)
        {
            case TorrentPayload.File f: args["metainfo"] = Convert.ToBase64String(f.Data); break;
            case TorrentPayload.MagnetLink m: args["filename"] = m.Uri; break;
        }
        await Call("torrent-add", args);   // un doublon répond « torrent-duplicate » : rien à faire
    }

    static JsonArray Ids(IEnumerable<string> hashes) => new(hashes.Select(h => (JsonNode)h!).ToArray());

    public async Task Pause(IEnumerable<string> hashes) => await Call("torrent-stop", new JsonObject { ["ids"] = Ids(hashes) });
    public async Task Resume(IEnumerable<string> hashes) => await Call("torrent-start", new JsonObject { ["ids"] = Ids(hashes) });

    public async Task Delete(IEnumerable<string> hashes, bool deleteFiles) =>
        await Call("torrent-remove", new JsonObject { ["ids"] = Ids(hashes), ["delete-local-data"] = deleteFiles });
}

public sealed class QbitException(string message) : Exception(message)
{
    public static QbitException Unreachable(string u) => new($"qBittorrent injoignable à {u}. L'interface Web est-elle activée ?");
    public static QbitException BadLogin() => new("Identifiants qBittorrent refusés.");
    public static QbitException Banned() => new("qBittorrent a bloqué l'adresse après trop d'échecs de connexion.");
    public static QbitException Http(int c, string t) => new($"qBittorrent a répondu {c} : {t}");
}

/// API Web de qBittorrent (v2). Gère le renommage pause→stop de qBittorrent 5.
public sealed class QbitClient : ITorrentClient
{
    readonly string baseUrl;
    readonly string username;
    readonly string password;
    readonly HttpClient http;
    bool logged;

    public QbitClient(string url, string username, string password)
    {
        baseUrl = url.EndsWith('/') ? url[..^1] : url;
        this.username = username;
        this.password = password;
        http = new HttpClient(new SocketsHttpHandler { UseCookies = true, CookieContainer = new CookieContainer() })
        { Timeout = TimeSpan.FromSeconds(8) };
    }

    HttpRequestMessage Request(string path, Dictionary<string, string>? form = null)
    {
        var req = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, baseUrl + path);
        req.Headers.Referrer = new Uri(baseUrl);
        // encodage strict : les liens magnet contiennent des & et des =
        if (form != null)
            req.Content = new StringContent(string.Join("&", form.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")),
                                            Encoding.UTF8, "application/x-www-form-urlencoded");
        return req;
    }

    async Task<(int Code, byte[] Data)> Send(Func<HttpRequestMessage> make)
    {
        try
        {
            using var req = make();
            using var resp = await http.SendAsync(req);
            return ((int)resp.StatusCode, await resp.Content.ReadAsByteArrayAsync());
        }
        catch { throw QbitException.Unreachable(baseUrl); }
    }

    public async Task Login()
    {
        var (code, data) = await Send(() => Request("/api/v2/auth/login", new() { ["username"] = username, ["password"] = password }));
        if (code == 403) throw QbitException.Banned();
        if (code != 200 || Encoding.UTF8.GetString(data).Trim() == "Fails.") throw QbitException.BadLogin();
        logged = true;
    }

    async Task<(int, byte[])> CallRaw(Func<HttpRequestMessage> make)
    {
        if (!logged) await Login();
        var r = await Send(make);
        if (r.Code == 403)
        {
            await Login();
            r = await Send(make);
        }
        return r;
    }

    async Task<byte[]> Ok(Func<HttpRequestMessage> make)
    {
        var (code, data) = await CallRaw(make);
        if (code >= 400) throw QbitException.Http(code, Encoding.UTF8.GetString(data, 0, Math.Min(200, data.Length)));
        return data;
    }

    public async Task<string> Version() => Encoding.UTF8.GetString(await Ok(() => Request("/api/v2/app/version")));

    public async Task<string> DefaultSavePath() => Encoding.UTF8.GetString(await Ok(() => Request("/api/v2/app/defaultSavePath")));

    public async Task<List<Torrent>> Torrents()
    {
        var data = await Ok(() => Request("/api/v2/torrents/info"));
        var arr = JsonNode.Parse(data) as JsonArray ?? [];
        return arr.OfType<JsonObject>().Select(t => new Torrent(
            t.Str("hash") ?? "", t.Str("name") ?? "", t.Dbl("progress") ?? 0, t.Str("state") ?? "",
            t.Long("dlspeed") ?? 0, t.Long("eta") ?? 0, t.Long("size") ?? 0,
            t.Str("save_path") ?? "", t.Str("content_path") ?? "", t.Dbl("added_on") ?? 0)).ToList();
    }

    /// Envoie un .torrent déjà téléchargé (en mémoire) ou un magnet, rangé dans une catégorie qBittorrent.
    /// On télécharge le .torrent côté app plutôt que de passer l'URL à qBittorrent : sa clé API reste dans Strapontin,
    /// et une erreur (clé, ratio, DNS) s'affiche chez nous au lieu de disparaître dans qBittorrent.
    /// `paused` : ajouté sans démarrer (« paused » pour qBittorrent 4, « stopped » pour qBittorrent 5).
    public async Task AddTorrent(TorrentPayload payload, string? savePath, string? category = "Strapontin", bool paused = false)
    {
        switch (payload)
        {
            case TorrentPayload.MagnetLink m:
            {
                var form = new Dictionary<string, string> { ["urls"] = m.Uri };
                if (savePath != null) form["savepath"] = savePath;
                if (category != null) form["category"] = category;
                if (paused) { form["paused"] = "true"; form["stopped"] = "true"; }
                await Ok(() => Request("/api/v2/torrents/add", form));
                break;
            }
            case TorrentPayload.File f:
            {
                HttpRequestMessage Make()
                {
                    var req = Request("/api/v2/torrents/add");
                    req.Method = HttpMethod.Post;
                    var content = new MultipartFormDataContent("lecteur-" + Guid.NewGuid().ToString("N"));
                    if (savePath != null) content.Add(new StringContent(savePath), "savepath");
                    if (category != null) content.Add(new StringContent(category), "category");
                    if (paused) { content.Add(new StringContent("true"), "paused"); content.Add(new StringContent("true"), "stopped"); }
                    var file = new ByteArrayContent(f.Data);
                    file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
                    content.Add(file, "torrents", f.Name.Replace("\"", "'"));
                    req.Content = content;
                    return req;
                }
                var resp = await Ok(Make);
                // qBittorrent répond « Fails. » (200) quand il refuse le fichier, par ex. un doublon
                if (Encoding.UTF8.GetString(resp).Trim() == "Fails.") throw QbitException.Http(200, "torrent refusé (déjà présent ?)");
                break;
            }
        }
    }

    public Task Add(TorrentPayload payload, string? savePath, bool paused = false) => AddTorrent(payload, savePath, "Strapontin", paused);

    /// Fait ajouter « .!qB » aux fichiers pas finis : la bibliothèque ne les voit qu'une fois complets.
    public async Task HideIncompleteFiles() =>
        await Ok(() => Request("/api/v2/app/setPreferences", new() { ["json"] = """{"incomplete_files_ext":true}""" }));

    public async Task<bool> IncompleteFilesHidden() =>
        JsonNode.Parse(await Ok(() => Request("/api/v2/app/preferences"))).Bool("incomplete_files_ext") ?? false;

    async Task Action(string @new, string old, IEnumerable<string> hashes)
    {
        var form = new Dictionary<string, string> { ["hashes"] = string.Join("|", hashes) };
        var (code, _) = await CallRaw(() => Request($"/api/v2/torrents/{@new}", form));
        if (code == 404) await Ok(() => Request($"/api/v2/torrents/{old}", form));
    }

    public Task Pause(IEnumerable<string> hashes) => Action("stop", "pause", hashes);
    public Task Resume(IEnumerable<string> hashes) => Action("start", "resume", hashes);

    public async Task Delete(IEnumerable<string> hashes, bool deleteFiles) =>
        await Ok(() => Request("/api/v2/torrents/delete",
            new() { ["hashes"] = string.Join("|", hashes), ["deleteFiles"] = deleteFiles ? "true" : "false" }));
}
