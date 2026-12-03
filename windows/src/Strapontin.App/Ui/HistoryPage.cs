using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Strapontin.App.Ui;

static partial class Pages
{
    /// Historique : ce qui a été regardé, du plus récent au plus ancien, groupé par jour, avec reprise et
    /// « marquer comme non vu ». Construit à partir de la date de dernière lecture de chaque fichier et des lectures
    /// en streaming.
    public static FrameworkElement History()
    {
        var s = Scroll(new Reactive(HistoryBody,
            Reactive.On(LibraryStore.Shared, nameof(LibraryStore.Items), nameof(LibraryStore.Files)),
            Reactive.On(IPTVStore.Shared, nameof(IPTVStore.Streams), nameof(IPTVStore.Progress)),
            Reactive.On(TitleArt.Shared)));
        s.Background = Theme.Backdrop();
        return s;
    }

    /// Une lecture : un fichier de la bibliothèque, ou un film / épisode regardé en streaming (IPTV).
    sealed record HistoryEntry(MediaFile? File, LibraryItem? Item, StreamRecord? Stream, DateTime Date);

    static List<HistoryEntry> HistoryEntries()
    {
        var store = LibraryStore.Shared;
        var byPath = new Dictionary<string, LibraryItem>();
        foreach (var i in store.Items) foreach (var f in i.Files) byPath[f.Path] = i;
        var files = store.Files.Where(f => f.LastPlayed is > 0 && byPath.ContainsKey(f.Path))
            .Select(f => new HistoryEntry(f, byPath[f.Path], null, DateTimeOffset.FromUnixTimeMilliseconds((long)(f.LastPlayed!.Value * 1000)).LocalDateTime));
        var streams = IPTVStore.Shared.Streams.Select(r => new HistoryEntry(null, null, r, DateTimeOffset.FromUnixTimeMilliseconds((long)(r.Date * 1000)).LocalDateTime));
        // un titre n'apparaît qu'une fois, quelle que soit la source (la lecture la plus récente)
        var seen = new HashSet<string>();
        return files.Concat(streams).OrderByDescending(e => e.Date).Where(e =>
        {
            var title = e.File is { } f ? Watch.Key(f)?.Id : e.Stream is { } r ? Watch.TitleFromStreamKey(r.Key)?.Id : null;
            return title == null || seen.Add(title);
        }).ToList();
    }

    static string DayLabel(DateTime d)
    {
        var today = DateTime.Today;
        if (d.Date == today) return "Aujourd'hui";
        if (d.Date == today.AddDays(-1)) return "Hier";
        if ((today - d.Date).TotalDays < 7) { var w = d.ToString("dddd", Format.Fr); return char.ToUpper(w[0]) + w[1..]; }
        return d.ToString("d MMMM yyyy", Format.Fr);
    }

    static UIElement HistoryBody()
    {
        var entries = HistoryEntries();
        var v = K.V(28, K.Text("Historique", 30, FontWeights.Bold));
        v.Padding = new Thickness(Theme.Margin, 96, Theme.Margin, 40);
        if (entries.Count == 0)
            v.Children.Add(KCards.Unavailable("Rien regardé pour l'instant", Icons.History,
                "Ce que tu regardes apparaît ici, du plus récent au plus ancien.").Pad(0, 80, 0, 0));
        foreach (var group in entries.GroupBy(e => DayLabel(e.Date)))
        {
            var g = K.V(10, K.Text(group.Key, 17, FontWeights.Bold, Theme.Secondary));
            foreach (var e in group)
                if (e.Stream is { } r) g.Children.Add(StreamRow(r));
                else if (e.File is { } f && e.Item is { } item) g.Children.Add(FileRow(f, item, e.Date));
            v.Children.Add(g);
        }
        return v;
    }

    static Grid HistoryPicture(string? image, double? progress)
    {
        var pic = new Grid { Width = 160, Height = 90, Background = new SolidColorBrush(KCards.Gray(0.16)), CornerRadius = new CornerRadius(8) };
        if (image != null) pic.Children.Add(Images.View(image, decodeWidth: 300));
        if (progress is { } p) pic.Children.Add(KCards.Strip(p, Theme.AccentBrush, Theme.White(0.25), 3, 6, 6));
        return pic;
    }

