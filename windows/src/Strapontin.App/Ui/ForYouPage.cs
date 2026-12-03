using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Strapontin.App.Ui;

static partial class Pages
{
    /// Pour toi : une carte plein écran à la fois, qu'on fait défiler (molette, flèches haut et bas).
    public static FrameworkElement ForYou()
    {
        var model = ForYouModel.Shared;
        var page = new Grid { Background = Theme.Brush(Theme.Background) };
        var body = new Reactive(() =>
        {
            if (model.Cards.Count > 0) return null;
            if (model.Error is { } e)
                return e == ForYouModel.MissingKeyMessage ? FicheUi.MissingTMDbKey().Align(HorizontalAlignment.Stretch, VerticalAlignment.Center)
                    : KCards.Unavailable("Pour toi", Icons.Sparkle, e);
            return ForYouFeed.Skeleton();
        }, Reactive.On(model, nameof(ForYouModel.Cards), nameof(ForYouModel.Error)));
        page.Children.Add(new ForYouFeed());
        page.Children.Add(body);

        var again = K.GlassCapsule(K.H(8, Icons.Make(Icons.Refresh, 13), K.Text("Nouvelles suggestions", 13, FontWeights.SemiBold)),
            () => _ = model.NewSuggestions(), new Thickness(14, 8, 14, 8));
        again.Tip("Un nouveau tirage, sans ce que tu viens de voir passer");
        again.Align(HorizontalAlignment.Right, VerticalAlignment.Top).Pad(0, 84, Theme.Margin, 0);
        again.Watch(model, () =>
        {
            again.Visibility = model.Cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            again.IsEnabled = !model.Loading;
        }, nameof(ForYouModel.Cards), nameof(ForYouModel.Loading));
        page.Children.Add(again);
        page.Loaded += (_, _) => _ = model.RefreshIfStale();
        return page;
    }
}

/// Le fil de « Pour toi » : une carte par hauteur de page, avec arrêt sur chaque carte. Seules les cartes proches
/// de celle qu'on regarde sont construites (grands fonds) ; les autres attendent qu'on s'en approche.
sealed class ForYouFeed : Grid
{
    readonly ScrollViewer scroll;
    readonly StackPanel list = new() { AreScrollSnapPointsRegular = true };
    readonly List<(TMDbPick Card, Grid Slot)> slots = [];
    string? current;
    int drawn = -1;

