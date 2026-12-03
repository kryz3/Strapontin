using Microsoft.UI.Dispatching;
using Strapontin.Mpv;

namespace Strapontin.App.Player;

/// Une fenêtre de lecture : la fenêtre vidéo (mpv, gpu-next sur D3D11, HDR et Dolby Vision compris), le lecteur
/// mpv qui dessine dedans, et la fenêtre des contrôles par-dessus.
sealed class PlayerSurface
{
    public VideoWindow Video { get; }
    public MpvPlayer Mpv { get; }
    public OverlayWindow Overlay { get; }
    bool closing;

    /// Fermée pour de bon (fenêtres et mpv).
    public event Action? Closed;
    /// Alt+F4 ou la barre des tâches : par défaut la fenêtre se ferme ; le lecteur peut s'en charger.
    public Action? CloseRequested { get; set; }

    /// Fenêtres seulement (mpv déjà arrêté par ailleurs).
    public void CloseWindows()
    {
        if (closing) return;
        closing = true;
        Overlay.Close();
        Video.Dispose();
        Closed?.Invoke();
    }

    public PlayerSurface(string title, IEnumerable<(string, string)>? options = null, string vo = "gpu-next", bool hidden = false)
    {
        Video = new VideoWindow(title);
        var ui = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
        Mpv = new MpvPlayer(AppSettings.Shared.PlayerOptions, vo, Video.Handle, options, ui);
        Overlay = new OverlayWindow(Video);
        Video.CloseRequested += () => (CloseRequested ?? Close)();
        // copie d'essai sans vrai rendu : rien à l'écran, l'utilisateur n'est pas gêné
        if (hidden) return;
        Video.Show();
        Overlay.ShowOver();
    }

    public void Close()
    {
        if (closing) return;
        closing = true;
        // mpv d'abord (il dessine dans la fenêtre vidéo), puis les fenêtres
        Mpv.Destroy(() =>
        {
            Overlay.Close();
            Video.Dispose();
            Closed?.Invoke();
        });
    }
}
