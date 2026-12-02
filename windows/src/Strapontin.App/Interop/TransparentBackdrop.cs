using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Strapontin.App.Interop;

/// Fond de fenêtre entièrement transparent : la fenêtre des contrôles laisse voir la vidéo dessous.
/// (Un pinceau transparent du compositeur système en guise de « backdrop ».)
sealed class TransparentBackdrop : SystemBackdrop
{
    static Windows.UI.Composition.Compositor? compositor;
    static object? queueController;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        target.SystemBackdrop = Compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        target.SystemBackdrop = null;
        base.OnTargetDisconnected(target);
    }

    static Windows.UI.Composition.Compositor Compositor
    {
        get
        {
            if (compositor != null) return compositor;
            // le compositeur système veut une file Windows.System.DispatcherQueue sur ce fil
            if (Windows.System.DispatcherQueue.GetForCurrentThread() == null)
            {
                var options = new DispatcherQueueOptions { Size = Marshal.SizeOf<DispatcherQueueOptions>(), ThreadType = 2, ApartmentType = 2 };
                CreateDispatcherQueueController(options, out var controller);
                queueController = controller;
            }
            return compositor = new Windows.UI.Composition.Compositor();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DispatcherQueueOptions { public int Size, ThreadType, ApartmentType; }

    [DllImport("CoreMessaging.dll")]
    static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);
}
