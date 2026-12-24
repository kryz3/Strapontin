using Windows.Media;
using Windows.Media.Playback;

namespace Strapontin.App.Player;

/// Touches multimédia du clavier et fenêtre « en cours de lecture » de Windows (SystemMediaTransportControls) :
/// ce qui joue, et les commandes lecture/pause, épisode suivant/précédent, déplacement dans la barre.
/// Une app non empaquetée les obtient par un MediaPlayer du système qu'on ne fait jamais jouer.
static class MediaKeys
{
    static MediaPlayer? holder;
    static SystemMediaTransportControls? smtc;
    static PlayerSession? session;

    /// Prend les commandes pour cette séance (une seule lecture à la fois).
    public static void Attach(PlayerSession s)
    {
        session = s;
        if (Essai.Enabled || smtc != null) return;
        try
        {
            holder = new MediaPlayer();
            holder.CommandManager.IsEnabled = false;
            smtc = holder.SystemMediaTransportControls;
            smtc.IsPlayEnabled = smtc.IsPauseEnabled = true;
            smtc.IsNextEnabled = smtc.IsPreviousEnabled = true;
            smtc.IsFastForwardEnabled = smtc.IsRewindEnabled = true;
            smtc.ButtonPressed += (_, e) => UiThread.Post(() => Pressed(e.Button));
            smtc.PlaybackPositionChangeRequested += (_, e) => UiThread.Post(() => session?.SeekTo(e.RequestedPlaybackPosition.TotalSeconds));
        }
        catch (Exception e)
        {
            // pas de touches multimédia (service du système absent) : la lecture marche quand même
            System.Diagnostics.Debug.WriteLine($"touches multimédia : {e.Message}");
            smtc = null;
        }
    }

    static void Pressed(SystemMediaTransportControlsButton b)
    {
        if (session is not { } c || c.IsClosing) return;
        switch (b)
        {
            case SystemMediaTransportControlsButton.Play: if (c.Model.Paused) c.TogglePause(); break;
            case SystemMediaTransportControlsButton.Pause: if (!c.Model.Paused) c.TogglePause(); break;
            case SystemMediaTransportControlsButton.Next: c.PlayNext(); break;
            case SystemMediaTransportControlsButton.Previous: c.PlayPrevious(); break;
            case SystemMediaTransportControlsButton.FastForward: c.SeekBy(10); break;
            case SystemMediaTransportControlsButton.Rewind: c.SeekBy(-10); break;
        }
    }

    public static void Detach(PlayerSession s)
    {
        if (session != s) return;
        session = null;
        if (smtc == null) return;
        smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        smtc.DisplayUpdater.ClearAll();
        smtc.DisplayUpdater.Update();
        smtc.IsEnabled = false;
    }

    /// Titre, série, durée, position et état.
    public static void Update(string title, string? subtitle, double duration, double position, bool paused)
    {
        if (smtc == null) return;
        smtc.IsEnabled = true;
        smtc.PlaybackStatus = paused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Playing;
        var d = smtc.DisplayUpdater;
        d.Type = MediaPlaybackType.Video;
        d.VideoProperties.Title = subtitle ?? title;
        d.VideoProperties.Subtitle = subtitle != null ? title : "";
        d.Update();
        if (duration > 0)
        {
            smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero, MinSeekTime = TimeSpan.Zero,
                EndTime = TimeSpan.FromSeconds(duration), MaxSeekTime = TimeSpan.FromSeconds(duration),
                Position = TimeSpan.FromSeconds(Math.Clamp(position, 0, duration)),
            });
        }
    }
}
