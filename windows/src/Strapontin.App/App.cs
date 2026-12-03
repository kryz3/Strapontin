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

    public App(string[] args)
    {
        this.args = args;
        RequestedTheme = ApplicationTheme.Dark;
    }

    public IXamlType GetXamlType(Type type) => provider.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => provider.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => provider.GetXmlnsDefinitions();

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        var i = Array.IndexOf(args, "--selftest-window");
        if (i >= 0 && i + 1 < args.Length)
        {
            var h = Array.IndexOf(args, "--hold");
            SelfTest.Window(args[i + 1], h >= 0 && h + 1 < args.Length && double.TryParse(args[h + 1], out var v) ? v : 8);
            return;
        }
        UiThread.Context = SynchronizationContext.Current;
        Player.PlayerHost.Install((s, h) => new Player.PlayerControls(s, h));
        window = new Ui.MainWindow();
        AppWindows.Main = window;
        AppHooks.PrefetchImage = Ui.Images.Prefetch;
        LibraryStore.Shared.ArtworkChanged += Ui.Images.Forget;
        window.Activate();
        // comme sur Mac : les services démarrent une fois la fenêtre ouverte
        TMDbCache.Shared.SetDirectory(AppPaths.Cache("TMDb"));
        IPTVStore.Shared.Start();
        LibraryStore.Shared.Start();
        DownloadsModel.Shared.Start();
        MyPrefs.Shared.MigrateIfNeeded();
        TrackerModel.Shared.Start();
        // copie d'essai pilotée par un script (CI)
        var es = Array.IndexOf(args, "--essai");
        if (Essai.Enabled && es >= 0 && es + 1 < args.Length) _ = EssaiScript.Run(args[es + 1], window);
    }

    [STAThread]
    static int Main(string[] args)
    {
        var i = Array.IndexOf(args, "--selftest");
        if (i >= 0 && i + 1 < args.Length) return SelfTest.Headless(args[i + 1]);
        // ce que contient l'exe (pour la CI) : jamais les clés elles-mêmes
        if (args.Contains("--build-info")) { SelfTest.BuildInfo(); return 0; }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(args);
        });
        return args.Contains("--selftest-window") ? SelfTest.Exit : 0;
    }
}
