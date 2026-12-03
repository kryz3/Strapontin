using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Strapontin.App.Ui;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static Strapontin.App.Interop.Win32;

namespace Strapontin.App;

/// Copie d'essai pilotée par un script (STRAPONTIN_ESSAI=1, « --essai script.txt ») : navigation, lecture et captures
/// d'écran de chaque page, pour la CI. Inerte dans la vraie app. Une commande par ligne :
///   tab:home|movies|shows|foryou|maliste|downloads|search|direct · open:<page> · back · search:<texte>
///   scroll:<pixels> · attendre:<secondes> · attendre:bibliotheque · snap:<fichier.png> · ecran:<fichier.png>
///   lire:<nom de fichier> · reprendre:<nom de fichier> · player:<commande d'essai du lecteur> · player-snap:<fichier.png>
///   bienvenue · fermer (la boîte de dialogue ouverte) · quitter
static class EssaiScript
{
    public static async Task Run(string path, Window window)
    {
        string[] lines;
        try { lines = await File.ReadAllLinesAsync(path); }
        catch (IOException e) { Essai.Say($"script illisible : {e.Message}"); return; }
        // taille d'une fenêtre ordinaire (la fenêtre s'ouvre sinon à sa taille minimale sur la CI)
        var (sw, sh) = (GetSystemMetrics(0), GetSystemMetrics(1));
        window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(0, 0, Math.Min(1280, sw), Math.Min(800, sh - 40)));
        await Task.Delay(1500);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var i = line.IndexOf(':');
            var (verb, arg) = i < 0 ? (line, "") : (line[..i], line[(i + 1)..]);
            Essai.Say($"> {line}");
            try { await Step(verb, arg, window); }
            catch (Exception e) { Essai.Say($"échec de « {line} » : {e.GetType().Name} {e.Message}"); }
        }
    }

    static async Task Step(string verb, string arg, Window window)
    {
        var nav = Nav.Shared;
        switch (verb)
        {
            case "tab":
                var map = new Dictionary<string, TopTab>
                {
                    ["home"] = TopTab.Home, ["movies"] = TopTab.Movies, ["shows"] = TopTab.Shows, ["foryou"] = TopTab.ForYou,
                    ["maliste"] = TopTab.MyList, ["downloads"] = TopTab.Downloads, ["search"] = TopTab.Search, ["direct"] = TopTab.Live,
                };
                if (map.TryGetValue(arg, out var t)) nav.Select(t);
                break;
            case "open": nav.Open(arg); break;
            case "back": nav.Back(); break;
            case "search": nav.Search = arg; nav.Select(TopTab.Search); break;
            case "scroll": Scroll(window, double.TryParse(arg, System.Globalization.CultureInfo.InvariantCulture, out var dy) ? dy : 0); break;
            case "attendre" when arg == "bibliotheque":
                for (var n = 0; n < 240 && (LibraryStore.Shared.IsScanning || LibraryStore.Shared.Status.Length > 0); n++) await Task.Delay(500);
                Essai.Say($"bibliothèque : {LibraryStore.Shared.Items.Count} titres, {LibraryStore.Shared.Items.Count(x => x.Media != null)} identifiés, {LibraryStore.Shared.Files.Count} fichiers");
                foreach (var f in AppSettings.Shared.Folders) Essai.Say($"dossier {(Directory.Exists(f) ? "présent" : "ABSENT")} : {Path.GetFileName(f)}");
                if (LibraryStore.Shared.LastError is { Length: > 0 } le) Essai.Say($"erreur : {le}");
                break;
            case "attendre":
                await Task.Delay(TimeSpan.FromSeconds(double.TryParse(arg, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 1));
                break;
            case "snap": await SnapWindow(window, arg); break;
            case "ecran": await SnapScreen(arg); break;
            case "lire" or "reprendre":
                var item = LibraryStore.Shared.Items.FirstOrDefault(x => x.Files.Any(f => f.FileName == arg));
                if (item == null) { Essai.Say($"introuvable {arg}"); break; }
                Playback.Play(item, item.Files.First(f => f.FileName == arg), verb == "reprendre");
                break;
            case "player": PlayerSession.Current?.Trial(arg); break;
            case "player-snap": PlayerSession.Current?.Host.Snapshot(arg); break;
            case "bienvenue": nav.GoTo("welcome"); break;
            case "fermer": Shell.CloseDialog(); break;
            case "quitter": Application.Current.Exit(); break;
            default: Essai.Say($"commande inconnue : {verb}"); break;
        }
        // laisser l'interface se mettre en place (images, rangées) avant la commande suivante
        await Task.Delay(400);
    }

    /// Fait défiler la page affichée (la plus grande zone qui défile verticalement).
    static void Scroll(Window window, double dy)
    {
        ScrollViewer? best = null;
        void Walk(DependencyObject o)
        {
            if (o is UIElement { Visibility: Visibility.Collapsed }) return;
            if (o is ScrollViewer sv && sv.ScrollableHeight > 0 && (best == null || sv.ActualHeight > best.ActualHeight)) best = sv;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) Walk(VisualTreeHelper.GetChild(o, i));
        }
        if (window.Content != null) Walk(window.Content);
        best?.ChangeView(null, Math.Clamp(best.VerticalOffset + dy, 0, best.ScrollableHeight), null, true);
    }

    /// Image de la fenêtre telle qu'elle est à l'écran (boîtes de dialogue et menus compris).
    static async Task SnapWindow(Window window, string path)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        SetForegroundWindow(hwnd);
        await Task.Delay(300);
        GetWindowRect(hwnd, out var r);
        await Save(path, CaptureScreen(r), r.Width, r.Height);
    }

    static async Task SnapScreen(string path)
    {
        var r = new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
        await Save(path, CaptureScreen(r), r.Width, r.Height);
    }

    static async Task Save(string path, byte[] bgra, int w, int h)
    {
        if (w <= 0 || h <= 0) { Essai.Say("capture vide"); return; }
        using var stream = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
        await enc.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllBytesAsync(path, bytes);
        Essai.Say($"capture {Path.GetFileName(path)}");
    }
}
