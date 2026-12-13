using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Strapontin.App.Ui;

/// Ajout à la main (menu, Ctrl+O, glisser-déposer) : choisir un .torrent, coller des liens, puis « Où télécharger ? ».
static class Commands
{
    public static void ImportTorrent(XamlRoot? root)
    {
        var owner = AppWindows.Main is { } w ? WinRT.Interop.WindowNative.GetWindowHandle(w) : IntPtr.Zero;
        if (Interop.FilePicker.Open(owner, "Fichiers torrent", ["torrent"]) is { } path) Add([path], root);
    }

    public static async Task MagnetDialog(XamlRoot? root)
    {
        root ??= AppWindows.Main?.Content?.XamlRoot;
        if (root == null) return;
        var text = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 120, FontFamily = new("Cascadia Mono,Consolas"),
            PlaceholderText = "magnet:?xt=urn:btih:…",
        };
        var d = new ContentDialog
        {
            XamlRoot = root, Title = "Ajouter des liens de téléchargement", RequestedTheme = ElementTheme.Dark,
            Content = K.V(12, K.Text("Un lien par ligne. Le téléchargement apparaît dans la bibliothèque, avec sa fiche quand Strapontin la reconnaît.",
                13, null, Theme.Secondary, wrap: true), text).Size(480),
            PrimaryButtonText = "Continuer", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Primary,
        };
        if (await Shell.Show(d) != ContentDialogResult.Primary) return;
        await Task.Delay(300);   // la boîte suivante attend que celle-ci soit fermée
        Add([text.Text], root);
    }

    /// Ce qui a été déposé ou choisi : les liens magnet et les .torrent ; le reste est ignoré.
    public static void Add(IEnumerable<string> dropped, XamlRoot? root = null)
    {
        var (links, files) = DownloadsModel.Sort(dropped);
        if (links.Count + files.Count == 0) return;
        _ = Destination(root ?? AppWindows.Main?.Content?.XamlRoot, links, files);
    }

    static async Task Destination(XamlRoot? root, List<string> links, List<string> files)
    {
        root ??= Shell.MainRoot;
        if (root == null) return;
        var folders = AppSettings.Shared.Folders;
        var box = new ComboBox { MinWidth = 300 };
        box.Items.Add("Dossier par défaut");
        foreach (var f in folders) box.Items.Add(Path.GetFileName(Path.TrimEndingDirectorySeparator(f)));
        box.SelectedIndex = folders.Count > 0 ? 1 : 0;
        var n = links.Count + files.Count;
        var d = new ContentDialog
        {
            XamlRoot = root, Title = "Où télécharger ?", RequestedTheme = ElementTheme.Dark,
            Content = K.V(12, K.Text($"{n} élément{(n > 1 ? "s" : "")}", 13, null, Theme.Secondary), box),
            PrimaryButtonText = "Télécharger", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Primary,
        };
        if (await Shell.Show(d) != ContentDialogResult.Primary) return;
        var dest = box.SelectedIndex > 0 ? folders[box.SelectedIndex - 1] : null;
        if (links.Count > 0) DownloadsModel.Shared.AddLinks(links, dest);
        if (files.Count > 0) DownloadsModel.Shared.AddFiles(files, dest);
    }
}
