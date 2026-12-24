using Microsoft.UI.Xaml;

namespace Strapontin.App;

/// Les fenêtres de l'app : la bibliothèque (fenêtre principale).
static class AppWindows
{
    public static Window? Main { get; set; }

    /// Ramène la fenêtre de la bibliothèque devant.
    public static void ShowMain()
    {
        if (Essai.Enabled) return;
        Main?.Activate();
    }
}
