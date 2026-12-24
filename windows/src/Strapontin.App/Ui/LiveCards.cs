using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Strapontin.App.Ui;

/// Vignettes de la TV en streaming : chaînes (logo, programme en cours) et titres du catalogue IPTV.
static partial class KCards
{
    /// Logo d'une chaîne, ou son nom écrit en gros s'il n'y a pas d'image.
    /// `collapsed` : taille fixe, et rien du tout si l'image ne vient pas (le nom est déjà écrit à côté).
    public static FrameworkElement ChannelLogo(string? logo, string name, double fontSize = 13, Windows.Foundation.Size? collapsed = null)
    {
        var g = new Grid();
        var fallback = K.Text(name, fontSize, FontWeights.Bold, Theme.White(0.85), lines: 2);
        fallback.TextAlignment = TextAlignment.Center;
        fallback.HorizontalAlignment = HorizontalAlignment.Center;
        fallback.VerticalAlignment = VerticalAlignment.Center;
        if (collapsed is { } size) { g.Width = size.Width; g.Height = size.Height; }
        else g.Children.Add(fallback);
        if (string.IsNullOrEmpty(logo))
        {
            if (collapsed != null) g.Visibility = Visibility.Collapsed;
            return g;
        }
        var img = Images.View(logo, Stretch.Uniform, failed: () => { if (collapsed != null) g.Visibility = Visibility.Collapsed; });
        // l'image arrivée remplace le nom
        img.RegisterPropertyChangedCallback(Image.SourceProperty, (_, _) => fallback.Visibility = img.Source == null ? Visibility.Visible : Visibility.Collapsed);
        if (img.Source != null) fallback.Visibility = Visibility.Collapsed;
        g.Children.Add(img);
        return g;
    }

    /// Une chaîne : logo sur fond gris, numéro, programme en cours et sa progression ; clic = lecture.
    /// `width` : largeur fixe dans les rangées ; libre (200 à 260) dans les grilles.
    public static FrameworkElement ChannelCard(IPTVEntry channel, double? width = 240)
    {
        var store = IPTVStore.Shared;
        var (now, _) = store.NowNext(channel);
        var variants = store.Variants(channel);

        var sheen = Sheen();
        var play = PlayDisc();
        var art = new AspectBox(9.0 / 16,
            new Border { Background = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops = { new GradientStop { Color = Gray(0.21), Offset = 0 }, new GradientStop { Color = Gray(0.12), Offset = 1 } },
            } },
            ChannelLogo(channel.Logo, channel.Name, 18).Pad(30, 24),
            BottomShade(0.5, 0.55))
        { CornerRadius = new CornerRadius(Theme.Corner) };

        var foot = new Grid { Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
        if (channel.Number is { } n)
            foot.Children.Add(K.Box(K.Text($"{n}", 11, FontWeights.Bold), Theme.Black(0.5), 8, new Thickness(6, 2, 6, 2))
                .Align(HorizontalAlignment.Left, VerticalAlignment.Bottom));
        play.HorizontalAlignment = HorizontalAlignment.Right;
        foot.Children.Add(play);
        art.Children.Add(foot);
        if (now is { } p && p.Stop > p.Start)
        {
            var done = Math.Clamp((DateTimeOffset.Now - p.Start).TotalSeconds / (p.Stop - p.Start).TotalSeconds, 0, 1);
            art.Children.Add(Strip(done, Theme.AccentBrush, Theme.White(0.3), 3, 12, 4));
        }
        art.Children.Add(sheen);
        if (store.IsFavorite(channel))
            art.Children.Add(Icons.Make(Icons.StarFill, 11, new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xD6, 0x0A)))
                .Align(HorizontalAlignment.Right, VerticalAlignment.Top).Pad(0, 9, 9, 0).NoHit());
        art.Shadow = new ThemeShadow();
        art.Translation = new System.Numerics.Vector3(0, 0, 12);

        var subtitle = now?.Title ?? store.GroupTitle.GetValueOrDefault(channel.Id) ?? channel.Group;
        var content = K.V(9, art, K.Text(channel.Name, 13, FontWeights.SemiBold, lines: 1), K.Text(subtitle, 12, null, Theme.Secondary, lines: 1));
        var card = Card(content, () => PlayerSession.PlayLive(channel));
        if (width is { } w) card.Width = w;
        else { card.MinWidth = 200; card.MaxWidth = 260; }
        Motion.HoverScale(card, art, 1.04f, h => { sheen.Opacity = h ? 1 : 0; play.Opacity = h ? 1 : 0; play.Scale = h ? System.Numerics.Vector3.One : new(0.6f, 0.6f, 1); });
        // les noms bruts de la playlist, au survol prolongé
        if (variants.Count > 0) card.Tip(string.Join("\n", variants.Select(v => $"{v.Label} — {v.RawName}")));
        card.Menu(() =>
        {
            var m = new MenuFlyout();
            m.Items.Add(Item(store.IsFavorite(channel) ? "Retirer des favoris" : "Ajouter aux favoris", () => store.ToggleFavorite(channel)));
            if (variants.Count > 1)
            {
                var sub = new MenuFlyoutSubItem { Text = "Qualité par défaut" };
                var preferred = store.PreferredVariant(channel)?.Id;
                foreach (var v in variants)
                {
                    var id = v.Id;
                    sub.Items.Add(new ToggleMenuFlyoutItem { Text = v.Label, IsChecked = preferred == id }
                        .Also(t => t.Click += (_, _) => store.ChooseQuality(id, channel)));
                }
                m.Items.Add(sub);
            }
            return m;
        });
        return card;
    }

    /// Un titre IPTV trouvé par la recherche (souvent inconnu de TMDb) : même format que les affiches.
    public static FrameworkElement VODCard(VODRef r)
    {
        IPTVStore.Shared.Remember(r);
        var title = VODTitle.Clean(r.Name);
        var kind = r.Kind == IPTVKind.Series ? MediaKind.Tv : MediaKind.Movie;
        var art = new AspectBox(1.5, new Border { Background = new LinearGradientBrush
        {
            StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
            GradientStops = { new GradientStop { Color = Gray(0.2), Offset = 0 }, new GradientStop { Color = Gray(0.11), Offset = 1 } },
        } })
        { CornerRadius = new CornerRadius(Theme.Corner) };
        var generic = GenericPoster(title, kind, r.Year?.ToString());
        if (r.Poster is { Length: > 0 } poster)
        {
            generic.Visibility = Visibility.Collapsed;
            art.Children.Add(generic);
            art.Children.Add(Images.View(poster, failed: () => generic.Visibility = Visibility.Visible));
        }
        else art.Children.Add(generic);
        art.Shadow = new ThemeShadow();
        art.Translation = new System.Numerics.Vector3(0, 0, 12);
        var meta = string.Join(" · ", new[] { kind == MediaKind.Tv ? "Série" : "Film", r.Year?.ToString(), IPTVVOD.SourceLabel(r.Name) }
            .Where(s => !string.IsNullOrEmpty(s)));
        var content = K.V(8, art, K.Text(title, 13, FontWeights.SemiBold, lines: 1), K.Text(meta, 12, null, Theme.Secondary, lines: 1));
        var card = Card(content, () => Nav.Shared.Open($"vod:{r.Id}"));
        card.Width = 160;
        Motion.HoverScale(card, art, 1.04f);
        return card;
    }
}
