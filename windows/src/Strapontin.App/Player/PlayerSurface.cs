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

    public PlayerSurface(string title, IEnumerable<(string, string)>? options = null, string vo = "gpu-next")
    {
        Video = new VideoWindow(title);
        var ui = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
        Mpv = new MpvPlayer(AppSettings.Shared.PlayerOptions, vo, Video.Handle, options, ui);
        Overlay = new OverlayWindow(Video);
        Video.CloseRequested += Close;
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
