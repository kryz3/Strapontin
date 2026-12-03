using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Strapontin.App.Ui;

namespace Strapontin.App;

/// Notification Windows quand un téléchargement est terminé ; un clic ouvre sa fiche (même si l'app était fermée :
/// Windows la relance avec la notification, lue au démarrage).
static class Notifier
{
    static bool registered;

    public static void Start()
    {
        if (Essai.Enabled) { AppHooks.Notify = Trace; return; }
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => UiThread.Post(() => Open(e.Arguments));
            AppNotificationManager.Default.Register();
            registered = true;
            AppHooks.Notify = Post;
            // lancée par un clic sur une notification alors que l'app était fermée
            if (AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs a })
                UiThread.After(TimeSpan.FromSeconds(1), () => Open(a.Arguments));
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine($"notifications indisponibles : {e.Message}"); }
    }

    public static void Stop()
    {
        if (!registered) return;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }

    /// « Dune : Deuxième partie est prêt », « The Bear · S02E03 est prêt ».
    static void Post(string title, string? detail, string? mediaKey)
    {
        var b = new AppNotificationBuilder().AddText($"{title} est prêt").AddText(detail is { Length: > 0 } d ? $"{d} · prêt à regarder" : "Prêt à regarder");
        if (mediaKey != null) b.AddArgument("mediaKey", mediaKey);
        try { AppNotificationManager.Default.Show(b.BuildNotification()); } catch (Exception) { }
    }

    /// Copie d'essai : rien sur l'écran de l'utilisateur, une ligne dans le journal.
    static void Trace(string title, string? detail, string? mediaKey) => Essai.Say($"notification « {title} » {detail ?? ""} → {mediaKey ?? "-"}");

    static void Open(IDictionary<string, string> args)
    {
        if (AppWindows.Main is { } w) { w.Activate(); Interop.Win32.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(w)); }
        if (args.TryGetValue("mediaKey", out var key) && key.Length > 0) Nav.Shared.Open(key);
    }
}
