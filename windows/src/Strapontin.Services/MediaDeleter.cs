using Strapontin.Core;

namespace Strapontin.Services;

/// Suppression de films et d'épisodes : le fichier, ou le dossier de la release (et de la saison, de la série) quand
/// il ne contient plus rien d'utile. Le torrent est retiré du moteur avant, il ne sera plus partagé.
public static class MediaDeleter
{
    public static readonly HashSet<string> Sidecars =
        ["nfo", "srt", "ass", "ssa", "sub", "idx", "vtt", "txt", "jpg", "jpeg", "png", "sfv", "md5", "url"];

    /// Renvoie la place libérée (en octets).
    public static async Task<long> Delete(IReadOnlyList<MediaFile> files, bool permanently)
    {
        // interface optimiste : le titre ou l'épisode disparaît tout de suite ; il revient si la suppression échoue
        var paths = files.Select(f => f.Path).ToList();
        LibraryStore.Shared.Hide(paths);
        try { return await DeleteNow(paths, permanently); }
        catch (Exception)
        {
            await UiThread.Switch();
            LibraryStore.Shared.Unhide(paths);
            throw;
        }
    }

    static async Task<long> DeleteNow(List<string> paths, bool permanently)
    {
        var set = paths.Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = Targets(paths, AppSettings.Shared.Folders);

        // le moteur de téléchargement d'abord (il garde les fichiers ouverts)
        if (TorrentEngine.Shared.Available)
        {
            try
            {
                var engine = await TorrentEngine.Shared.Client();
                var torrents = await engine.Torrents();
                var hashes = torrents.Where(t =>
                {
                    var c = t.ContentPath.Length == 0 ? "" : Norm(t.ContentPath);
                    return c.Length > 0 && (set.Contains(c) || targets.Contains(c) || set.Any(p => Under(p, c)) || targets.Any(x => Under(c, x)));
                }).Select(t => t.Hash).ToList();
                if (hashes.Count > 0) await engine.Delete(hashes, deleteFiles: false);
            }
            catch (Exception) { /* moteur absent : on supprime quand même les fichiers */ }
        }

        long freed = 0;
        await Task.Run(() =>
        {
            foreach (var t in targets)
            {
                freed += Size(t);
                if (permanently)
                {
                    if (Directory.Exists(t)) Directory.Delete(t, recursive: true); else File.Delete(t);
                }
                else Recycle(t);
            }
        });
        await UiThread.Switch();
        LibraryStore.Shared.Rescan();
        return freed;
    }

    /// Corbeille de Windows (récupérable tant qu'elle n'est pas vidée).
    static void Recycle(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Corbeille indisponible sur ce système.");
        if (Directory.Exists(path))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        else
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// Ce qu'on enlève vraiment : le fichier, ou le plus haut dossier (release, puis saison, puis série) qui ne
    /// contient plus rien d'utile. Seulement à l'intérieur d'un dossier de la bibliothèque, jamais ce dossier
    /// lui-même ; un fichier hors de la bibliothèque part seul.
    public static HashSet<string> Targets(IEnumerable<string> paths, IEnumerable<string> roots)
    {
        var rootSet = roots.Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleting = paths.Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in deleting)
        {
            var target = p;
            var dir = Path.GetDirectoryName(p);
            while (dir != null && !rootSet.Contains(dir) && rootSet.Any(r => Under(dir, r)) && OnlyLeftovers(dir, deleting))
            {
                target = dir;
                dir = Path.GetDirectoryName(dir);
            }
            targets.Add(target);
        }
        // un dossier qui en contient un autre de la liste suffit
        return targets.Where(t => !targets.Any(o => Under(t, o))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool OnlyLeftovers(string dir, IReadOnlySet<string> deleting)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (deleting.Contains(Norm(f))) continue;
                var name = Path.GetFileName(f);
                // fichiers cachés, Thumbs.db, desktop.ini : ne comptent pas
                if (name.StartsWith('.') || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Sidecars.Contains(Path.GetExtension(f).TrimStart('.').ToLowerInvariant())) return false;
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    public static long Size(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return 0;
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch (IOException) { return 0L; } });
        }
        catch (Exception) { return 0; }
    }

    static string Norm(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));

    static bool Under(string path, string dir) =>
        path.Length > dir.Length && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
        && (path[dir.Length] == Path.DirectorySeparatorChar || path[dir.Length] == Path.AltDirectorySeparatorChar);
}

/// Demande de suppression (fiche, menus, Stockage) : un titre et des fichiers.
public sealed record DeleteRequest(string Title, IReadOnlyList<MediaFile> Files)
{
    public long Size => Files.Sum(f => f.Size);

    public static DeleteRequest Item(LibraryItem i) => new($"Supprimer « {i.Title} » ?", i.Files);
    public static DeleteRequest Watched(LibraryItem i) =>
        new($"Supprimer les épisodes déjà vus de « {i.Title} » ?", i.Files.Where(f => f.Watched).ToList());
}
