using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using Windows.UI.Text;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace Strapontin.App.Ui;

/// Couleurs et mesures de l'app (les mêmes que sur Mac).
static class Theme
{
    /// Rouge velours : sélection, bouton principal, progression, pastilles. Texte blanc dessus : contraste 7:1.
    public static readonly Color Accent = Color.FromArgb(255, 0xB3, 0x12, 0x2E);
    /// Le même rouge, éclairci pour du texte ou une icône sur fond sombre (contraste AA ≥ 4.5:1).
    public static readonly Color AccentText = Color.FromArgb(255, 0xF2, 0x5C, 0x6E);
    /// Noir chaud de salle de cinéma (pas du noir pur).
    public static readonly Color Background = Color.FromArgb(255, 0x11, 0x0E, 0x10);
    public static readonly Color Top = Color.FromArgb(255, 0x1C, 0x12, 0x14);
    public const double Margin = 48;
    public const double Corner = 12;

    public static SolidColorBrush Brush(Color c) => new(c);
    public static SolidColorBrush White(double opacity) => new(Color.FromArgb((byte)(255 * opacity), 255, 255, 255));
    public static SolidColorBrush Black(double opacity) => new(Color.FromArgb((byte)(255 * opacity), 0, 0, 0));
    public static readonly SolidColorBrush AccentBrush = new(Accent);
    public static readonly SolidColorBrush AccentTextBrush = new(AccentText);
    public static readonly SolidColorBrush Secondary = White(0.6);

    /// Fond des pages : très léger dégradé, plus chaud en haut, comme la lumière de l'écran.
    public static Brush Backdrop() => new LinearGradientBrush
    {
        StartPoint = new(0.5, 0), EndPoint = new(0.5, 0.45),
        GradientStops = { new GradientStop { Color = Top, Offset = 0 }, new GradientStop { Color = Background, Offset = 1 } },
    };

    /// Verre dépoli des contrôles par-dessus la vidéo (pas de flou possible au-dessus de mpv : un voile sombre).
    public static readonly SolidColorBrush Glass = new(Color.FromArgb(0x9A, 0x26, 0x24, 0x28));
    public static readonly SolidColorBrush GlassStroke = White(0.12);
}

/// Glyphes de Segoe Fluent Icons (les icônes système de Windows 11, Segoe MDL2 sur Windows 10).
static class Icons
{
    public const string Play = "", Pause = "", Close = "", Info = "", Back10 = "", Forward10 = "",
        Previous = "", Next = "", Episodes = "", Captions = "", Mini = "", MiniExit = "",
        FullScreen = "", ExitFullScreen = "", Mute = "", Volume0 = "", Volume1 = "", Volume2 = "",
        Volume3 = "", Up = "", Down = "", Star = "", StarFill = "", Undo = "", Check = "",
        Download = "", Calendar = "", Minus = "", More = "", Tv = "", Refresh = "", Antenna = "",
        Search = "", Home = "", Heart = "", Compass = "", List = "", Live = "", History = "",
        Settings = "", Folder = "", Delete = "", Add = "", Film = "", Storage = "", Link = "",
        Warning = "", Dial = "", Box = "", Chevron = "", ChevronLeft = "", Pin = "", Eye = "",
        Sparkle = "", Person = "", Globe = "", Filter = "", Sort = "", Edit = "", Copy = "";

    public static FontIcon Make(string glyph, double size = 14, Brush? color = null) =>
        new() { Glyph = glyph, FontSize = size, FontFamily = Font, Foreground = color ?? Theme.White(1) };

    public static readonly FontFamily Font = new("Segoe Fluent Icons,Segoe MDL2 Assets");
}

