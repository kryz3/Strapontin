namespace Strapontin.Core;

public sealed record FoundFile(string Path, long Size, double Mtime);

public static class LibraryScanner
{
    /// Liste les vidéos d'un dossier (récursif). Renvoie null si le dossier est inaccessible
    /// (disque débranché), pour ne pas vider la bibliothèque par erreur.
    public static List<FoundFile>? Scan(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        var outp = new List<FoundFile>();
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", opts))
            {
                var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                if (!FilenameParser.VideoExtensions.Contains(ext)) continue;
                FileInfo fi;
                try { fi = new FileInfo(path); } catch { continue; }
                if (!fi.Exists) continue;
                if (!FilenameParser.IsVideo(path, fi.Length)) continue;
                outp.Add(new FoundFile(fi.FullName, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0));
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        return outp;
    }

    /// Fusionne un scan avec la liste connue. Renvoie la nouvelle liste et s'il y a eu des changements.
    public static (List<MediaFile> Files, bool Changed) Merge(List<MediaFile> known, string folder, List<FoundFile> found)
    {
        var byPath = known.Where(f => f.Folder == folder).GroupBy(f => f.Path).ToDictionary(g => g.Key, g => g.First());
        var others = known.Where(f => f.Folder != folder).ToList();
        var changed = false;
        var result = new List<MediaFile>();
        foreach (var f in found)
        {
            if (byPath.Remove(f.Path, out var old))
            {
                if (old.Size != f.Size || old.Mtime != f.Mtime)
                {
                    old.Size = f.Size;
                    old.Mtime = f.Mtime;
                    changed = true;
                }
                result.Add(old);
            }
            else
            {
                result.Add(new MediaFile(f.Path, folder, f.Size, f.Mtime, FilenameParser.Parse(f.Path, folder)));
                changed = true;
            }
        }
        if (byPath.Count > 0) changed = true;   // fichiers disparus
        return (others.Concat(result).ToList(), changed);
    }
}
