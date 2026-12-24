using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Strapontin.App.Ui;

/// Une boîte dont la hauteur suit la largeur (affiche 2:3, vignette 16:9).
sealed class AspectBox : Grid
{
    /// hauteur / largeur
    public double Ratio { get; }

    public AspectBox(double ratio, params UIElement?[] layers)
    {
        Ratio = ratio;
        foreach (var l in layers) if (l != null) Children.Add(l);
    }

    protected override Size MeasureOverride(Size available)
    {
        var w = !double.IsNaN(Width) ? Width : double.IsInfinity(available.Width) ? 168 : available.Width;
        var size = new Size(w, w * Ratio);
        base.MeasureOverride(size);
        return size;
    }

    protected override Size ArrangeOverride(Size final) => base.ArrangeOverride(new Size(final.Width, final.Width * Ratio));
}

/// Grille adaptative, comme `GridItem(.adaptive(minimum:maximum:))` : autant de colonnes que possible d'au moins
/// `Min` de large ; les cartes s'élargissent jusqu'à `Max`, puis la grille reste alignée à gauche.
sealed class FlowGrid : Panel
{
    public double Min { get; init; } = 160;
    public double Max { get; init; } = 210;
    public double Spacing { get; init; } = 28;
    public double RowSpacing { get; init; } = 34;

    double itemWidth;
    int columns = 1;

    protected override Size MeasureOverride(Size available)
    {
        var w = double.IsInfinity(available.Width) ? Min * 6 + Spacing * 5 : available.Width;
        columns = Math.Max(1, (int)Math.Floor((w + Spacing) / (Min + Spacing)));
        itemWidth = Math.Min(Max, (w - Spacing * (columns - 1)) / columns);
        double y = 0, rowHeight = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Measure(new Size(itemWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, Children[i].DesiredSize.Height);
            if (i % columns == columns - 1 || i == Children.Count - 1)
            {
                y += rowHeight + (i == Children.Count - 1 ? 0 : RowSpacing);
                rowHeight = 0;
            }
        }
        return new Size(w, y);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double y = 0, rowHeight = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            var col = i % columns;
            if (col == 0 && i > 0) { y += rowHeight + RowSpacing; rowHeight = 0; }
            var c = Children[i];
            c.Arrange(new Rect(col * (itemWidth + Spacing), y, itemWidth, c.DesiredSize.Height));
            rowHeight = Math.Max(rowHeight, c.DesiredSize.Height);
        }
        return final;
    }
}

static class Motion
{
    /// Survol façon Apple TV : la carte grossit un peu, en douceur ; `changed` reçoit l'état (reflet, bouton Lire…).
    public static void HoverScale(UIElement trigger, FrameworkElement target, float scale, Action<bool>? changed = null)
    {
        target.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(220) };
        target.SizeChanged += (_, e) => target.CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
        void Set(bool h)
        {
            target.Scale = h ? new Vector3(scale, scale, 1) : Vector3.One;
            changed?.Invoke(h);
        }
        trigger.PointerEntered += (_, _) => Set(true);
        trigger.PointerExited += (_, _) => Set(false);
        trigger.PointerCanceled += (_, _) => Set(false);
        trigger.PointerCaptureLost += (_, _) => Set(false);
    }

    /// Apparition en fondu (un élément qui arrive, un bouton qui se montre au survol).
    public static T Fades<T>(this T e, int ms = 180) where T : UIElement
    {
        e.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(ms) };
        return e;
    }
}

static partial class KCards
{
    /// Bouton sans aucun décor (ni fond au survol, ni bordure) : pour les cartes, dont le survol est l'agrandissement.
    public static Button Card(UIElement content, Action action)
    {
        var b = new Button
        {
            Content = content, Padding = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(Theme.Corner),
        };
        var clear = new SolidColorBrush(Colors.Transparent);
        foreach (var k in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed" })
            b.Resources[k] = clear;
        b.Resources["ButtonForegroundPointerOver"] = Theme.White(1);
        b.Resources["ButtonForegroundPressed"] = Theme.White(0.85);
        b.Click += (_, _) => action();
        return b;
    }

    /// Ce qui se passe au clic du milieu ou au bouton « précédent » de la souris est géré par la fenêtre ;
    /// ici, le clic droit ouvre le menu de la carte.
    public static void Menu(this FrameworkElement e, Func<MenuFlyout?> build)
    {
        e.ContextRequested += (s, args) =>
        {
            if (build() is not { } m) return;
            m.ShowAt(e, args.TryGetPosition(e, out var p) ? new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = p }
                                                         : new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions());
            args.Handled = true;
        };
    }

    public static MenuFlyoutItem Item(string text, Action action, bool destructive = false)
    {
        var i = new MenuFlyoutItem { Text = text };
        if (destructive) i.Foreground = Theme.Brush(Windows.UI.Color.FromArgb(255, 0xFF, 0x6B, 0x6B));
        i.Click += (_, _) => action();
        return i;
    }
}
