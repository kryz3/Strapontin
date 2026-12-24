using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Strapontin.App.Ui;

/// Un disque qui porte un dossier de la bibliothèque.
sealed record VolumeInfo(string Name, long Total, long Free)
{
    public static List<VolumeInfo> Load(IEnumerable<string> folders)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<VolumeInfo>();
        foreach (var f in folders)
        {
            try
            {
                if (System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(f)) is not { Length: > 0 } root || !seen.Add(root)) continue;
                var d = new DriveInfo(root);
                if (!d.IsReady) continue;
                var letter = root.TrimEnd('\\', '/');
                var name = d.VolumeLabel is { Length: > 0 } label ? $"{label} ({letter})"
                    : d.DriveType == DriveType.Network ? $"Disque réseau ({letter})" : $"Disque local ({letter})";
                list.Add(new VolumeInfo(name, d.TotalSize, d.AvailableFreeSpace));
            }
            catch (Exception) { }
        }
        return list;
    }
}

static partial class Pages
{
    /// Stockage : la place sur chaque disque, ce qui est déjà vu, et les titres qui prennent le plus de place.
    public static FrameworkElement Storage()
    {
        var store = LibraryStore.Shared;
        var s = Scroll(new Reactive(() =>
        {
            static long SizeOf(LibraryItem i) => i.Files.Sum(f => f.Size);
            var librarySize = store.Files.Sum(f => f.Size);
            var watched = store.Items.Where(i => i.Files.Any(f => f.Watched)).ToList();
            var watchedSize = watched.Sum(i => i.Files.Where(f => f.Watched).Sum(f => f.Size));
            var v = K.V(40, K.Text("Stockage", 30, FontWeights.Bold));
            v.Padding = new Thickness(Theme.Margin, 96, Theme.Margin, 40);
            foreach (var vol in VolumeInfo.Load(AppSettings.Shared.Folders)) v.Children.Add(VolumeCard(vol, librarySize));

            if (watchedSize > 0)
            {
                var all = new Button { Content = "Tout supprimer…", Padding = new Thickness(16, 8, 16, 8) };
                all.Click += (_, _) => _ = Shell.ConfirmDelete(all.XamlRoot,
                    new DeleteRequest("Supprimer tout ce qui est déjà vu ?", watched.SelectMany(i => i.Files.Where(f => f.Watched)).ToList()));
                var text = K.V(3, K.Text($"Déjà vus : {Format.Size(watchedSize)}", 16, FontWeights.SemiBold),
                    K.Text("Films et épisodes que tu as terminés.", 13, null, Theme.Secondary));
                text.VerticalAlignment = VerticalAlignment.Center;
                var row = K.Columns("Auto,*,Auto", Icons.Make(Icons.Check, 26, Theme.Secondary), text.Pad(16, 0, 16, 0), all.Align(HorizontalAlignment.Right, VerticalAlignment.Center));
                v.Children.Add(K.Box(row, Theme.White(0.05), 14, new Thickness(18)));
            }

            var grid = new FlowGrid { Min = 150, Max = 190, Spacing = 26, RowSpacing = 30 };
            foreach (var item in store.Items.OrderByDescending(SizeOf)) grid.Children.Add(StorageCard(item, SizeOf(item)));
            v.Children.Add(K.V(18, K.Text("Ce qui prend le plus de place", 21, FontWeights.Bold), grid));
            return v;
        }, Reactive.On(store, nameof(LibraryStore.Items), nameof(LibraryStore.Files)), Reactive.On(AppSettings.Shared, nameof(AppSettings.Folders))));
        s.Background = Theme.Brush(Theme.Background);
        return s;
    }

    static FrameworkElement StorageCard(LibraryItem item, long size)
    {
        var art = KCards.PosterArt(item);
        var layers = new AspectBox(1.5, art) { CornerRadius = new CornerRadius(Theme.Corner) };
        layers.Children.Add(K.Box(K.Text(Format.Size(size), 12, FontWeights.Bold), Theme.Black(0.55), 100, new Thickness(8, 4, 8, 4))
            .Align(HorizontalAlignment.Left, VerticalAlignment.Bottom).Pad(8, 0, 0, 8).NoHit());
        layers.Shadow = new ThemeShadow();
        layers.Translation = new System.Numerics.Vector3(0, 0, 12);
        var n = item.Files.Count;
        var sub = item.Kind == MediaKind.Tv ? $"{n} épisode{(n > 1 ? "s" : "")}" + (item.AllWatched ? " · vus" : "") : item.AllWatched ? "Vu" : "Pas encore vu";
        var card = KCards.Card(K.V(8, layers, K.Text(item.Title, 13, FontWeights.SemiBold, lines: 1), K.Text(sub, 12, null, Theme.Secondary)),
            () => Nav.Shared.Open(item.Id));
        Motion.HoverScale(card, layers, 1.04f);
        card.Menu(() =>
        {
            var m = new MenuFlyout();
            m.Items.Add(KCards.Item("Supprimer…", () => _ = Shell.ConfirmDelete(card.XamlRoot, DeleteRequest.Item(item)), true));
            if (item.Kind == MediaKind.Tv && item.Files.Any(f => f.Watched) && !item.AllWatched)
                m.Items.Add(KCards.Item("Supprimer les épisodes vus…", () => _ = Shell.ConfirmDelete(card.XamlRoot, DeleteRequest.Watched(item)), true));
            if (item.Files.FirstOrDefault() is { } f) m.Items.Add(KCards.Item("Afficher dans l'Explorateur", () => Shell.Reveal(f.Path)));
            return m;
        });
        return card;
    }

    static FrameworkElement VolumeCard(VolumeInfo volume, long librarySize)
    {
        var used = Math.Max(0, volume.Total - volume.Free);
        var total = Math.Max(1, volume.Total);
        var head = K.Columns("*,Auto", K.Label(volume.Name, Icons.Storage, 16, FontWeights.SemiBold),
            K.Text($"{Format.Size(volume.Free)} libres sur {Format.Size(volume.Total)}", 13, null, Theme.Secondary));
        // barre : bibliothèque, puis le reste de ce qui est occupé, sur la capacité du disque
        var lib = (double)Math.Min(librarySize, used) / total;
        var other = Math.Max(0, (double)used / total - lib);
        var bar = new Microsoft.UI.Xaml.Controls.Grid { Height = 14, CornerRadius = new CornerRadius(7), Background = Theme.White(0.08) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lib, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(other, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 1 - lib - other), GridUnitType.Star) });
        var a = new Rectangle { Fill = Theme.AccentBrush };
        var b = new Rectangle { Fill = Theme.White(0.35) };
        Microsoft.UI.Xaml.Controls.Grid.SetColumn(b, 1);
        bar.Children.Add(a);
        bar.Children.Add(b);
        static FrameworkElement Legend(Brush c, string t) => K.H(6, new Ellipse { Width = 8, Height = 8, Fill = c }, K.Text(t, 12, null, Theme.Secondary));
        var v = K.V(12, head, bar, K.H(18, Legend(Theme.AccentBrush, $"Films et séries : {Format.Size(librarySize)}"),
            Legend(Theme.White(0.35), $"Autres : {Format.Size(Math.Max(0, used - librarySize))}")));
        if ((double)volume.Free / total < 0.1)
            v.Children.Add(K.Label("Il reste moins de 10 % de place : le téléchargement risque de s'arrêter en plein milieu.", Icons.Warning, 13, null, FicheUi.Orange));
        return K.Box(v, Theme.White(0.05), 14, new Thickness(18));
    }
}
