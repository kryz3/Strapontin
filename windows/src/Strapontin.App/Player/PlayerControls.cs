using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Strapontin.App.Ui;
using Strapontin.Mpv;
using Windows.System;
using Windows.UI.Core;

namespace Strapontin.App.Player;

/// Contrôles de lecture façon Apple TV, comme sur Mac : titre en bas à gauche, barre fine, gros boutons centrés,
/// panneau « Audio et sous-titres », carte « Épisode suivant », panneau Épisodes, direct.
sealed class PlayerControls : UserControl
{
    readonly PlayerSession s;
    readonly PlayerModel m;
    readonly PlayerHost host;
    readonly Grid root = new() { Background = new SolidColorBrush(Colors.Transparent) };
    readonly Grid chrome = new();
    Flyout? tracksFlyout;

    public static string Time(double s)
    {
        if (!double.IsFinite(s) || s < 0) return "--:--";
        var t = (long)s;
        return t >= 3600 ? $"{t / 3600}:{t % 3600 / 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    }

    public PlayerControls(PlayerSession session, PlayerHost host)
    {
        s = session;
        m = session.Model;
        this.host = host;
        IsTabStop = true;
        Content = root;
        RequestedTheme = ElementTheme.Dark;

        // clic : lecture / pause ; double clic : plein écran
        root.Tapped += (_, e) => { if (e.OriginalSource == root) s.TogglePause(); };
        root.DoubleTapped += (_, e) => { if (e.OriginalSource == root) s.ToggleFullScreen(); };

        BuildChrome();
        root.Children.Add(chrome);
        root.Children.Add(Cards());
        root.Children.Add(new Reactive(Episodes, Reactive.On(m, nameof(PlayerModel.EpisodesOpen), nameof(PlayerModel.SeriesId))));
        root.Children.Add(new Reactive(TopNotices, Reactive.On(m, nameof(PlayerModel.ResumedAt), nameof(PlayerModel.VolumeShown), nameof(PlayerModel.Live),
                                                           nameof(PlayerModel.SubDelayShown), nameof(PlayerModel.SubNotice))));
        root.Children.Add(new Reactive(TypedNumber, Reactive.On(m, nameof(PlayerModel.TypedNumber))).NoHit());
        root.Children.Add(new Reactive(Failed, Reactive.On(m, nameof(PlayerModel.Live))));
        root.Children.Add(new Reactive(InfoBox, Reactive.On(m, nameof(PlayerModel.Info))).NoHit());
        root.Children.Add(new Reactive(Help, Reactive.On(m, nameof(PlayerModel.ShowHelp), nameof(PlayerModel.Live))));

        KeyDown += OnKeyDown;
        CharacterReceived += OnCharacter;
        host.Surface.Overlay.Activity += s.Activity;
        host.Surface.Overlay.Activated += (_, _) => Focus(FocusState.Programmatic);
        Loaded += (_, _) => Focus(FocusState.Programmatic);
    }

    // MARK: clavier

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var shift = Down(VirtualKey.Shift);
        var ctrl = Down(VirtualKey.Control);
        PlayerKey? key = e.Key switch
        {
            VirtualKey.Space => PlayerKey.Space,
            VirtualKey.Left => PlayerKey.Left,
            VirtualKey.Right => PlayerKey.Right,
            VirtualKey.Up => PlayerKey.Up,
            VirtualKey.Down => PlayerKey.Down,
            VirtualKey.Back => PlayerKey.Back,
            VirtualKey.Escape => PlayerKey.Escape,
            VirtualKey.Enter => PlayerKey.Enter,
            _ => null,
        };
        if (key is { } k) { e.Handled = s.HandleKey(k, shift, ctrl, null); return; }
        // Ctrl+W : fermer, comme ⌘W
        if (ctrl && e.Key == VirtualKey.W) { s.ClosePlayer(); e.Handled = true; }
    }

    void OnCharacter(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        var c = e.Character;
        if (char.IsControl(c) || c == ' ') return;
        e.Handled = s.HandleKey(PlayerKey.Other, Down(VirtualKey.Shift), Down(VirtualKey.Control), c);
    }

    // MARK: barres

