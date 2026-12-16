using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Strapontin.App.Interop;
using Windows.Graphics;
using static Strapontin.App.Interop.Win32;

namespace Strapontin.App.Player;

/// La fenêtre des contrôles : WinUI, transparente, sans cadre, posée exactement sur la fenêtre vidéo et
/// possédée par elle (toujours au-dessus, réduite avec elle, pas de bouton dans la barre des tâches).
/// Elle reçoit tous les clics et le clavier ; la vidéo dessous n'en reçoit aucun.
sealed class OverlayWindow : Window
{
    public IntPtr Handle { get; }
    public Grid Root { get; } = new() { Background = new SolidColorBrush(Colors.Transparent) };
    readonly VideoWindow video;
    bool closed;

    public OverlayWindow(VideoWindow video)
    {
        this.video = video;
        SystemBackdrop = new TransparentBackdrop();
        Content = Root;
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        // possédée par la fenêtre vidéo, sans entrée à elle dans la barre des tâches
        SetWindowLongPtr(Handle, GWLP_HWNDPARENT, video.Handle);
        var ex = (int)GetWindowLongPtr(Handle, GWL_EXSTYLE);
        SetWindowLongPtr(Handle, GWL_EXSTYLE, (IntPtr)((ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW));
        // Le fond transparent du compositeur ne suffit pas : la fenêtre WinUI garde une surface de redirection Win32,
        // peinte en noir sous le XAML, qui cachait toute la vidéo (vu sur une vraie carte graphique, pas en CI). Le
        // cadre DWM étendu à toute la fenêtre rend cette surface transparente ; seul le XAML reste visible.
        var glass = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(Handle, ref glass);

        video.BoundsChanged += Follow;
        video.Minimized += m => { if (!closed) { if (m) AppWindow.Hide(); else { AppWindow.Show(); Follow(); } } };
        // un clic sur le bord de la fenêtre vidéo l'active : le clavier revient aux contrôles
        video.Activated += () => { if (!closed) SetForegroundWindow(Handle); };
        Closed += (_, _) => { closed = true; ShowCursorAgain(); };
        Root.PointerMoved += (_, _) => { ShowCursorAgain(); Activity?.Invoke(); };
        Root.PointerPressed += (_, _) => Activity?.Invoke();
        Root.PointerWheelChanged += (_, _) => Activity?.Invoke();
        Follow();
    }

    /// Souris bougée, clic, molette : les contrôles reviennent.
    public event Action? Activity;

    bool cursorHidden;

    /// Curseur caché jusqu'au prochain mouvement de la souris (contrôles masqués pendant la lecture).
    public void HideCursor()
    {
        if (cursorHidden || closed) return;
        cursorHidden = true;
        ShowCursor(false);
    }

    void ShowCursorAgain()
    {
        if (!cursorHidden) return;
        cursorHidden = false;
        ShowCursor(true);
    }

    /// Recouvre la zone de la vidéo, au pixel près.
    public void Follow()
    {
        if (closed) return;
        var r = video.ScreenBounds;
        if (r.Width <= 0 || r.Height <= 0) return;
        AppWindow.MoveAndResize(new RectInt32(r.Left, r.Top, r.Width, r.Height));
    }

    public void ShowOver()
    {
        Follow();
        Activate();
    }
}
