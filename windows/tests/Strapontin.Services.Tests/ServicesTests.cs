using Strapontin.Core;

namespace Strapontin.Services.Tests;

public class FormatTests
{
    [Fact]
    public void Clock()
    {
        Assert.Equal("4:05", Format.Clock(245));
        Assert.Equal("1:02:03", Format.Clock(3723));
        Assert.Equal("0:00", Format.Clock(double.NaN));
    }

    [Fact]
    public void Eta()
    {
        Assert.Equal("", Format.Eta(0));
        Assert.Equal("1 min", Format.Eta(20));
        Assert.Equal("1 h 05", Format.Eta(3900));
    }
}

public class LibraryTests
{
    [Fact]
    public void LoadsAndGroupsTheLibrary()
    {
        var store = LibraryStore.Shared;
        var mine = store.Files.Where(f => !Setup.Videos.Contains(f.Path)).ToList();
        Assert.Equal(3, mine.Count);
        // deux épisodes de la même série, un film : deux entrées
        Assert.Equal(2, store.Items.Count(i => i.Files.Any(f => mine.Any(m => m.Path == f.Path))));
    }

    [Fact]
    public void FileItemResumesWhereItStopped()
    {
        var f = LibraryStore.Shared.Files.First(x => x.Path == Setup.Episode1);
        var item = PlayItem.File(f, "Serie", resume: true);
        Assert.Equal("Saison 1, épisode 1 · Le début", item.Subtitle);
        Assert.Equal(600, item.Start);
        Assert.Equal(0, PlayItem.File(f, "Serie", resume: false).Start);
    }

    [Fact]
    public void FinishedMovieIsWatched()
    {
        var store = LibraryStore.Shared;
        store.SaveProgress(Setup.Movie, 6500, 7000, finished: true);
        var f = store.Files.First(x => x.Path == Setup.Movie);
        Assert.True(f.Watched);
        Assert.Equal(0, f.Position);
        Assert.Equal(7000, f.Duration);
    }
}

public class DefaultsTests
{
    [Fact]
    public void RoundTrip()
    {
        Defaults.Set("essai-test", new List<string> { "a", "b" });
        Assert.Equal(["a", "b"], Defaults.Get<List<string>>("essai-test")!);
        Defaults.Remove("essai-test");
        Assert.False(Defaults.Has("essai-test"));
    }
}

public class LiveTests
{
    static IPTVEntry Channel => new() { Id = "ch:fr|une", Name = "Une", Url = "http://exemple.invalid/une" };

    [Fact]
    public void LowerVariantSkipsBackups()
    {
        var live = new LiveInfo(Channel, [], "", "")
        {
            Variants =
            [
                new("uhd", "u", "Une 4K", ChannelQuality.Uhd, false),
                new("bak", "b", "Une secours", ChannelQuality.Fhd, true),
                new("hd", "h", "Une HD", ChannelQuality.Hd, false),
            ],
            VariantId = "uhd",
        };
        Assert.Equal("hd", PlayerSession.LowerVariant("uhd", live)?.Id);
        Assert.Null(PlayerSession.LowerVariant("hd", live));
        Assert.Null(PlayerSession.LowerVariant("bak", live));
    }

    [Fact]
    public void LiveDisplayCompareByValue()
    {
        var a = new LiveDisplay("Une", null, 1, "Info", null, null, false) { Qualities = [new("hd", "h", "Une HD", ChannelQuality.Hd, false)] };
        var b = a with { Qualities = [new("hd", "h", "Une HD", ChannelQuality.Hd, false)] };
        Assert.True(a.Same(b));
        Assert.False(a.Same(b with { Reconnecting = true }));
        Assert.False(a.Same(null));
    }
}