    static FrameworkElement HistoryRow(Grid pic, string title, string detail, string when, Button? action)
    {
        var text = K.V(4, K.Text(title, 15, FontWeights.SemiBold, lines: 1), K.Text(detail, 12, null, Theme.Secondary, lines: 1),
            K.Text(when, 11, null, Theme.Secondary));
        text.VerticalAlignment = VerticalAlignment.Center;
        var row = K.Columns("Auto,*,Auto", pic, text.Pad(16, 0, 16, 0), action?.Align(HorizontalAlignment.Right, VerticalAlignment.Center));
        return K.Box(row, Theme.White(0.04), 12, new Thickness(8));
    }

    static FrameworkElement StreamRow(StreamRecord r)
    {
        var iptv = IPTVStore.Shared;
        var store = LibraryStore.Shared;
        var p = iptv.Progress.GetValueOrDefault(r.Key);
        var owned = r.MediaKey is { } mk ? store.Media.GetValueOrDefault(mk) : null;
        if (r.MediaKey is { } k0) TitleArt.Shared.Request(k0);
        var media = r.MediaKey is { } k1 ? TitleArt.Shared.Media(k1) : null;
        var ep = Watch.TitleFromStreamKey(r.Key)?.Episode;
        var done = p is { Length: >= 2 } && p[1] > 0 && p[0] >= p[1] * 0.95;
        var image = owned != null ? Images.Backdrop(owned, "w300") : TMDbClient.ImageUrl(media?.BackdropPath, "w300");
        double? progress = p is { Length: >= 2 } && p[1] > 0 && p[0] > 0 && !done ? Math.Min(1, p[0] / p[1]) : null;
        var detail = string.Join(" · ", new[] { ep is { } e ? $"S{e.Season}, É{e.Episode}" : r.Subtitle, "en streaming" }.Where(x => !string.IsNullOrEmpty(x)));
        var date = DateTimeOffset.FromUnixTimeMilliseconds((long)(r.Date * 1000)).LocalDateTime;
        var when = (done ? "Vu · " : p is { Length: >= 1 } ? $"Arrêté à {Format.Clock(p[0])} · " : "") + date.ToString("HH:mm");
        Button? action = null;
        if (r.MediaKey is { } key)
            // reprendre avec la meilleure source (fichier s'il est arrivé depuis, sinon streaming), sinon la fiche
            action = KCards.SmallPill(done ? "Revoir" : "Reprendre", done ? Icons.Undo : Icons.Play, !done, async () =>
            {
                var ok = Watch.TitleFromStreamKey(r.Key) is { } t && await Watch.PlayBest(t, r.Title, null);
                await UiThread.Switch();
                if (!ok) Nav.Shared.Open(key);
            });
        return HistoryRow(HistoryPicture(image, progress), media?.Title ?? r.Title, detail, when, action);
    }

    static FrameworkElement FileRow(MediaFile f, LibraryItem item, DateTime date)
    {
        var store = LibraryStore.Shared;
        var episode = f.Season is { } s && f.Episode is { } e ? $"S{s}, É{e}" : null;
        var image = f.StillPath != null ? TMDbClient.ImageUrl(f.StillPath, "w300") : item.Media is { } m ? Images.Backdrop(m, "w300") : null;
        double? progress = f.Duration > 0 && f.Position > 0 && !f.Watched ? Math.Min(1, f.Position / f.Duration) : null;
        var when = (f.Watched ? "Vu · " : $"Arrêté à {Format.Clock(f.Position)} · ") + date.ToString("HH:mm");
        var detail = string.Join(" · ", new[] { episode, f.EpisodeTitle }.Where(x => !string.IsNullOrEmpty(x)));
        var action = KCards.SmallPill(f.Watched ? "Revoir" : "Reprendre", f.Watched ? Icons.Undo : Icons.Play, !f.Watched,
            () => Playback.Play(item, f, !f.Watched));
        var row = HistoryRow(HistoryPicture(image, progress), item.Title, detail, when, action);
        row.Menu(() =>
        {
            var menu = new MenuFlyout();
            menu.Items.Add(KCards.Item(f.Watched ? "Marquer comme non vu" : "Marquer comme vu", () => store.SetWatched([f.Path], !f.Watched)));
            menu.Items.Add(KCards.Item("Voir la fiche", () => Nav.Shared.Open(item.Media is { } md ? Media.MakeKey(md.Kind, md.TmdbId) : item.Id)));
            return menu;
        });
        return row;
    }
}
