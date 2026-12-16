namespace Strapontin.Services;

/// Surveille des dossiers (récursif) et appelle `onChange` quand quelque chose bouge (création, suppression,
/// renommage, écriture). L'appel peut venir de n'importe quel fil ; le magasin regroupe les rafales.
public sealed class FolderWatcher : IDisposable
{
    readonly List<FileSystemWatcher> watchers = [];

    public FolderWatcher(IEnumerable<string> paths, Action onChange)
    {
        foreach (var p in paths.Where(Directory.Exists))
        {
            try
            {
                var w = new FileSystemWatcher(p)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                    InternalBufferSize = 64 * 1024,
                };
                void Changed(object? s, EventArgs e) => onChange();
                w.Created += Changed;
                w.Deleted += Changed;
                w.Renamed += Changed;
                w.Changed += Changed;
                // tampon débordé (gros déplacement) : un rescan complet rattrape tout
                w.Error += Changed;
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
    }

    public void Dispose()
    {
        foreach (var w in watchers) w.Dispose();
        watchers.Clear();
    }
}
