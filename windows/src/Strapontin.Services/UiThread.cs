namespace Strapontin.Services;

/// Le fil de l'interface. Les modèles (bibliothèque, téléchargements…) ne sont touchés que depuis lui, comme les
/// classes @MainActor du Mac ; un travail lourd part en tâche de fond puis revient ici. Sans contexte (tests, lignes
/// de commande), tout s'exécute sur place.
public static class UiThread
{
    public static SynchronizationContext? Context { get; set; }

    public static bool IsCurrent => Context == null || SynchronizationContext.Current == Context;

    public static void Post(Action a)
    {
        if (Context == null) { a(); return; }
        Context.Post(_ => a(), null);
    }

    /// Sur le fil de l'interface : tout de suite si on y est déjà.
    public static void Run(Action a)
    {
        if (IsCurrent) a(); else Post(a);
    }

    /// Une fois, après un délai.
    public static void After(TimeSpan delay, Action a) => _ = Task.Delay(delay).ContinueWith(_ => Post(a), TaskScheduler.Default);

    /// Revenir sur le fil de l'interface après un `await` lancé ailleurs.
    public static Task Switch()
    {
        if (IsCurrent) return Task.CompletedTask;
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => t.SetResult());
        return t.Task;
    }
}

/// Minuterie répétée qui s'exécute sur le fil de l'interface (l'équivalent de Timer.scheduledTimer).
public sealed class Repeater : IDisposable
{
    readonly Timer timer;
    public Repeater(TimeSpan every, Action tick, bool startNow = false)
    {
        timer = new Timer(_ => UiThread.Post(tick), null, startNow ? TimeSpan.Zero : every, every);
    }
    public void Dispose() => timer.Dispose();
}

/// Minuterie unique remise à zéro à chaque appel (regrouper des événements rapprochés).
public sealed class Debouncer(TimeSpan delay) : IDisposable
{
    Timer? timer;
    public void Run(Action a)
    {
        timer?.Dispose();
        timer = new Timer(_ => UiThread.Post(a), null, delay, Timeout.InfiniteTimeSpan);
    }
    public void Cancel() { timer?.Dispose(); timer = null; }
    public void Dispose() => Cancel();
}