    void BuildChrome()
    {
        var gradient = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Windows.UI.Color.FromArgb(140, 0, 0, 0), Offset = 0 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0.22 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0.55 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(204, 0, 0, 0), Offset = 1 },
                },
            },
        };
        var top = K.Row3(
            NoFocus(K.GlassCircle(Icons.Close, 36, s.ClosePlayer).Tip("Fermer (Échap)")),
            null,
            NoFocus(K.GlassCircle(Icons.Info, 36, s.ToggleInfo).Tip("Infos techniques (I)")));
        top.Margin = new Thickness(24, 14, 24, 0);
        top.VerticalAlignment = VerticalAlignment.Top;
        var bottom = new Reactive(Bottom, Reactive.On(m, nameof(PlayerModel.Mini), nameof(PlayerModel.SeriesId), nameof(PlayerModel.HasNext),
                                                       nameof(PlayerModel.Live), nameof(PlayerModel.HasPrevious)))
        { VerticalAlignment = VerticalAlignment.Bottom };
        chrome.Children.Add(gradient);
        chrome.Children.Add(top);
        chrome.Children.Add(bottom);
        chrome.Watch(m, () =>
        {
            var visible = m.ControlsVisible || (tracksFlyout?.IsOpen ?? false);
            chrome.Opacity = visible ? 1 : 0;
            chrome.IsHitTestVisible = visible;
        }, nameof(PlayerModel.ControlsVisible));
        chrome.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) };
    }

    static T NoFocus<T>(T c) where T : Control { c.AllowFocusOnInteraction = false; c.IsTabStop = false; return c; }

    Button Transport(string glyph, double size, Action action) => NoFocus(K.GlassCircle(glyph, 48, action, size, filled: false));

    Button PlayPause(double size, double icon)
    {
        var b = NoFocus(K.GlassCircle(Icons.Pause, size, s.TogglePause, icon));
        b.Watch(m, () => ((FontIcon)b.Content).Glyph = m.Paused ? Icons.Play : Icons.Pause, nameof(PlayerModel.Paused));
        return b;
    }

    UIElement Bottom() => m.Live is { } live ? LiveBottom(live) : FileBottom();

    UIElement FileBottom()
    {
        var panel = new StackPanel { Spacing = 14, Margin = m.Mini ? new Thickness(16, 0, 16, 12) : new Thickness(44, 0, 44, 30) };
        if (!m.Mini)
        {
            var subtitle = K.Caps("", 11, Theme.White(0.7));
            var title = K.Text("", 26, FontWeights.Bold);
            var heading = K.V(3, subtitle, title);
            heading.Watch(m, () =>
            {
                subtitle.Text = m.Subtitle?.ToUpperInvariant() ?? "";
                subtitle.Visibility = m.Subtitle == null ? Visibility.Collapsed : Visibility.Visible;
                title.Text = m.Title;
                heading.Opacity = m.Scrubbing ? 0 : 1;
            }, nameof(PlayerModel.Subtitle), nameof(PlayerModel.Title), nameof(PlayerModel.Scrubbing));
            panel.Children.Add(heading);
        }
        panel.Children.Add(new Scrubber(s));
        var elapsed = K.Text("", 12, FontWeights.SemiBold, Theme.White(0.75));
        var left = K.Text("", 12, FontWeights.SemiBold, Theme.White(0.75));
        var times = K.Row3(elapsed, null, left);
        times.Margin = new Thickness(0, -6, 0, 0);
        times.Watch(m, () =>
        {
            elapsed.Text = Time(m.Position);
            left.Text = "-" + Time(Math.Max(0, m.Duration - m.Position));
        }, nameof(PlayerModel.Position), nameof(PlayerModel.Duration));
        panel.Children.Add(times);

        if (m.Mini)
        {
            // mini-lecteur : l'essentiel seulement
            panel.Children.Add(K.Row3(
                K.H(16, Transport(Icons.Back10, 16, () => s.SeekBy(-10)), PlayPause(42, 18), Transport(Icons.Forward10, 16, () => s.SeekBy(10))),
                null,
                NoFocus(K.GlassCircle(Icons.MiniExit, 34, s.ToggleMini, 13)).Tip("Agrandir (Maj+P)")));
            return panel;
        }

        var center = K.H(30, Transport(Icons.Back10, 22, () => s.SeekBy(-10)), PlayPause(64, 30), Transport(Icons.Forward10, 22, () => s.SeekBy(10)));
        var leftButtons = K.H(14);
        if (m.SeriesId != null)
        {
            var prev = NoFocus(K.GlassCircle(Icons.Previous, 38, s.PlayPrevious)).Tip(m.HasPrevious ? "Épisode précédent (Maj+N)" : "Premier épisode");
            prev.IsEnabled = m.HasPrevious;
            prev.Opacity = m.HasPrevious ? 1 : 0.4;
            leftButtons.Children.Add(prev);
            leftButtons.Children.Add(NoFocus(K.GlassCapsule(K.Label("Épisodes", Icons.Episodes), s.ToggleEpisodes)).Tip("Tous les épisodes de la saison (E)"));
        }
        if (m.HasNext)
            leftButtons.Children.Add(NoFocus(K.GlassCapsule(K.Label("Épisode suivant", Icons.Next), s.PlayNext)).Tip("Épisode suivant (N)"));
        var right = K.H(14, TracksButton(null), SpeedButton(), Volume(), MiniButton(), FullScreenButton());
        var row = new Grid();
        center.HorizontalAlignment = HorizontalAlignment.Center;
        leftButtons.HorizontalAlignment = HorizontalAlignment.Left;
        leftButtons.VerticalAlignment = VerticalAlignment.Center;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(center);
        row.Children.Add(leftButtons);
        row.Children.Add(right);
        panel.Children.Add(row);
        return panel;
    }

    UIElement LiveBottom(LiveDisplay live)
    {
        var panel = new StackPanel { Spacing = 14, Margin = new Thickness(44, 0, 44, 30) };
        var head = K.H(14);
        if (live.Logo != null)
            head.Children.Add(K.Box(Img.Remote(live.Logo, Stretch.Uniform, 128), null, 6).Size(64, 40));
        var badges = K.H(8, K.Box(K.Text("EN DIRECT", 10, FontWeights.ExtraBold), Theme.AccentBrush, 4, new Thickness(6, 2, 6, 2)));
        if (live.Number is { } n) badges.Children.Add(K.Text(n.ToString(), 12, FontWeights.Bold, Theme.White(0.7)));
        badges.Children.Add(K.Caps(live.Group, 10, Theme.White(0.6)));
        head.Children.Add(K.V(3, badges, K.Text(live.Name, 24, FontWeights.Bold)));
        panel.Children.Add(head);
        if (live.Now is { } now)
        {
            var span = (now.Stop - now.Start).TotalSeconds;
            var frac = span > 0 ? Math.Clamp((DateTimeOffset.Now - now.Start).TotalSeconds / span, 0, 1) : 0;
            static string Hm(DateTimeOffset d) => d.ToLocalTime().ToString("HH:mm");
            var info = K.V(6,
                K.Row3(K.Text(now.Title, 14, FontWeights.SemiBold, lines: 1), null, K.Text($"{Hm(now.Start)} – {Hm(now.Stop)}", 12, color: Theme.White(0.7))),
                new ProgressBar { Value = frac * 100, Maximum = 100, Foreground = Theme.AccentBrush },
                live.Next is { } next ? K.Text($"Ensuite : {next.Title} · {Hm(next.Start)}", 12, color: Theme.White(0.7), lines: 1) : null);
            panel.Children.Add(info);
        }
        var center = K.H(30,
            Transport(Icons.Up, 20, () => s.Zap(-1)).Tip("Chaîne précédente (↑)"),
            PlayPause(64, 30),
            Transport(Icons.Down, 20, () => s.Zap(1)).Tip("Chaîne suivante (↓)"));
        var fav = NoFocus(K.GlassCircle(live.Favorite ? Icons.StarFill : Icons.Star, 38, s.ToggleFavoriteChannel))
            .Tip(live.Favorite ? "Retirer des favoris (*)" : "Ajouter aux favoris (*)");
        if (live.Favorite) ((FontIcon)fav.Content).Foreground = new SolidColorBrush(Colors.Gold);
        var leftButtons = K.H(14, fav, NoFocus(K.GlassCircle(Icons.Undo, 38, s.ZapBack)).Tip("Chaîne d'avant (Retour arrière)"));
        var right = K.H(14, TracksButton(live), Volume(), MiniButton(), FullScreenButton());
        center.HorizontalAlignment = HorizontalAlignment.Center;
        leftButtons.HorizontalAlignment = HorizontalAlignment.Left;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        var row = new Grid { Children = { center, leftButtons, right } };
        panel.Children.Add(row);
        return panel;
    }

    Button MiniButton()
    {
        var b = NoFocus(K.GlassCircle(m.Mini ? Icons.MiniExit : Icons.Mini, 38, s.ToggleMini));
        return b.Tip(m.Mini ? "Agrandir (Maj+P)" : "Mini-lecteur, toujours devant (Maj+P)");
    }

    Button FullScreenButton()
    {
        var b = NoFocus(K.GlassCircle(Icons.FullScreen, 38, s.ToggleFullScreen)).Tip("Plein écran (F)");
        b.Watch(m, () => ((FontIcon)b.Content).Glyph = m.IsFullScreen ? Icons.ExitFullScreen : Icons.FullScreen, nameof(PlayerModel.IsFullScreen));
        return b;
    }

    Button SpeedButton()
    {
        var label = K.Text("", 12, FontWeights.Bold);
        var b = NoFocus(new Button
        {
            Content = label, Width = 38, Height = 38, Padding = new Thickness(0), CornerRadius = new CornerRadius(19),
            BorderThickness = new Thickness(0),
        });
        b.Watch(m, () =>
        {
            label.Text = SpeedText(m.Speed);
            b.Background = Theme.White(m.Speed == 1 ? 0.18 : 0.35);
        }, nameof(PlayerModel.Speed));
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var v in new[] { 0.75, 1, 1.25, 1.5, 2.0 })
            {
                var item = new ToggleMenuFlyoutItem { Text = SpeedText(v), IsChecked = m.Speed == v };
                item.Click += (_, _) => s.SetSpeed(v);
                menu.Items.Add(item);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = "[ et ] : plus lent, plus vite · = : normal", IsEnabled = false });
        };
        b.Flyout = menu;
        return b.Tip("Vitesse de lecture");
    }

    /// « 1× », « 1,25× », « 0,75× ».
    public static string SpeedText(double v) => v.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("fr-FR")) + "×";

    Button TracksButton(LiveDisplay? live)
    {
        var b = NoFocus(K.GlassCircle(Icons.Captions, 38, () => { }, 15))
            .Tip(live == null ? "Audio, sous-titres et source" : live.Qualities.Count == 0 ? "Audio et sous-titres" : "Qualité, audio et sous-titres");
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Top };
        flyout.FlyoutPresenterStyle = PresenterStyle();
        flyout.Opening += (_, _) => s.RefreshTracks();
        flyout.Content = new Reactive(() => new TracksPanel(s, live != null),
            Reactive.On(m, nameof(PlayerModel.AudioTracks), nameof(PlayerModel.SubTracks), nameof(PlayerModel.Versions),
                        nameof(PlayerModel.CurrentVersion), nameof(PlayerModel.OnlineSubs), nameof(PlayerModel.Live),
                        nameof(PlayerModel.SubSync), nameof(PlayerModel.LoadedOnlineSub)));
        b.Flyout = flyout;
        tracksFlyout = flyout;
        return b;
    }

    static Style PresenterStyle()
    {
        var st = new Style(typeof(FlyoutPresenter));
        st.Setters.Add(new Setter(MaxWidthProperty, 900));
        st.Setters.Add(new Setter(PaddingProperty, new Thickness(0)));
        st.Setters.Add(new Setter(CornerRadiusProperty, new CornerRadius(14)));
        return st;
    }

    UIElement Volume()
    {
        var icon = NoFocus(K.GlassCircle(Icons.Volume3, 38, s.ToggleMute, 13));
        var slider = NoFocus(new Slider { Minimum = 0, Maximum = 100, Width = 84, VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.White(1) });
        var updating = false;
        slider.ValueChanged += (_, e) => { if (!updating) s.SetVolume(e.NewValue); };
        slider.PointerWheelChanged += (_, e) =>
        {
            var d = e.GetCurrentPoint(slider).Properties.MouseWheelDelta / 120.0;
            s.SetVolume(Math.Clamp(m.Volume + d * 2, 0, 150));
            e.Handled = true;
        };
        var box = K.H(8, icon, slider);
        box.Watch(m, () =>
        {
            ((FontIcon)icon.Content).Glyph = VolumeIcon.Glyph(m.Volume, m.Muted);
            ToolTipService.SetToolTip(icon, m.Muted ? "Remettre le son (M)" : "Couper le son (M)");
            updating = true;
            slider.Value = Math.Min(m.Volume, 100);
            updating = false;
            slider.Opacity = m.Muted ? 0.35 : 1;
            ToolTipService.SetToolTip(slider, $"Volume : {(int)m.Volume} % (↑ ↓, molette)");
        }, nameof(PlayerModel.Volume), nameof(PlayerModel.Muted));
        return box;
    }

    // MARK: cartes (passer l'intro, épisode suivant)

    UIElement Cards()
    {
        var area = new Reactive(() =>
        {
            var v = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
            if (m.Skip is { } offer && m.Next == null)
                v.Children.Add(NoFocus(K.GlassCapsule(K.H(9, K.Text(offer.Kind == SkipOffer.KindOf.Intro ? "Passer l'intro" : "Passer le récap", 15, FontWeights.SemiBold),
                                                            Icons.Make(Icons.Next, 12)), s.SkipMarker, new Thickness(20, 11, 20, 11))).Tip("Entrée"));
            if (m.Next is { } card) v.Children.Add(new NextEpisodeCard(s, card));
            return v;
        }, Reactive.On(m, nameof(PlayerModel.Skip), nameof(PlayerModel.Next)));
        var wrap = new Grid { Children = { area } };
        wrap.Watch(m, () =>
        {
            area.Margin = new Thickness(0, 0, 44, m.ControlsVisible ? 178 : 40);
            var hide = m.Scrubbing || m.EpisodesOpen;
            wrap.Opacity = hide ? 0 : 1;
            wrap.IsHitTestVisible = !hide;
        }, nameof(PlayerModel.ControlsVisible), nameof(PlayerModel.Scrubbing), nameof(PlayerModel.EpisodesOpen));
        wrap.HorizontalAlignment = HorizontalAlignment.Right;
        wrap.VerticalAlignment = VerticalAlignment.Bottom;
        return wrap;
    }

    // MARK: panneau Épisodes

    UIElement? Episodes()
    {
        if (!m.EpisodesOpen || m.SeriesId is not { } id) return null;
        var shade = new Microsoft.UI.Xaml.Shapes.Rectangle { Fill = Theme.Black(0.45) };
        shade.Tapped += (_, _) => s.ToggleEpisodes();
        var panel = new EpisodesPanel(s, SeriesModel.Of(id), m.CurrentEpisode) { HorizontalAlignment = HorizontalAlignment.Right };
        return new Grid { Children = { shade, panel } };
    }

    // MARK: messages par-dessus

    /// Notifications du haut : une seule pile au centre, l'une sous l'autre, jamais l'une sur l'autre.
    UIElement? TopNotices()
    {
        static Border Bare(UIElement content, double radius = 100) => K.Box(content, Theme.Glass, radius, new Thickness(14, 8, 14, 8));
        var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                                     Margin = new Thickness(0, 20, 0, 0) };
        if (m.ResumedAt is { } r)
            stack.Children.Add(Bare(K.H(12, K.Text($"Reprise à {Time(r)}", 13, FontWeights.SemiBold),
                                        NoFocus(K.Link("Depuis le début", s.RestartFromBeginning, 13)))));
        if (m.Live is { Reconnecting: true, Failed: false })
            stack.Children.Add(Bare(K.Label("Reconnexion…", Icons.Refresh, 12)).NoHit());
        else if (m.Live is { Notice: { } n, Reconnecting: false })
            stack.Children.Add(Bare(K.Label(n, Icons.Dial, 12)).NoHit());
        if (m.VolumeShown is { } v)
            stack.Children.Add(Bare(K.Label(v == 0 ? "Son coupé" : $"{(int)v} %", VolumeIcon.Glyph(v, false), 13)).NoHit());
        if (m.SubDelayShown is { } d)
            stack.Children.Add(Bare(K.Label("Sous-titres : " + SubDelayText.Label(d), Icons.Captions, 13)).NoHit());
        if (m.SubNotice is { } note)
        {
            var text = K.Text(note, 13, FontWeights.SemiBold, wrap: true);
            text.TextAlignment = TextAlignment.Center;
            stack.Children.Add(Bare(K.H(8, Icons.Make(Icons.Captions, 13), text), 14).NoHit());
            text.MaxWidth = 520;
        }
        return stack.Children.Count == 0 ? null : stack;
    }

    UIElement? TypedNumber() => m.TypedNumber is { } n
        ? K.Box(K.Text(n, 54, FontWeights.Bold), Theme.Glass, 16, new Thickness(24, 8, 24, 8)).Align(HorizontalAlignment.Right, VerticalAlignment.Top).Pad(0, 30, 30, 0)
        : null;

    UIElement? Failed()
    {
        if (m.Live is not { Failed: true } live) return null;
        var box = K.V(14,
            Icons.Make(Icons.Antenna, 40).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            K.Text(live.FailureReason == null ? $"{live.Name} ne répond pas" : $"{live.Name} : lecture refusée", 20, FontWeights.Bold).Align(HorizontalAlignment.Center, VerticalAlignment.Top),
            K.Text(live.FailureReason ?? "Plusieurs reconnexions ont échoué. La chaîne est peut-être coupée chez le fournisseur.", 13, color: Theme.White(0.7), wrap: true)
                .Size(w: 360),
            K.H(12, NoFocus(K.GlassCapsule(K.Text("Réessayer"), s.RetryLive)), NoFocus(K.GlassCapsule(K.Text("Chaîne suivante"), () => s.Zap(1))))
                .Align(HorizontalAlignment.Center, VerticalAlignment.Top));
        ((TextBlock)box.Children[2]).TextAlignment = TextAlignment.Center;
        return K.Box(box, Theme.Glass, 20, new Thickness(30)).Align(HorizontalAlignment.Center, VerticalAlignment.Center);
    }

    UIElement? InfoBox() => m.Info is { } info
        ? K.Box(new TextBlock { Text = info, FontFamily = new FontFamily("Cascadia Mono,Consolas"), FontSize = 12, Foreground = Theme.White(1) },
                Theme.Glass, 10, new Thickness(12)).Align(HorizontalAlignment.Left, VerticalAlignment.Top).Pad(28, 74, 0, 0)
        : null;

    UIElement? Help()
    {
        if (!m.ShowHelp) return null;
        var rows = new List<(string, string)> { ("Espace", "Lecture / pause"), ("← →", "Reculer / avancer de 5 s (Maj : 1 min)") };
        if (m.Live != null)
            rows.AddRange([("↑ ↓", "Chaîne précédente / suivante"), ("0–9", "Aller à une chaîne"), ("Retour arrière", "Chaîne d'avant"), ("*", "Favori")]);
        else
            rows.AddRange([("↑ ↓", "Volume"), ("[ ] =", "Plus lent, plus vite, vitesse normale"), ("N / Maj+N", "Épisode suivant / précédent"),
                           ("E", "Tous les épisodes"), ("Entrée", "Passer l'intro, lancer l'épisode suivant"),
                           ("Z / X", "Sous-titres plus tôt / plus tard de 0,1 s (Maj : 1 s)"),
                           ("C / Maj+C", "Caler sur la réplique qu'on entend : la suivante / celle d'avant")]);
        rows.AddRange([("M", "Couper / remettre le son"), ("A / S", "Piste audio / sous-titres suivants"), ("F", "Plein écran"),
                       ("Maj+P", "Mini-lecteur"), ("I", "Informations"), ("Échap", "Fermer")]);
        var grid = new Grid { ColumnSpacing = 18, RowSpacing = 7 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = rows[i].Item1, FontSize = 13, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Cascadia Mono,Consolas"), Foreground = Theme.White(1) };
            var v = K.Text(rows[i].Item2, 13, color: Theme.White(0.8));
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            grid.Children.Add(k); grid.Children.Add(v);
        }
        var card = K.Box(K.V(10, K.Text("Raccourcis", 18, FontWeights.Bold), grid), Theme.Glass, 18, new Thickness(24))
            .Align(HorizontalAlignment.Center, VerticalAlignment.Center);
        var layer = new Grid { Background = new SolidColorBrush(Colors.Transparent), Children = { card } };
        layer.Tapped += (_, _) => s.ToggleHelp();
        return layer;
    }
}

