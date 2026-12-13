using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Strapontin.App.Ui;

/// L'Explorateur, le navigateur, et les boîtes de dialogue.
static class Shell
{
    /// « Afficher dans l'Explorateur » : le dossier ouvert, le fichier sélectionné.
    public static void Reveal(string path)
    {
        if (Essai.Enabled) { Essai.Say($"explorateur {path}"); return; }
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception) { }
    }

    /// Un dossier, une adresse web ou un fichier avec l'application par défaut.
    public static void Open(string target)
    {
        if (Essai.Enabled) { Essai.Say($"ouvrir {target}"); return; }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    public static XamlRoot? MainRoot => AppWindows.Main?.Content?.XamlRoot;

    public sealed record Choice(string Label, Action Action, bool Destructive = false);

    /// Une question avec jusqu'à deux choix, plus « Annuler » (ou le texte de `cancel`).
    public static async Task Ask(XamlRoot? root, string title, string message, IReadOnlyList<Choice> choices, string cancel = "Annuler")
    {
        // l'élément d'origine a pu être reconstruit entre-temps (carte d'un téléchargement en cours) : fenêtre principale
        root ??= MainRoot;
        if (root == null) return;
        var d = new ContentDialog
        {
            XamlRoot = root, Title = title, CloseButtonText = cancel, RequestedTheme = ElementTheme.Dark,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.WrapWholeWords, MaxWidth = 440 },
        };
        if (choices.Count > 0) d.PrimaryButtonText = choices[0].Label;
        if (choices.Count > 1) d.SecondaryButtonText = choices[1].Label;
        d.DefaultButton = ContentDialogButton.Close;
        if (choices.Count > 0 && !choices[0].Destructive)
        {
            d.DefaultButton = ContentDialogButton.Primary;
            d.PrimaryButtonStyle = AccentStyle();
        }
        var r = await Show(d);
        if (r == ContentDialogResult.Primary) choices[0].Action();
        else if (r == ContentDialogResult.Secondary && choices.Count > 1) choices[1].Action();
    }

    /// Un simple message (« Supprimé : 4,2 Go libérés. »).
    public static async Task Tell(XamlRoot? root, string title, string? message = null)
    {
        root ??= MainRoot;
        if (root == null) return;
        var d = new ContentDialog { XamlRoot = root, Title = title, CloseButtonText = "OK", RequestedTheme = ElementTheme.Dark };
        if (message != null) d.Content = new TextBlock { Text = message, TextWrapping = TextWrapping.WrapWholeWords, MaxWidth = 440 };
        await Show(d);
    }

    /// Une seule boîte à la fois (WinUI refuse d'en ouvrir une deuxième).
    static ContentDialog? open;
    public static async Task<ContentDialogResult> Show(ContentDialog d)
    {
        if (open != null) return ContentDialogResult.None;
        open = d;
        if (Essai.Enabled) Essai.Say($"dialogue « {d.Title} »");
        try { return await d.ShowAsync(); }
        finally { open = null; }
    }

    /// Ferme la boîte ouverte (un lien dans la boîte mène ailleurs).
    public static void CloseDialog() => open?.Hide();

    public static Style AccentStyle() => (Style)Application.Current.Resources["AccentButtonStyle"];

    // MARK: confirmations communes

    /// Suppression d'un film, d'une série ou d'épisodes : définitivement, ou à la corbeille.
    public static async Task ConfirmDelete(XamlRoot? root, DeleteRequest r)
    {
        var count = r.Files.Count > 1 ? $"{r.Files.Count} fichiers. " : "";
        async Task Run(bool permanently)
        {
            try
            {
                var freed = await MediaDeleter.Delete(r.Files, permanently);
                await Tell(root, permanently ? $"Supprimé : {Format.Size(freed)} libérés."
                                             : $"Mis à la corbeille ({Format.Size(freed)} à récupérer en la vidant).");
            }
            catch (Exception e) { await Tell(root, "Suppression impossible", e.Message); }
        }
        await Ask(root, r.Title,
            count + "Le torrent est retiré des téléchargements, il ne sera plus partagé. La corbeille ne libère la place qu'une fois vidée.",
            [new($"Supprimer définitivement ({Format.Size(r.Size)} libérés)", () => _ = Run(true), true),
             new("Mettre à la corbeille", () => _ = Run(false))]);
    }

    /// Avant d'annuler un téléchargement : garder ou effacer ce qui est déjà téléchargé.
    public static Task ConfirmCancelDownload(XamlRoot? root, DownloadEntry e, IReadOnlyList<string>? hashes = null)
    {
        var ids = hashes ?? e.Hashes;
        if (e.IsDone)
            return Ask(root, $"Retirer « {e.Title} » des téléchargements ?", "Le partage s'arrête ; les fichiers restent sur le disque.",
                [new("Retirer (garder le film dans la bibliothèque)", () => DownloadsModel.Shared.Cancel(ids, false))], "Ne rien faire");
        return Ask(root, $"Annuler le téléchargement de « {e.Title} » ?", "Les fichiers effacés ne vont pas à la corbeille.",
            [new("Tout effacer", () => DownloadsModel.Shared.Cancel(ids, true), true),
             new("Garder les fichiers", () => DownloadsModel.Shared.Cancel(ids, false))], "Ne rien faire");
    }
}
