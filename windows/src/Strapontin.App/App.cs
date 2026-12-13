using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;

namespace Strapontin.App;

/// Application WinUI sans XAML : les ressources des contrôles sont chargées en code, et les types XAML viennent
/// du fournisseur de la bibliothèque de contrôles.
public sealed partial class App : Application, IXamlMetadataProvider
{
    readonly XamlControlsXamlMetaDataProvider provider = new();
    readonly string[] args;
    Window? window;
    [ThreadStatic] static bool inFirstChance;

    public App(string[] args)
    {
        this.args = args;
        RequestedTheme = ApplicationTheme.Dark;
        // une exception oubliée dans un gestionnaire d'interface ne ferme pas l'app : elle est notée dans Logs\crash.log
        // (et dans le journal de la copie d'essai), puis l'app continue
        UnhandledException += (_, e) => { CrashLog.Write("interface", e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("fatale", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write("tâche", e.Exception); e.SetObserved(); };
        // copie d'essai : toutes les exceptions, même rattrapées (une exception « rangée » par WinUI arrête l'app sans
        // passer par les gestionnaires ci-dessus ; la dernière notée ici en est la cause)
        if (Essai.Enabled)
        {
            var n = 0;
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                if (inFirstChance || Interlocked.Increment(ref n) > 300) return;
                inFirstChance = true;   // écrire le journal peut lui-même lever (et rattraper) une exception
                try
                {
                    var stack = new System.Diagnostics.StackTrace(1, false).ToString().Replace(Environment.NewLine, " | ");
                    Essai.Say($"exception {e.Exception.GetType().Name} : {e.Exception.Message} @ {stack[..Math.Min(1500, stack.Length)]}");
                }
                finally { inFirstChance = false; }
            };
        }
    }

    public IXamlType GetXamlType(Type type) => provider.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => provider.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => provider.GetXmlnsDefinitions();

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        // l'accent de Strapontin partout (boutons principaux, interrupteurs, curseurs…), comme .tint(Theme.accent) sur
        // Mac, et non la couleur d'accent de Windows ; en thème sombre, les contrôles prennent surtout les teintes claires
        foreach (var (key, c) in new[]
        {
            ("SystemAccentColor", Ui.Theme.Accent), ("SystemAccentColorLight1", Windows.UI.Color.FromArgb(255, 0xD9, 0x33, 0x4A)),
            ("SystemAccentColorLight2", Ui.Theme.AccentText), ("SystemAccentColorLight3", Windows.UI.Color.FromArgb(255, 0xF7, 0x8A, 0x97)),
            ("SystemAccentColorDark1", Windows.UI.Color.FromArgb(255, 0x8F, 0x0E, 0x25)), ("SystemAccentColorDark2", Windows.UI.Color.FromArgb(255, 0x6B, 0x0A, 0x1B)),
            ("SystemAccentColorDark3", Windows.UI.Color.FromArgb(255, 0x47, 0x07, 0x12)),
        })
            Resources[key] = c;
        var i = Array.IndexOf(args, "--selftest-window");
        if (i >= 0 && i + 1 < args.Length)
        {
            var h = Array.IndexOf(args, "--hold");
            SelfTest.Window(args[i + 1], h >= 0 && h + 1 < args.Length && double.TryParse(args[h + 1], out var v) ? v : 8);
            return;
        }
        UiThread.Context = SynchronizationContext.Current;
        UiThread.Failed = e => CrashLog.Write("fil de l'interface", e);
        Player.PlayerHost.Install((s, h) => new Player.PlayerControls(s, h));
        window = new Ui.MainWindow();
        AppWindows.Main = window;
        AppHooks.PrefetchImage = Ui.Images.Prefetch;
        LibraryStore.Shared.ArtworkChanged += Ui.Images.Forget;
        window.Activate();
        // comme sur Mac : les services démarrent une fois la fenêtre ouverte
        TMDbCache.Shared.SetDirectory(AppPaths.Cache("TMDb"));
        AppUpdater.Shared.Start();
        Notifier.Start();
        IPTVStore.Shared.Start();
        LibraryStore.Shared.Start();
        DownloadsModel.Shared.Start();
        MyPrefs.Shared.MigrateIfNeeded();
        TrackerModel.Shared.Start();
        window.Closed += (_, _) =>
        {
            TorrentEngine.Shared.AppWillTerminate();
            Notifier.Stop();
        };
        // premier lancement : l'assistant (il se rouvre depuis le menu)
        Ui.Nav.Shared.ShowWelcome += () => _ = Ui.Welcome.Show(window.Content?.XamlRoot);
        if (!Ui.Welcome.Done && window.Content is FrameworkElement content)
            content.Loaded += (_, _) => { if (!Ui.Welcome.Done) UiThread.After(TimeSpan.FromMilliseconds(600), () => _ = Ui.Welcome.Show(content.XamlRoot)); };
        PlayArgs(args);
        // lancements suivants, redirigés ici par SingleInstance : la fenêtre revient devant, « --play » lit le fichier
        SingleInstance.Relaunched += relaunchArgs =>
        {
            if (window is { } w) { w.Activate(); Interop.Win32.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(w)); }
            PlayArgs(relaunchArgs);
        };
        // copie d'essai pilotée par un script (CI)
        var es = Array.IndexOf(args, "--essai");
        if (Essai.Enabled && es >= 0 && es + 1 < args.Length) _ = EssaiScript.Run(args[es + 1], window);
    }

    /// « Strapontin --play a.mkv [b.mkv…] » : ouvre directement la lecture (enchaînée si plusieurs fichiers).
    static void PlayArgs(IReadOnlyList<string> args)
    {
        var pl = args.ToList().IndexOf("--play");
        if (pl < 0) return;
        var paths = args.Skip(pl + 1).TakeWhile(a => !a.StartsWith('-')).ToList();
        if (paths.Count > 0) PlayerSession.Play(paths.Select(p => new PlayItem(p, Path.GetFileName(p), null, 0)).ToList());
    }

    [STAThread]
    static int Main(string[] args)
    {
        var i = Array.IndexOf(args, "--selftest");
        if (i >= 0 && i + 1 < args.Length) return SelfTest.Headless(args[i + 1]);
        // --analyser / --vignettes : contrôles sans fenêtre (comme sur Mac)
        if (PlaybackCheck.Run(args) is { } code) return code;
        // ce que contient l'exe (pour la CI) : jamais les clés elles-mêmes
        if (args.Contains("--build-info")) { SelfTest.BuildInfo(); return 0; }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        // une seule Strapontin à la fois : deux copies se partageraient la bibliothèque, les réglages et le moteur de
        // téléchargement. Un second lancement (menu Démarrer, « --play fichier ») est confié à celle qui tourne.
        if (!args.Contains("--selftest-window") && !args.Contains("--essai") && SingleInstance.RedirectToRunning()) return 0;
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(args);
        });
        return args.Contains("--selftest-window") ? SelfTest.Exit : 0;
    }
}