/// Barre de lecture fine qui s'épaissit au survol ; l'aperçu (vignette, temps, chapitre) suit la souris.
sealed class Scrubber : Grid
{
    readonly PlayerSession s;
    readonly PlayerModel m;
    readonly Border track = new() { CornerRadius = new CornerRadius(4), Background = Theme.White(0.25), VerticalAlignment = VerticalAlignment.Center };
    readonly Border fill = new() { CornerRadius = new CornerRadius(4), Background = Theme.White(1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    readonly Canvas overlay = new() { IsHitTestVisible = false };
    readonly StackPanel preview;
    readonly Image thumb = new() { Stretch = Stretch.Uniform };
    readonly ProgressRing waiting = K.Spinner();
    readonly TextBlock timeText = K.Text("", 12, FontWeights.Bold);
    readonly TextBlock chapterText = K.Text("", 12, FontWeights.Medium, Theme.White(0.75), lines: 1);
    double? dragValue, hoverX;
    int shownSlot = -1;
    const double PreviewWidth = 240;

    public Scrubber(PlayerSession session)
    {
        s = session;
        m = session.Model;
        Height = 18;
        Background = new SolidColorBrush(Colors.Transparent);
        Children.Add(track);
        Children.Add(fill);
        preview = K.V(7,
            K.Box(new Grid { Children = { waiting, thumb }, Background = Theme.Brush(Windows.UI.Color.FromArgb(255, 26, 26, 26)) }, null, 10, stroke: Theme.White(0.18))
                .Size(PreviewWidth, 135),
            K.Box(K.H(6, timeText, chapterText), Theme.Glass, 100, new Thickness(9, 4, 9, 4)).Align(HorizontalAlignment.Center, VerticalAlignment.Top));
        preview.Visibility = Visibility.Collapsed;
        overlay.Children.Add(preview);
        Children.Add(overlay);
        Canvas.SetZIndex(overlay, 10);

        PointerMoved += (_, e) => { hoverX = Math.Clamp(e.GetCurrentPoint(this).Position.X, 0, ActualWidth); if (dragValue != null) Drag(e); Update(); };
        PointerExited += (_, _) => { if (dragValue == null) { hoverX = null; Update(); } };
        PointerPressed += (_, e) => { CapturePointer(e.Pointer); Drag(e); Update(); e.Handled = true; };
        PointerReleased += (_, e) =>
        {
            if (dragValue is { } d) s.SeekTo(d);
            dragValue = null;
            ReleasePointerCapture(e.Pointer);
            Update();
            e.Handled = true;
        };
        SizeChanged += (_, _) => Update();
        this.Watch(m, Update, nameof(PlayerModel.Position), nameof(PlayerModel.Duration), nameof(PlayerModel.ForcedHover), nameof(PlayerModel.ThumbnailsReady));
        Unloaded += (_, _) => s.HoverTimeline(null);
    }

    void Drag(PointerRoutedEventArgs e)
    {
        var w = Math.Max(1, ActualWidth);
        dragValue = Math.Clamp(e.GetCurrentPoint(this).Position.X / w * m.Duration, 0, m.Duration);
    }

    void Update()
    {
        var w = Math.Max(1, ActualWidth);
        var value = dragValue ?? m.Position;
        var frac = m.Duration > 0 ? Math.Clamp(value / m.Duration, 0, 1) : 0;
        double? previewX = dragValue != null ? w * frac : hoverX ?? (m.ForcedHover is { } f ? (m.Duration > 0 ? w * f / m.Duration : 0) : null);
        double? previewTime = previewX is { } x ? x / w * m.Duration : null;
        var active = previewX != null;
        track.Height = fill.Height = active ? 8 : 4;
        fill.Width = w * frac;
        s.HoverTimeline(previewTime);
        if (previewX is { } px && previewTime is { } t && m.Duration > 0)
        {
            preview.Visibility = Visibility.Visible;
            Canvas.SetLeft(preview, Math.Min(Math.Max(0, px - PreviewWidth / 2), Math.Max(0, w - PreviewWidth)));
            Canvas.SetTop(preview, -20 - 135 - 7 - 26);
            timeText.Text = PlayerControls.Time(t);
            var chapter = ChapterTitle(t);
            chapterText.Text = chapter ?? "";
            chapterText.Visibility = chapter == null ? Visibility.Collapsed : Visibility.Visible;
            ShowThumbnail(t);
        }
        else
        {
            preview.Visibility = Visibility.Collapsed;
        }
    }

    async void ShowThumbnail(double t)
    {
        if (s.Thumbnail(t) is not { } th) { waiting.IsActive = true; thumb.Source = null; shownSlot = -1; return; }
        waiting.IsActive = false;
        if (th.Slot == shownSlot) return;
        shownSlot = th.Slot;
        var bmp = await Img.FromBytes(th.Data);
        if (shownSlot == th.Slot) thumb.Source = bmp;
    }

    string? ChapterTitle(double t)
    {
        var title = m.Chapters.LastOrDefault(c => c.Start <= t)?.Title.Trim();
        if (string.IsNullOrEmpty(title) || System.Text.RegularExpressions.Regex.IsMatch(title, @"^[\d:.,]+$")) return null;
        return title;
    }
}