/// Petites fabriques façon SwiftUI : l'interface est écrite en C#, sans XAML.
static class K
{
    public static TextBlock Text(string text, double size = 13, FontWeight? weight = null, Brush? color = null, int lines = 0,
                                 bool wrap = false, double tracking = 0)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = color ?? Theme.White(1),
            TextTrimming = TextTrimming.CharacterEllipsis, CharacterSpacing = (int)(tracking * 1000 / Math.Max(1, size)),
        };
        if (lines > 0) t.MaxLines = lines;
        if (wrap || lines > 1) t.TextWrapping = TextWrapping.WrapWholeWords;
        return t;
    }

    public static TextBlock Caps(string text, double size = 11, Brush? color = null) =>
        Text(text.ToUpperInvariant(), size, FontWeights.ExtraBold, color ?? Theme.White(0.65), tracking: 0.8);

    public static StackPanel V(double spacing, params UIElement?[] children)
    {
        var s = new StackPanel { Orientation = Orientation.Vertical, Spacing = spacing };
        foreach (var c in children) if (c != null) s.Children.Add(c);
        return s;
    }

    public static StackPanel H(double spacing, params UIElement?[] children)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) if (c != null) s.Children.Add(c);
        return s;
    }

    /// Trois zones sur une ligne : à gauche, au centre, à droite (le centre reste centré).
    public static Grid Row3(UIElement? left, UIElement? center, UIElement? right)
    {
        var g = new Grid();
        if (left is FrameworkElement l) { l.HorizontalAlignment = HorizontalAlignment.Left; l.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(l); }
        if (center is FrameworkElement c) { c.HorizontalAlignment = HorizontalAlignment.Center; c.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(c); }
        if (right is FrameworkElement r) { r.HorizontalAlignment = HorizontalAlignment.Right; r.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(r); }
        return g;
    }

    /// Grille à colonnes : « Auto », « * », nombres en pixels.
    public static Grid Columns(string spec, params UIElement?[] children)
    {
        var g = new Grid();
        foreach (var part in spec.Split(','))
        {
            var p = part.Trim();
            g.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = p == "Auto" ? GridLength.Auto : p.EndsWith('*') ? new GridLength(p.Length == 1 ? 1 : double.Parse(p[..^1]), GridUnitType.Star)
                    : new GridLength(double.Parse(p)),
            });
        }
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i] is not { } c) continue;
            Grid.SetColumn((FrameworkElement)c, i);
            g.Children.Add(c);
        }
        return g;
    }

    public static Border Box(UIElement? child, Brush? background = null, double corner = 0, Thickness? padding = null, Brush? stroke = null)
    {
        var b = new Border
        {
            Child = child, Background = background, CornerRadius = new CornerRadius(corner), Padding = padding ?? new Thickness(0),
        };
        if (stroke != null) { b.BorderBrush = stroke; b.BorderThickness = new Thickness(1); }
        return b;
    }

    public static T Pad<T>(this T e, double h, double v) where T : FrameworkElement { e.Margin = new Thickness(h, v, h, v); return e; }
    public static T Pad<T>(this T e, double l, double t, double r, double b) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }
    public static T Align<T>(this T e, HorizontalAlignment h, VerticalAlignment v) where T : FrameworkElement
    {
        e.HorizontalAlignment = h; e.VerticalAlignment = v; return e;
    }
    public static T Size<T>(this T e, double w = double.NaN, double h = double.NaN) where T : FrameworkElement { e.Width = w; e.Height = h; return e; }
    public static T Tip<T>(this T e, string tip) where T : DependencyObject { ToolTipService.SetToolTip(e, tip); return e; }
    public static T Hidden<T>(this T e, bool hidden) where T : UIElement { e.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible; return e; }
    public static T NoHit<T>(this T e) where T : UIElement { e.IsHitTestVisible = false; return e; }

    /// Réglage sur place d'un objet tout juste créé.
    public static T Also<T>(this T o, Action<T> a) { a(o); return o; }

    public static Rectangle Fill(Brush b) => new() { Fill = b };

    /// Forme de pilule : rayon = moitié de la hauteur réelle. Un CornerRadius plus grand que l'élément (100, par
    /// exemple) n'est pas ramené au demi-côté comme en CSS : WinUI le réduit axe par axe, ce qui donne des coins
    /// elliptiques, et un bouton large prend une forme d'ellipse aplatie.
    public static T Capsule<T>(this T e) where T : FrameworkElement
    {
        void Apply()
        {
            var r = new CornerRadius(Math.Max(0, Math.Min(e.ActualHeight, e.ActualWidth) / 2));
            switch (e)
            {
                case Control c: c.CornerRadius = r; break;
                case Border b: b.CornerRadius = r; break;
                case Grid g: g.CornerRadius = r; break;
                case StackPanel s: s.CornerRadius = r; break;
            }
        }
        Apply();
        e.SizeChanged += (_, _) => Apply();
        return e;
    }

    /// Bouton sans décor : tout son contenu est cliquable.
    public static Button Plain(UIElement content, Action action)
    {
        var b = new Button
        {
            Content = content, Padding = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.White(0.06);
        b.Resources["ButtonBackgroundPressed"] = Theme.White(0.1);
        // désactivé : pas de fond gris de bouton système, le contenu dit lui-même son état
        b.Resources["ButtonBackgroundDisabled"] = new SolidColorBrush(Colors.Transparent);
        b.Resources["ButtonBorderBrushDisabled"] = new SolidColorBrush(Colors.Transparent);
        b.Click += (_, _) => action();
        return b;
    }

    /// Bouton rond en verre (contrôles du lecteur).
    public static Button GlassCircle(string glyph, double size, Action action, double iconSize = 14, bool filled = true)
    {
        var b = new Button
        {
            Width = size, Height = size, Padding = new Thickness(0), CornerRadius = new CornerRadius(size / 2),
            Content = Icons.Make(glyph, iconSize), Background = filled ? Theme.Glass : new SolidColorBrush(Colors.Transparent),
            BorderBrush = filled ? Theme.GlassStroke : null, BorderThickness = new Thickness(filled ? 1 : 0),
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.White(filled ? 0.28 : 0.12);
        b.Resources["ButtonBackgroundPressed"] = Theme.White(0.35);
        b.Resources["ButtonForegroundPointerOver"] = Theme.White(1);
        b.Click += (_, _) => action();
        return b;
    }

    /// Bouton pilule en verre (« Épisodes », « Passer l'intro »).
    public static Button GlassCapsule(UIElement content, Action action, Thickness? padding = null)
    {
        var b = new Button
        {
            Content = content, Padding = padding ?? new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(100),
            Background = Theme.Glass, BorderBrush = Theme.GlassStroke, BorderThickness = new Thickness(1), Foreground = Theme.White(1),
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.White(0.28);
        b.Resources["ButtonBackgroundPressed"] = Theme.White(0.35);
        b.Click += (_, _) => action();
        return b.Capsule();
    }

    public static StackPanel Label(string text, string glyph, double size = 12, FontWeight? weight = null, Brush? color = null) =>
        H(6, Icons.Make(glyph, size - 1, color), Text(text, size, weight ?? FontWeights.SemiBold, color));

    public static HyperlinkButton Link(string text, Action action, double size = 12)
    {
        var b = new HyperlinkButton { Content = text, FontSize = size, Padding = new Thickness(0), Foreground = Theme.AccentTextBrush };
        b.Click += (_, _) => action();
        return b;
    }

    /// Le pied de page d'une liste en cours de chargement.
    public static ProgressRing Spinner(double size = 16) => new() { IsActive = true, Width = size, Height = size };
}

/// Une image TMDb (adresse) ou locale (chemin), chargée sans bloquer ; rien tant qu'elle n'est pas là.
static class Img
{
    public static Image Remote(string? urlOrPath, Stretch stretch = Stretch.UniformToFill, int decodeWidth = 0) =>
        Images.View(urlOrPath, stretch, decodeWidth);

    /// Image JPEG ou PNG en mémoire (vignettes de la barre de temps).
    public static async Task<BitmapImage?> FromBytes(byte[] data, int decodeWidth = 0)
    {
        try
        {
            using var s = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await s.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(data));
            await s.FlushAsync();
            s.Seek(0);
            var bmp = new BitmapImage();
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            await bmp.SetSourceAsync(s);
            return bmp;
        }
        catch (Exception e)
        {
            if (Essai.Enabled && decodeFailures++ < 3) Essai.Say($"décodage d'image : {e.GetType().Name} {e.Message}");
            return null;
        }
    }

    static int decodeFailures;
}

/// Lien entre un modèle observé et un morceau d'interface : `apply` est rappelé (sur le fil de l'interface)
/// quand une des propriétés citées change, tant que l'élément est affiché.
static class Bind
{
    public static T Watch<T>(this T element, INotifyPropertyChanged source, Action apply, params string[] properties) where T : FrameworkElement =>
        Watch(element, source, apply, true, properties);

    public static T Watch<T>(this T element, INotifyPropertyChanged source, Action apply, bool now, params string[] properties) where T : FrameworkElement
    {
        var set = properties.Length == 0 ? null : new HashSet<string>(properties);
        var queued = false;
        void Changed(object? _, PropertyChangedEventArgs e)
        {
            // un nom vide veut dire « tout a changé » (convention INotifyPropertyChanged)
            if (set != null && !string.IsNullOrEmpty(e.PropertyName) && !set.Contains(e.PropertyName)) return;
            if (queued) return;
            queued = true;
            // regroupées : plusieurs changements d'un coup ne redessinent qu'une fois
            // une vue qui échoue à se mettre à jour est notée (Logs\crash.log) ; elle n'arrête pas l'app
            element.DispatcherQueue.TryEnqueue(() =>
            {
                queued = false;
                try { apply(); } catch (Exception ex) { CrashLog.Write("mise à jour de vue", ex); }
            });
        }
        var attached = false;
        void Attach() { if (attached) return; attached = true; source.PropertyChanged += Changed; if (now) apply(); }
        void Detach() { if (!attached) return; attached = false; source.PropertyChanged -= Changed; }
        element.Loaded += (_, _) => Attach();
        element.Unloaded += (_, _) => Detach();
        if (now) apply();
        return element;
    }
}

/// Une zone reconstruite en entier quand ses modèles changent (l'équivalent d'un `body` SwiftUI) : pour les parties
/// dont la forme change, pas pour ce qui bouge dix fois par seconde.
sealed class Reactive : ContentControl
{
    readonly Func<UIElement?> build;

    public Reactive(Func<UIElement?> build, params (INotifyPropertyChanged Source, string[] Properties)[] sources)
    {
        this.build = build;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        foreach (var (s, p) in sources) this.Watch(s, Rebuild, false, p);
        Rebuild();
        // hors de l'arbre (contenu d'un menu fermé, page cachée), la zone n'écoute pas ses modèles : ce qui a changé
        // entre-temps est rattrapé quand elle réapparaît. Sans ça, le menu des pistes restait sur « Aucune piste »,
        // construit avant que le fichier soit ouvert. Le premier affichage juste après la construction n'en a pas besoin.
        var built = DateTime.UtcNow;
        var shown = false;
        Loaded += (_, _) =>
        {
            if (shown || DateTime.UtcNow - built > TimeSpan.FromMilliseconds(500)) Rebuild();
            shown = true;
        };
    }

    bool deferred;

    /// Pas pendant qu'un menu contextuel est ouvert (les boîtes et les flyouts, eux, contiennent parfois des zones à jour) : reconstruire retirerait l'élément d'où le menu est parti (la
    /// carte d'un téléchargement, rafraîchie à chaque relevé), et le menu se fermerait sans exécuter l'élément cliqué.
    public void Rebuild()
    {
        if (XamlRoot is { } root && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is MenuFlyoutPresenter))
        {
            if (deferred) return;
            deferred = true;
            UiThread.After(TimeSpan.FromMilliseconds(300), () => { deferred = false; Rebuild(); });
            return;
        }
        Content = build();
    }

    public static (INotifyPropertyChanged, string[]) On(INotifyPropertyChanged source, params string[] properties) => (source, properties);
}
