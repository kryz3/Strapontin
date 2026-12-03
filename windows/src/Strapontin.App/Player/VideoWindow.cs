using System.Runtime.InteropServices;
using Strapontin.App.Interop;
using static Strapontin.App.Interop.Win32;

namespace Strapontin.App.Player;

/// La fenêtre où mpv dessine (option `wid`) : une fenêtre Win32 noire, sans cadre visible, qui porte le titre et
/// l'icône dans la barre des tâches. Les contrôles sont dans une fenêtre WinUI transparente posée dessus
/// (`OverlayWindow`) : une vidéo D3D et du XAML ne peuvent pas se superposer dans la même fenêtre.
sealed class VideoWindow : IDisposable
{
    const string ClassName = "StrapontinVideo";
    static readonly Dictionary<IntPtr, VideoWindow> Live = [];
    static readonly WndProc Proc = Dispatch;   // gardé en vie : Windows l'appelle
    static bool registered;

    public IntPtr Handle { get; }
    public bool IsFullscreen { get; private set; }
    WINDOWPLACEMENT saved;
    int savedStyle;

    /// La zone de la fenêtre a bougé (déplacement, taille, plein écran) : la fenêtre des contrôles suit.
    public event Action? BoundsChanged;
    /// Fermeture demandée (Alt+F4, barre des tâches) : le lecteur décide.
    public event Action? CloseRequested;
    public event Action? Activated;
    public event Action<bool>? Minimized;
    public event Action? Destroyed;