    public ForYouFeed()
    {
        var model = ForYouModel.Shared;
        scroll = new ScrollViewer
        {
            Content = list, VerticalSnapPointsType = SnapPointsType.MandatorySingle, VerticalSnapPointsAlignment = Microsoft.UI.Xaml.Controls.Primitives.SnapPointsAlignment.Near,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = true, UseSystemFocusVisuals = false,
        };
        Children.Add(scroll);
        scroll.SizeChanged += (_, _) => { foreach (var (_, slot) in slots) slot.Height = scroll.ViewportHeight; Jump(current, false); };
        scroll.ViewChanged += (_, e) => { if (!e.IsIntermediate) Settle(); };
        scroll.KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Down or VirtualKey.PageDown) { Step(1); e.Handled = true; }
            else if (e.Key is VirtualKey.Up or VirtualKey.PageUp) { Step(-1); e.Handled = true; }
        };
        this.Watch(model, Rebuild, true, nameof(ForYouModel.Cards), nameof(ForYouModel.DrawId));
        Loaded += (_, _) => scroll.Focus(FocusState.Programmatic);
    }

    /// Nouvelles cartes : on garde celle qu'on regardait (sauf nouveau tirage : retour à la première).
    void Rebuild()
    {
        var model = ForYouModel.Shared;
        if (model.DrawId != drawn) { drawn = model.DrawId; current = null; }
        var old = slots.ToDictionary(s => s.Card.Id, s => s.Slot);
        slots.Clear();
        list.Children.Clear();
        foreach (var card in model.Cards)
        {
            var slot = old.GetValueOrDefault(card.Id) ?? new Grid();
            slot.Height = scroll.ViewportHeight > 0 ? scroll.ViewportHeight : 800;
            slots.Add((card, slot));
            list.Children.Add(slot);
        }
        if (current == null || slots.All(s => s.Card.Id != current)) current = slots.FirstOrDefault().Card?.Id;
        Jump(current, false);
        Settle();
    }

    int Index => Math.Max(0, slots.FindIndex(s => s.Card.Id == current));

    void Jump(string? id, bool animate)
    {
        var i = slots.FindIndex(s => s.Card.Id == id);
        if (i < 0 || scroll.ViewportHeight <= 0) return;
        scroll.ChangeView(null, i * scroll.ViewportHeight, null, !animate);
    }

    void Step(int d)
    {
        if (slots.Count == 0) return;
        var j = Math.Clamp(Index + d, 0, slots.Count - 1);
        current = slots[j].Card.Id;
        Jump(current, true);
    }

    /// La carte arrêtée à l'écran : on construit ses voisines et on prépare la suite (fiches, fonds).
    void Settle()
    {
        if (slots.Count == 0) return;
        var h = scroll.ViewportHeight;
        var i = h > 0 ? Math.Clamp((int)Math.Round(scroll.VerticalOffset / h), 0, slots.Count - 1) : 0;
        current = slots[i].Card.Id;
        for (var k = Math.Max(0, i - 1); k <= Math.Min(slots.Count - 1, i + 2); k++)
            if (slots[k].Slot.Children.Count == 0) slots[k].Slot.Children.Add(Card(slots[k].Card));
        ForYouModel.Shared.Prefetch(current);
    }

    // MARK: une carte

    const string HeartFill = "", Bell = "", Dislike = "";

    static FrameworkElement Card(TMDbPick card) => new Reactive(() => CardBody(card),
        Reactive.On(ForYouModel.Shared, nameof(ForYouModel.Details), nameof(ForYouModel.DownloadState), nameof(ForYouModel.Reactions)),
        Reactive.On(TrackerModel.Shared, nameof(TrackerModel.Follows)));

    static UIElement CardBody(TMDbPick card)
    {
        var model = ForYouModel.Shared;
        var media = model.Details.GetValueOrDefault(card.Id);
        var g = new Grid { Background = new SolidColorBrush(KCards.Gray(0.08)) };
        g.Children.Add(Images.View(TMDbClient.ImageUrl(media?.BackdropPath ?? card.BackdropPath, "w1280"), decodeWidth: 1280));
        g.Children.Add(new Border { IsHitTestVisible = false, Background = new LinearGradientBrush
        {
            StartPoint = new(0, 0.5), EndPoint = new(0.7, 0.5),
            GradientStops = { new GradientStop { Color = Color.FromArgb(191, 0, 0, 0), Offset = 0 }, new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1 } },
        } });
        var bg = Theme.Background;
        g.Children.Add(new Border { IsHitTestVisible = false, Background = new LinearGradientBrush
        {
            StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(0, bg.R, bg.G, bg.B), Offset = 0.25 },
                new GradientStop { Color = Color.FromArgb(230, bg.R, bg.G, bg.B), Offset = 0.85 },
                new GradientStop { Color = bg, Offset = 1 },
            },
        } });

        var poster = new Grid { Width = 190, Height = 285, Background = new SolidColorBrush(KCards.Gray(0.16)), CornerRadius = new CornerRadius(Theme.Corner) };
        poster.Children.Add(Images.View(TMDbClient.ImageUrl(card.PosterPath, "w342"), decodeWidth: 342));
        poster.Children.Add(KCards.StreamBadge(card.Kind, card.TmdbId, card.Title, card.Year));
        poster.Shadow = new ThemeShadow();
        poster.Translation = new System.Numerics.Vector3(0, 0, 24);

        var because = K.Text(card.Because is { } b ? $"PARCE QUE TU AS AIMÉ « {b.ToUpperInvariant()} »" : "À DÉCOUVRIR", 11, FontWeights.Black, Theme.AccentTextBrush);
        because.CharacterSpacing = 60;
        var overview = K.Text(media?.Overview is { Length: > 0 } o ? o : card.Overview, 14, null, Theme.White(0.88), lines: 4);
        overview.MaxWidth = 620;
        var info = K.V(12, because, KCards.LogoOrTitle(media?.LogoPath, card.Title, 460, 120, 40),
            K.Text(Meta(card, media), 13, FontWeights.Medium, Theme.White(0.8)), overview,
            media?.Cast is { Count: > 0 } cast ? CastRow(cast) : null,
            Actions(card, media).Pad(0, 4, 0, 0));
        info.VerticalAlignment = VerticalAlignment.Bottom;
        var row = K.Columns("Auto,*", poster, info);
        row.ColumnSpacing = 28;
        row.VerticalAlignment = VerticalAlignment.Bottom;
        row.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 56);
        g.Children.Add(row);
        return g;
    }

    static string Meta(TMDbPick card, Media? media)
    {
        var parts = new List<string> { card.Kind == MediaKind.Tv ? "Série" : "Film" };
        if (card.Year is { } y) parts.Add(y.ToString());
        if (card.Kind == MediaKind.Tv && media?.SeasonCount is { } n) parts.Add(n > 1 ? $"{n} saisons" : "1 saison");
        else if (media?.Runtime is { } r and > 0) parts.Add(r >= 60 ? $"{r / 60} h {r % 60:00}" : $"{r} min");
        if (media?.Genres is { Count: > 0 } genres) parts.Add(string.Join(", ", genres.Take(3)));
        if (card.Vote > 0) parts.Add("★ " + card.Vote.ToString("0.0", Format.Fr));
        return string.Join(" · ", parts);
    }

    static FrameworkElement CastRow(IReadOnlyList<CastMember> cast) => K.H(14, [.. cast.Take(6).Select(c =>
    {
        var name = K.Text(c.Name, 10, FontWeights.SemiBold, lines: 1);
        name.Width = 70;
        name.TextAlignment = TextAlignment.Center;
        var photo = FicheUi.PersonPhoto(c.ProfilePath, c.Name, 54);
        photo.HorizontalAlignment = HorizontalAlignment.Center;
        return (UIElement)KCards.Card(K.V(5, photo, name), () => Nav.Shared.Open(PersonLink.Value(c.Id))).Tip($"Voir {c.Name}");
    })]);

    static FrameworkElement Actions(TMDbPick card, Media? media)
    {
        var model = ForYouModel.Shared;
        var tracker = TrackerModel.Shared;
        var h = K.H(12, StreamButton(card, media));
        if (model.DownloadState.GetValueOrDefault(card.Id) is { } state)
            h.Children.Add(KCards.SmallPill(state, Icons.Download, false, () => { }).Also(p => p.IsHitTestVisible = false));
        else if (tracker.Configured)
            h.Children.Add(KCards.SmallPill(card.Kind == MediaKind.Tv ? "Tout télécharger" : "Télécharger", Icons.Download, true, () => model.Download(card)));
        h.Children.Add(KCards.SmallPill("Voir la fiche", Icons.Info, !tracker.Configured, () => Nav.Shared.Open(card.Id)));
        h.Children.Add(KCards.CircleButton(model.Reaction(card) == FeedReaction.Like ? HeartFill : Icons.Heart, () => model.React(card, FeedReaction.Like), "J'aime"));
        if (tracker.Configured)
        {
            var followed = tracker.IsFollowed(card.Id);
            h.Children.Add(KCards.CircleButton(followed ? Icons.Check : Bell, () =>
            {
                if (!followed && model.Details.GetValueOrDefault(card.Id) is { } m) tracker.Follow(m, backfill: false);
            }, followed ? "Dans Ma liste" : "Ajouter à Ma liste (suivre)"));
        }
        h.Children.Add(KCards.CircleButton(Icons.Eye, () => model.React(card, FeedReaction.Seen), "Déjà vu"));
        h.Children.Add(KCards.CircleButton(Dislike, () => model.React(card, FeedReaction.Dislike), "Pas pour moi"));
        return h;
    }

    /// Films en streaming chez le fournisseur IPTV : un petit bouton (Lire ou Reprendre).
    static UIElement? StreamButton(TMDbPick card, Media? media)
    {
        if (card.Kind != MediaKind.Movie) return null;
        var store = IPTVStore.Shared;
        var list = IPTVVOD.Find(card.Kind, card.TmdbId, [card.Title, media?.OriginalTitle ?? ""], card.Year);
        if (list.FirstOrDefault() is not { } best || store.Url(best) is not { } url) return null;
        var key = card.Id;
        var p = store.Progress.GetValueOrDefault("stream:" + key);
        var resume = p is { Length: >= 2 } && p[0] > 30 && p[0] < p[1] * 0.95;
        return KCards.SmallPill(resume ? "Reprendre en streaming" : "Regarder en streaming", Icons.Tv, true,
            () => IPTVVOD.Play(url, key, card.Title, progressKey: "stream:" + key)).Tip(IPTVVOD.SourceLabel(best.Name));
    }

    /// Pendant le premier chargement : la forme d'une carte.
    public static FrameworkElement Skeleton()
    {
        var g = new Grid { IsHitTestVisible = false };
        g.Children.Add(KCards.Skeleton(double.NaN, double.NaN, 0));
        var v = K.V(12, KCards.Skeleton(200, 10, 4), KCards.Skeleton(380, 40, 6), KCards.Skeleton(300, 12, 4), KCards.Skeleton(560, 60, 4));
        v.VerticalAlignment = VerticalAlignment.Bottom;
        var row = K.Columns("Auto,*", KCards.Skeleton(190, 285), v);
        row.ColumnSpacing = 28;
        row.VerticalAlignment = VerticalAlignment.Bottom;
        row.Margin = new Thickness(Theme.Margin, 0, Theme.Margin, 56);
        g.Children.Add(row);
        return g;
    }
}
