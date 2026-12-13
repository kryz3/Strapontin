using System.Text.Json;
using Strapontin.Core;

namespace Strapontin.Services;

/// Ce qu'il y a vraiment dans un téléchargement (langues du son, sous-titres), lu dans l'en-tête de la vidéo.
/// Le moteur intégré récupère d'abord le début du fichier (téléchargement dans l'ordre) : on sait au bout de quelques
/// Mo, pas à la fin. Puis il repasse en mode normal. Même logique que sur Mac.
public sealed class ContentCheck : Observable
{
    public static ContentCheck Shared { get; } = new();

    /// Par empreinte de torrent.
    Dictionary<string, MediaTracks> tracks = [];
    public IReadOnlyDictionary<string, MediaTracks> Tracks => tracks;
    /// En-tête illisible pendant le téléchargement : on réessaie quand le fichier est complet.
    HashSet<string> laterOnly = [];
    /// Illisible même complet (format inconnu) : on n'insiste pas.
    readonly HashSet<string> unreadable = [];
    bool running;
    static string FilePath => AppPaths.File("contenus.json");

    ContentCheck()
    {
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, MediaTracks>>(File.ReadAllText(FilePath)) is { } t) tracks = t;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// La langue voulue (son ou sous-titres) : la première des Réglages de lecture.
    public static string WantedLanguage =>
        AppSettings.Shared.SubLangs.Split(',').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? "fr";

    /// Ni son ni sous-titres complets dans la langue voulue.
    public bool LacksWantedLanguage(string hash)
    {
        if (!tracks.TryGetValue(hash.ToLowerInvariant(), out var m)) return false;
        var h = m.Has(WantedLanguage);
        return !h.Audio && !h.Subtitles;
    }

    public async Task Update(List<Torrent> torrents, ITorrentClient client)
    {
        await UiThread.Switch();
        if (running) return;
        running = true;
        try
        {
            var changed = false;
            var present = torrents.Select(t => t.Hash.ToLowerInvariant()).ToHashSet();
            foreach (var t in torrents)
            {
                var h = t.Hash.ToLowerInvariant();
                if (tracks.ContainsKey(h) || unreadable.Contains(h)) continue;
                if (t.IsDone)
                {
                    var path = t.ContentPath;
                    var found = await Task.Run(() => ProbeFinished(path));
                    await UiThread.Switch();
                    if (found is { } f) { tracks[h] = f.Tracks with { File = f.File }; changed = true; }
                    else unreadable.Add(h);
                    continue;
                }
                if (laterOnly.Contains(h) || client is not TransmissionClient tc) continue;
                TorrentContent? c;
                try { c = await tc.Content(h); } catch (Exception) { continue; }
                await UiThread.Switch();
                if (c?.FirstVideo is not { } i) continue;
                // le début d'abord (sauf presque fini : ça ne changerait rien)
                if (!c.Sequential && c.Progress < 0.9) await Try(() => tc.SetSequential(h, true));
                MediaProbe.Outcome outcome = new MediaProbe.Outcome.NeedMore();
                foreach (var size in new long[] { 4 << 20, 16 << 20, 48 << 20 })
                {
                    if (!c.HasStart(i, size)) break;
                    var dir = TorrentEngine.Shared.IncompleteDir;
                    var data = await Task.Run(() => ReadStart(c, i, (int)size, dir));
                    if (data == null) break;
                    outcome = MediaProbe.Read(data);
                    if (outcome is not MediaProbe.Outcome.NeedMore) break;
                }
                await UiThread.Switch();
                switch (outcome)
                {
                    case MediaProbe.Outcome.Tracks m:
                        tracks[h] = m.Value with { File = Path.GetFileName(c.Files[i].Name) };
                        changed = true;
                        await Try(() => tc.SetSequential(h, false));
                        break;
                    case MediaProbe.Outcome.Unsupported:
                        laterOnly.Add(h);
                        await Try(() => tc.SetSequential(h, false));
                        break;
                    default:
                        if (c.HasStart(i, 48 << 20)) { laterOnly.Add(h); await Try(() => tc.SetSequential(h, false)); }
                        break;
                }
                await UiThread.Switch();
            }
            // les torrents retirés n'ont plus besoin de leur fiche
            var kept = tracks.Where(kv => present.Contains(kv.Key)).ToDictionary();
            if (kept.Count != tracks.Count) { tracks = kept; changed = true; }
            laterOnly = [.. laterOnly.Where(h => torrents.Any(t => t.Hash.ToLowerInvariant() == h && !t.IsDone))];
            if (changed)
            {
                Raise(nameof(Tracks));
                try { File.WriteAllText(FilePath, JsonSerializer.Serialize(tracks)); } catch (IOException) { }
            }
        }
        finally { running = false; }
    }

    /// Un moteur Transmission trop ancien ne connaît pas le téléchargement dans l'ordre : on lit alors quand ça vient.
    static async Task Try(Func<Task> op)
    {
        try { await op(); } catch (Exception) { }
    }

    /// Le début du fichier, là où le moteur l'écrit (dossier « En cours », nom en « .part » tant qu'il n'est pas fini).
    static byte[]? ReadStart(TorrentContent c, int i, int size, string incompleteDir)
    {
        var name = c.Files[i].Name.Replace('/', Path.DirectorySeparatorChar);
        foreach (var dir in new[] { incompleteDir, c.DownloadDir })
        {
            if (dir.Length == 0) continue;
            foreach (var n in new[] { name + ".part", name })
            {
                try
                {
                    var p = Path.Combine(dir, n);
                    if (!File.Exists(p)) continue;
                    using var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var buf = new byte[size];
                    var got = f.ReadAtLeast(buf, size, throwOnEndOfStream: false);
                    if (got >= Math.Min(size, 1 << 20)) return buf[..got];
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return null;
    }

    /// Téléchargement fini : la première vidéo du dossier (ou le fichier lui-même).
    static (string File, MediaTracks Tracks)? ProbeFinished(string path)
    {
        if (path.Length == 0) return null;
        var file = path;
        if (Directory.Exists(path))
        {
            List<string> all;
            try
            {
                all = [.. Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Where(x => MediaProbe.VideoExtensions.Contains(Path.GetExtension(x).TrimStart('.').ToLowerInvariant())
                                && !Path.GetFileName(x).Contains("sample", StringComparison.OrdinalIgnoreCase))];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            if (all.Count == 0) return null;
            file = all.OrderBy(x => Path.GetRelativePath(path, x), NaturalComparer.Instance).First();
        }
        else if (!File.Exists(path)) return null;
        return MediaProbe.ReadFile(file) is MediaProbe.Outcome.Tracks m ? (Path.GetFileName(file), m.Value) : null;
    }
}