    public VideoWindow(string title, int width = 1280, int height = 720)
    {
        var instance = GetModuleHandle(null);
        if (!registered)
        {
            var wc = new WNDCLASSEX
            {
                Size = Marshal.SizeOf<WNDCLASSEX>(), Style = 0x0003 /* CS_HREDRAW | CS_VREDRAW */,
                WndProc = Marshal.GetFunctionPointerForDelegate(Proc), Instance = instance,
                Cursor = LoadCursor(IntPtr.Zero, IDC_ARROW), Background = CreateSolidBrush(0x000000), ClassName = ClassName,
            };
            RegisterClassEx(ref wc);
            registered = true;
        }
        // centrée sur l'écran principal, à l'échelle de l'écran
        var scale = 1.0;
        Handle = CreateWindowEx(WS_EX_APPWINDOW, ClassName, title,
                                WS_POPUP | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_CLIPCHILDREN,
                                0, 0, width, height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (Handle == IntPtr.Zero) throw new InvalidOperationException($"fenêtre vidéo : erreur {Marshal.GetLastWin32Error()}");
        Live[Handle] = this;
        scale = GetDpiForWindow(Handle) / 96.0;
        var screen = MonitorBounds(Handle);
        int w = (int)(width * scale), h = (int)(height * scale);
        w = Math.Min(w, screen.Width); h = Math.Min(h, screen.Height);
        SetWindowPos(Handle, IntPtr.Zero, screen.Left + (screen.Width - w) / 2, screen.Top + (screen.Height - h) / 2, w, h,
                     SWP_NOZORDER | SWP_FRAMECHANGED);
        DarkTitleBar(Handle);
        SetIcon(Handle);
    }

    public void Show() { ShowWindow(Handle, SW_SHOW); SetForegroundWindow(Handle); }
    public string Title { set => SetWindowText(Handle, value); }
    public bool IsMaximized => IsZoomed(Handle);

    /// Zone cliente en pixels écran (là où va la fenêtre des contrôles).
    public RECT ScreenBounds
    {
        get
        {
            GetClientRect(Handle, out var r);
            var p = new POINT();
            ClientToScreen(Handle, ref p);
            return new RECT { Left = p.X, Top = p.Y, Right = p.X + r.Width, Bottom = p.Y + r.Height };
        }
    }

    public void ToggleMaximize() => ShowWindow(Handle, IsZoomed(Handle) ? SW_RESTORE : SW_SHOWMAXIMIZED);
    public void Minimize() => ShowWindow(Handle, SW_MINIMIZE);

    public void SetFullscreen(bool on)
    {
        if (on == IsFullscreen) return;
        if (on)
        {
            saved = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            GetWindowPlacement(Handle, ref saved);
            savedStyle = (int)GetWindowLongPtr(Handle, GWL_STYLE);
            SetWindowLongPtr(Handle, GWL_STYLE, (IntPtr)((savedStyle & ~WS_THICKFRAME) | WS_VISIBLE));
            var m = MonitorBounds(Handle);
            SetWindowPos(Handle, IntPtr.Zero, m.Left, m.Top, m.Width, m.Height, SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
        }
        else
        {
            SetWindowLongPtr(Handle, GWL_STYLE, (IntPtr)savedStyle);
            SetWindowPlacement(Handle, ref saved);
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        IsFullscreen = on;
        BoundsChanged?.Invoke();
    }

    WINDOWPLACEMENT? beforeMini;
    public bool IsMini => beforeMini != null;

    /// Mini-lecteur : petite fenêtre toujours au premier plan dans le coin bas droit de l'écran ; false la remet comme avant.
    public void SetMini(bool on)
    {
        if (on == IsMini) return;
        if (on)
        {
            if (IsFullscreen) SetFullscreen(false);
            var p = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            GetWindowPlacement(Handle, ref p);
            beforeMini = p;
            var s = GetDpiForWindow(Handle) / 96.0;
            int w = (int)(480 * s), h = (int)(270 * s), margin = (int)(20 * s);
            var work = MonitorWork(Handle);
            if (IsZoomed(Handle)) ShowWindow(Handle, SW_RESTORE);
            SetWindowPos(Handle, HWND_TOPMOST, work.Right - w - margin, work.Bottom - h - margin, w, h, SWP_SHOWWINDOW);
        }
        else
        {
            var p = beforeMini!.Value;
            beforeMini = null;
            SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            SetWindowPlacement(Handle, ref p);
        }
        BoundsChanged?.Invoke();
    }

    /// Copie d'essai : taille et niveau de la fenêtre.
    public string Describe()
    {
        GetWindowRect(Handle, out var r);
        return $"{r.Width}x{r.Height} niveau={(IsMini ? "premier-plan" : "normal")}";
    }

    /// Déplacer la fenêtre (depuis la barre du haut des contrôles) ou la redimensionner par un bord.
    public void BeginMove() => BeginSystemDrag(Handle, HTCAPTION);
    public void BeginResize(int hit) => BeginSystemDrag(Handle, hit);

    public void Dispose()
    {
        if (Live.ContainsKey(Handle)) DestroyWindow(Handle);
    }

    static IntPtr Dispatch(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!Live.TryGetValue(hwnd, out var w)) return DefWindowProc(hwnd, msg, wParam, lParam);
        switch (msg)
        {
            case WM_NCCALCSIZE when wParam != IntPtr.Zero:
                // pas de cadre dessiné : la zone cliente occupe toute la fenêtre (le bord reste redimensionnable
                // par la fenêtre des contrôles) ; maximisée, on reste dans l'écran
                if (IsZoomed(hwnd))
                {
                    var r = Marshal.PtrToStructure<RECT>(lParam);
                    var m = MonitorWork(hwnd);
                    Marshal.StructureToPtr(m, lParam, false);
                    _ = r;
                }
                return IntPtr.Zero;
            case WM_MOVE:
            case WM_SIZE:
            case WM_WINDOWPOSCHANGED:
                if (msg == WM_SIZE) w.Minimized?.Invoke(wParam == SIZE_MINIMIZED);
                w.BoundsChanged?.Invoke();
                break;
            case WM_ACTIVATE when (wParam & 0xFFFF) != 0:
                w.Activated?.Invoke();
                break;
            case WM_CLOSE:
                w.CloseRequested?.Invoke();
                return IntPtr.Zero;
            case WM_GETMINMAXINFO:
            {
                var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                var s = GetDpiForWindow(hwnd) / 96.0;
                info.MinTrackSize = new POINT { X = (int)(480 * s), Y = (int)(270 * s) };
                Marshal.StructureToPtr(info, lParam, false);
                return IntPtr.Zero;
            }
            case WM_DESTROY:
                Live.Remove(hwnd);
                w.Destroyed?.Invoke();
                break;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    static RECT MonitorWork(IntPtr hwnd)
    {
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi);
        return mi.Work;
    }
}
