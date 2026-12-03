namespace Strapontin.Services;

/// Le fil de l'interface. Les modèles (bibliothèque, téléchargements…) ne sont touchés que depuis lui, comme les
/// classes @MainActor du Mac ; un travail lourd part en tâche de fond puis revient ici. Sans contexte (tests, lignes
/// de commande), tout s'exécute sur place.
public static class UiThread
{
    public static SynchronizationContext? Context { get; set; }

    public static bool IsCurrent => Context == null || SynchronizationContext.Current == Context;

    /// Ce qu'on fait d'une exception levée par une action postée ici (l'app la note au lieu de s'arrêter). Sans
    /// gestionnaire (tests), elle remonte comme avant.
    public static Action<Exception>? Failed { get; set; }

    public static void Post(Action a)
    {
        if (Context == null) { a(); return; }
        Context.Post(_ =>
        {
            try { a(); }
            catch (Exception e) when (Failed != null) { Failed(e); }
        }, null);
    }

    /// Sur le fil de l'interface : tout de suite si on y est déjà.
    public static void Run(Action a)
    {
        if (IsCurrent) a(); else Post(a);
    }

    /// Une fois, après un délai.
    public static void After(TimeSpan delay, Action a) => _ = Task.Delay(delay).ContinueWith(_ => Post(a), TaskScheduler.Default);

    /// Revenir sur le fil de l'interface après un `await` lancé ailleurs : la suite du code y est postée directement
    /// (une Task complétée depuis le fil de l'interface rendrait la main sur le fil d'où l'on attendait, pas ici).
    public static SwitchAwaitable Switch() => default;

    public readonly struct SwitchAwaitable : System.Runtime.CompilerServices.INotifyCompletion
    {
        public SwitchAwaitable GetAwaiter() => this;
        public bool IsCompleted => IsCurrent;
        public void OnCompleted(Action continuation) => Context!.Post(_ => continuation(), null);
        public void GetResult() { }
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
