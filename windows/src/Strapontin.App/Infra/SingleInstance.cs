using System.Text;
using Microsoft.Windows.AppLifecycle;

namespace Strapontin.App;

/// Une seule Strapontin ouverte à la fois. La première copie lancée s'inscrit sous une clé ; une copie suivante lui
/// passe son lancement (ligne de commande comprise) puis se ferme avant d'avoir ouvert une fenêtre.
static class SingleInstance
{
    const string Key = "strapontin-principale";

    /// Ligne de commande d'un lancement suivant (sans le chemin de l'exe), sur le fil de l'interface.
    public static event Action<IReadOnlyList<string>>? Relaunched;

    /// Vrai : une Strapontin tourne déjà et a reçu ce lancement ; celle-ci doit se fermer.
    public static bool RedirectToRunning()
    {
        try
        {
            var main = AppInstance.FindOrRegisterForKey(Key);
            if (main.IsCurrent)
            {
                main.Activated += (_, e) =>
                {
                    var args = e.Kind == ExtendedActivationKind.Launch && e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs l
                        ? Split(l.Arguments) : [];
                    UiThread.Post(() => Relaunched?.Invoke(args));
                };
                return false;
            }
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // hors du fil principal (STA), comme le recommande le SDK : l'attente ne bloque pas la redirection
            Task.Run(() => main.RedirectActivationToAsync(activation).AsTask()).Wait(TimeSpan.FromSeconds(10));
            return true;
        }
        catch (Exception e)
        {
            // en cas de doute, on ouvre normalement plutôt que de ne rien ouvrir
            System.Diagnostics.Debug.WriteLine($"instance unique indisponible : {e.Message}");
            return false;
        }
    }

    /// Découpe une ligne de commande Windows (guillemets compris) ; le chemin de l'exe, s'il y est, est retiré.
    public static List<string> Split(string? line)
    {
        var output = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in line ?? "")
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted) { if (any || cur.Length > 0) output.Add(cur.ToString()); cur.Clear(); any = false; }
            else cur.Append(c);
        }
        if (any || cur.Length > 0) output.Add(cur.ToString());
        if (output.Count > 0 && output[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) output.RemoveAt(0);
        return output;
    }
}
