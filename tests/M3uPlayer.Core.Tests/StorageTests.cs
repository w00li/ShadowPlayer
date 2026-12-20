using System.Diagnostics;
using Xunit;
using System.Text;
using M3uPlayer.Core.Playlist;
using M3uPlayer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace M3uPlayer.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m3u-{Guid.NewGuid():N}.db");
    private readonly Database _db;
    private readonly SourceStore _sources;
    private readonly ChannelStore _channels;
    private readonly ProgrammeStore _programmes;

    public StorageTests()
    {
        _db = new Database(_path);
        _sources = new SourceStore(_db);
        _channels = new ChannelStore(_db);
        _programmes = new ProgrammeStore(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    [Fact]
    public void New_sources_take_the_default_interval()
    {
        new Preferences(_db).DefaultIntervalMinutes = 1440;
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _sources.Add(SourceKind.Epg, "e", "E", pl);
        Assert.Equal(1440, _sources.List(SourceKind.Playlist).Single().IntervalMinutes);
        Assert.Equal(1440, _sources.List(SourceKind.Epg).Single().IntervalMinutes);
    }

    [Fact]
    public void New_sources_without_a_default_get_twelve_hours()
    {
        _sources.Add(SourceKind.Playlist, "p", "P");
        Assert.Equal(720, _sources.List(SourceKind.Playlist).Single().IntervalMinutes);
    }

    private static M3uEntry Entry(string key, string name = "Chan", string category = "News", double shift = 0, int days = 0,
        string? tvgId = null) =>
        new(key, name, "http://example.invalid/" + key, tvgId, null, null, shift, category, null, null, days, null, null);

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string Stamp(DateTimeOffset t) => t.ToString("yyyyMMddHHmmss +0000");

    private static MemoryStream Xml(string channelId, params (DateTimeOffset Start, DateTimeOffset? Stop, string Title)[] items)
    {
        var sb = new StringBuilder($"<tv><channel id=\"{channelId}\"><display-name>{channelId}</display-name></channel>");
        foreach (var i in items)
            sb.Append($"<programme start=\"{Stamp(i.Start)}\"{(i.Stop is { } s ? $" stop=\"{Stamp(s)}\"" : "")} channel=\"{channelId}\"><title>{i.Title}</title></programme>");
        return new MemoryStream(Encoding.UTF8.GetBytes(sb.Append("</tv>").ToString()));
    }

    private (long Pl, long Epg) Linked(string key = "A", string tvgId = "e1", string epgId = "e1")
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _channels.Replace(pl, [Entry(key, tvgId: tvgId)]);
        var epg = _sources.Add(SourceKind.Epg, "e", "E");
        return (pl, epg);
    }

    [Fact]
    public void Schema_migrates_empty_database_and_reopens()
    {
        _sources.Add(SourceKind.Playlist, "p", "P");
        var again = new Database(_path);
        Assert.Single(new SourceStore(again).List(SourceKind.Playlist));
        using var c = again.Open();
        Assert.Equal(3L, Scalar(c, "PRAGMA user_version"));
        Assert.Equal("wal", Scalar(c, "PRAGMA journal_mode"));
    }

    [Fact]
    public void Settings_round_trip()
    {
        Assert.Null(_db.GetSetting("k"));
        _db.SetSetting("k", "v1");
        _db.SetSetting("k", "v2");
        Assert.Equal("v2", _db.GetSetting("k"));
    }

    [Fact]
    public void Find_returns_one_channel_by_key_or_null()
    {
        var id = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(id, [Entry("one"), Entry("two")]);
        Assert.Equal("two", _channels.Find("two")?.Key);
        Assert.Null(_channels.Find("three"));
    }

    [Fact]
    public void Source_ordering_and_move()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        var c = _sources.Add(SourceKind.Playlist, "c", "C");
        _sources.Move(c, 0);
        Assert.Equal([c, a, b], _sources.List(SourceKind.Playlist).Select(s => s.Id));
        _sources.Move(c, 99);
        Assert.Equal([a, b, c], _sources.List(SourceKind.Playlist).Select(s => s.Id));
    }

    [Fact]
    public void Source_records_attempt_and_success()
    {
        var id = _sources.Add(SourceKind.Playlist, "a", "A");
        _sources.SetInterval(id, 60, false);
        _sources.RecordAttempt(id, Now, "boom");
        var s = _sources.List(SourceKind.Playlist).Single();
        Assert.Equal(("boom", 60, false, Now), (s.LastError, s.IntervalMinutes, s.AutoRefresh, s.LastAttempt));
        _sources.RecordSuccess(id, Now, "etag", "lm", 3);
        s = _sources.List(SourceKind.Playlist).Single();
        Assert.Equal((null, "etag", "lm", 3, Now), (s.LastError, s.ETag, s.LastModified, s.SkippedCount, s.LastSuccess));
    }

    [Fact]
    public void Add_manual_epg_goes_above_url_tvg_children()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        var m1 = _sources.Add(SourceKind.Epg, "m1", "M1");
        var child = _sources.Add(SourceKind.Epg, "u", "child", pl);
        var m2 = _sources.Add(SourceKind.Epg, "m2", "M2");
        Assert.Equal([m1, m2, child], _sources.List(SourceKind.Epg).Select(s => s.Id));
        Assert.Equal([0, 1, 2], _sources.List(SourceKind.Epg).Select(s => s.Position));
    }

    [Fact]
    public void SetLocation_clears_validators_and_attempt()
    {
        var id = _sources.Add(SourceKind.Epg, "old", "E");
        _sources.RecordSuccess(id, Now, "etag", "lm", 0);
        _sources.SetLocation(id, "new");
        var s = _sources.List(SourceKind.Epg).Single();
        Assert.Equal(("new", null, null, null, Now), (s.Location, s.ETag, s.LastModified, s.LastAttempt, s.LastSuccess));
    }

    [Fact]
    public void Remove_playlist_removes_its_channels_and_child_url_tvg_source()
    {
        var (pl, _) = Linked();
        var child = _sources.Add(SourceKind.Epg, "u", "child", pl);
        var other = _sources.Add(SourceKind.Epg, "o", "other");
        _programmes.ImportEpg(child, Xml("e1", (Now, Now.AddHours(1), "T")), Now, 7);
        _programmes.ImportEpg(other, Xml("e1", (Now, Now.AddHours(1), "T")), Now, 7);
        _programmes.RebuildMatches();
        _channels.SetFavorite("A", true);

        _sources.Remove(pl);

        Assert.Equal(0, _channels.CountAll());
        Assert.Equal([other], _sources.List(SourceKind.Epg).Select(s => s.Id).Where(i => i == other || i == child));
        using var c = _db.Open();
        Assert.Equal(1L, Scalar(c, "SELECT COUNT(DISTINCT source_id) FROM programme"));
        Assert.Equal(0L, Scalar(c, "SELECT COUNT(*) FROM channel_match"));
        Assert.Equal(1L, Scalar(c, "SELECT COUNT(*) FROM favorite"));
    }

    [Fact]
    public void Replace_keeps_favorite_across_refresh()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _channels.Replace(pl, [Entry("X")]);
        _channels.SetFavorite("X", true);
        _channels.Replace(pl, [Entry("X"), Entry("Y")]);
        Assert.True(_channels.All().Single(c => c.Key == "X").IsFavorite);
        Assert.Equal(1, _channels.CountFavorites());
    }

    [Fact]
    public void Favorite_survives_channel_absence()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _channels.Replace(pl, [Entry("X")]);
        _channels.SetFavorite("X", true);
        _channels.Replace(pl, [Entry("Y")]);
        Assert.Empty(_channels.Favorites());
        _channels.Replace(pl, [Entry("X")]);
        Assert.True(_channels.Favorites().Single().IsFavorite);
        _channels.SetFavorite("X", false);
        Assert.Empty(_channels.Favorites());
    }

    [Fact]
    public void Replace_suffixes_key_held_by_another_source_without_touching_it()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("K")]);
        _channels.Replace(b, [Entry("K")]);
        _channels.Replace(a, [Entry("K")]);
        Assert.Equal(["K", $"K#{b}"], _channels.All().Select(c => c.Key));
    }

    [Fact]
    public void Categories_merge_across_playlists_with_counts()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("1", category: "Sport"), Entry("2", category: "Film")]);
        _channels.Replace(b, [Entry("3", category: "Sport")]);
        Assert.Equal([new CategoryCount("Sport", 2), new CategoryCount("Film", 1)], _channels.Categories());
        Assert.Equal(2, _channels.ByCategory("Sport").Count);
    }

    [Fact]
    public void Categories_keep_playlist_order()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(a, [Entry("1", category: "Zeta"), Entry("2", category: "Alpha"), Entry("3", category: "Zeta")]);
        Assert.Equal(["Zeta", "Alpha"], _channels.Categories().Select(c => c.Name));
    }

    [Fact]
    public void Search_ignores_polish_letters()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(a, [Entry("1", "TVP Miłość"), Entry("2", "Other")]);
        Assert.Equal("1", _channels.Search("milosc").Single().Key);
        Assert.Empty(_channels.Search("  "));
    }

    [Fact]
    public void Search_matches_like_wildcards_literally()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(a, [Entry("1", "100% Sport"), Entry("2", "a_b"), Entry("3", "axb"), Entry("4", "Plain")]);
        Assert.Equal("1", _channels.Search("%").Single().Key);
        Assert.Equal("2", _channels.Search("a_b").Single().Key);
        Assert.Empty(_channels.Search("x' OR 1=1 --"));
    }

    [Fact]
    public void MaxCatchupDays_returns_largest_or_zero()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(a, [Entry("1")]);
        Assert.Equal(0, _channels.MaxCatchupDays());
        _channels.Replace(a, [Entry("1", days: 3), Entry("2", days: 7)]);
        Assert.Equal(7, _channels.MaxCatchupDays());
    }

    [Fact]
    public void MaxCatchupDays_clamps_untrusted_values()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        _channels.Replace(a, [Entry("1", days: 99999)]);
        Assert.Equal(30, _channels.MaxCatchupDays());
    }

    [Fact]
    public void Import_replaces_only_from_earliest_new_start()
    {
        var (_, epg) = Linked();
        var h = (int n) => Now.AddHours(n);
        _programmes.ImportEpg(epg, Xml("e1", (h(0), h(1), "old0"), (h(1), h(2), "old1"), (h(2), h(3), "old2")), Now, 7);
        _programmes.ImportEpg(epg, Xml("e1", (h(1), h(2), "new1"), (h(2), h(3), "new2")), Now, 7);
        _programmes.RebuildMatches();
        var titles = _programmes.GetGuide("A", h(-1), h(10)).Select(p => p.Title);
        Assert.Equal(["old0", "new1", "new2"], titles);
    }

    [Fact]
    public void Import_invalid_stream_keeps_old_data()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "old")), Now, 7);
        _programmes.RebuildMatches();
        var truncated = Xml("e1", (Now, Now.AddHours(1), "new"));
        var broken = new MemoryStream(truncated.ToArray()[..^20]);
        Assert.ThrowsAny<Exception>(() => _programmes.ImportEpg(epg, broken, Now, 7));
        Assert.Equal("old", _programmes.GetNowNext("A", Now.AddMinutes(1)).Now?.Title);
        using var c = _db.Open();
        Assert.Equal(1L, Scalar(c, "SELECT COUNT(*) FROM epg_channel"));
    }

    [Fact]
    public void Import_without_programmes_throws_and_keeps_old_data()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "old")), Now, 7);
        var ex = Assert.Throws<InvalidDataException>(() => _programmes.ImportEpg(epg, Xml("e1"), Now, 7));
        Assert.DoesNotContain("http", ex.Message);
        _programmes.RebuildMatches();
        Assert.Equal("old", _programmes.GetNowNext("A", Now.AddMinutes(1)).Now?.Title);
    }

    [Fact]
    public void Import_missing_stop_uses_next_start_in_channel()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, null, "a"), (Now.AddMinutes(30), Now.AddHours(1), "b")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Equal(Now.AddMinutes(30), _programmes.GetGuide("A", Now, Now.AddHours(2))[0].Stop);
    }

    [Fact]
    public void Import_missing_stop_on_last_programme_uses_one_hour()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, null, "a")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Equal(Now.AddHours(1), _programmes.GetGuide("A", Now, Now.AddHours(2))[0].Stop);
    }

    [Fact]
    public void Prune_removes_older_than_retention_only()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now.AddDays(-10), Now.AddDays(-10).AddHours(1), "old"), (Now, Now.AddHours(1), "new")), Now.AddDays(-30), 7);
        _programmes.RebuildMatches();
        _programmes.Prune(Now, 7);
        Assert.Equal(["new"], _programmes.GetGuide("A", Now.AddDays(-20), Now.AddDays(1)).Select(p => p.Title));
    }

    [Fact]
    public void Rebuild_first_source_by_position_wins()
    {
        var (_, e1) = Linked();
        var e2 = _sources.Add(SourceKind.Epg, "e2", "E2");
        _programmes.ImportEpg(e1, Xml("e1", (Now, Now.AddHours(1), "from1")), Now, 7);
        _programmes.ImportEpg(e2, Xml("e1", (Now, Now.AddHours(1), "from2")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Equal("from1", _programmes.GetNowNext("A", Now).Now?.Title);
        _sources.Move(e2, 0);
        _programmes.RebuildMatches();
        Assert.Equal("from2", _programmes.GetNowNext("A", Now).Now?.Title);
    }

    [Fact]
    public void Rebuild_records_matched_count()
    {
        var (pl, epg) = Linked();
        _channels.Replace(pl, [Entry("A", tvgId: "e1"), Entry("B", tvgId: "nope")]);
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "t")), Now, 7);
        _programmes.RebuildMatches();
        var e = _sources.List(SourceKind.Epg).Single();
        var p = _sources.List(SourceKind.Playlist).Single();
        Assert.Equal((1, 1, 2, 1), (e.MatchedCount, e.ChannelCount, p.ChannelCount, p.MatchedCount));
    }

    [Fact]
    public void GetNowNext_returns_current_and_following()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "a"), (Now.AddHours(1), Now.AddHours(2), "b")), Now, 7);
        _programmes.RebuildMatches();
        var nn = _programmes.GetNowNext("A", Now.AddMinutes(10));
        Assert.Equal(("a", "b"), (nn.Now?.Title, nn.Next?.Title));
    }

    [Fact]
    public void GetNowNext_applies_tvg_shift()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _channels.Replace(pl, [Entry("A", tvgId: "e1", shift: -1.5)]);
        var epg = _sources.Add(SourceKind.Epg, "e", "E");
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "a")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Null(_programmes.GetNowNext("A", Now.AddMinutes(10)).Now);
        var nn = _programmes.GetNowNext("A", Now.AddMinutes(-80));
        Assert.Equal(Now.AddMinutes(-90), nn.Now?.Start);
        Assert.Single(_programmes.GetGuide("A", Now.AddMinutes(-80), Now.AddMinutes(-70)));
    }

    [Fact]
    public void GetNowNext_batch_matches_single_calls_and_covers_every_key()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        _channels.Replace(pl, [Entry("A", tvgId: "e1"), Entry("B", tvgId: "none"), Entry("C", tvgId: "e1", shift: 1)]);
        var epg = _sources.Add(SourceKind.Epg, "e", "E");
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "a"), (Now.AddHours(1), Now.AddHours(2), "b")), Now, 7);
        _programmes.RebuildMatches();
        var at = Now.AddMinutes(10);
        var batch = _programmes.GetNowNext(["A", "B", "C", "missing", "A"], at);
        Assert.Equal(4, batch.Count);
        foreach (var k in new[] { "A", "B", "C", "missing" }) Assert.Equal(_programmes.GetNowNext(k, at), batch[k]);
        Assert.Equal("a", batch["A"].Now?.Title);
        Assert.Null(batch["B"].Now);
        Assert.Empty(_programmes.GetNowNext([], at));
    }

    [Fact]
    public void GetNowNext_no_epg_gives_nulls()
    {
        Linked();
        var nn = _programmes.GetNowNext("A", Now);
        Assert.Null(nn.Now);
        Assert.Null(nn.Next);
        Assert.Equal(new NowNext(null, null), _programmes.GetNowNext("missing", Now));
    }

    [Fact]
    public void GetGuide_returns_ordered_range()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now.AddHours(2), Now.AddHours(3), "c"), (Now, Now.AddHours(1), "a"), (Now.AddHours(1), Now.AddHours(2), "b")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Equal(["b", "c"], _programmes.GetGuide("A", Now.AddMinutes(90), Now.AddHours(2.5)).Select(p => p.Title));
    }

    [Fact]
    public void SearchProgrammeChannels_finds_by_normalized_title()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "Wiadomości"), (Now.AddHours(-5), Now.AddHours(-4), "Przeszłość")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Equal(["A"], _programmes.SearchProgrammeChannels("wiadomosci", Now));
        Assert.Empty(_programmes.SearchProgrammeChannels("przeszlosc", Now));
        Assert.Empty(_programmes.SearchProgrammeChannels("%", Now));
    }

    [Fact]
    public void GetNowNext_during_open_import_returns_old_data()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "old")), Now, 7);
        _programmes.RebuildMatches();
        NowNext? during = null;
        var hooked = new HookStream(Xml("e1", (Now, Now.AddHours(1), "new")).ToArray(),
            () => during = _programmes.GetNowNext("A", Now.AddMinutes(1)));
        _programmes.ImportEpg(epg, hooked, Now, 7);
        Assert.Equal("old", during?.Now?.Title);
        Assert.Equal("new", _programmes.GetNowNext("A", Now.AddMinutes(1)).Now?.Title);
    }

    [Fact]
    public void Import_handles_100k_programmes_quickly()
    {
        var (_, epg) = Linked();
        var sb = new StringBuilder("<tv>");
        for (var ch = 0; ch < 100; ch++) sb.Append($"<channel id=\"c{ch}\"><display-name>C{ch}</display-name></channel>");
        for (var ch = 0; ch < 100; ch++)
            for (var i = 0; i < 1100; i++)
                sb.Append($"<programme start=\"{Stamp(Now.AddMinutes(i * 10))}\" stop=\"{Stamp(Now.AddMinutes(i * 10 + 10))}\" channel=\"c{ch}\"><title>Show {i}</title><desc>d</desc></programme>");
        var data = new MemoryStream(Encoding.UTF8.GetBytes(sb.Append("</tv>").ToString()));

        var sw = Stopwatch.StartNew();
        _programmes.ImportEpg(epg, data, Now, 7);
        sw.Stop();

        Console.WriteLine($"Import of 110000 programmes took {sw.Elapsed.TotalSeconds:F2}s");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"took {sw.Elapsed}");
        using var c = _db.Open();
        Assert.Equal(110000L, Scalar(c, "SELECT COUNT(*) FROM programme"));
    }

    private static MemoryStream Raw(string body) => new(Encoding.UTF8.GetBytes("<tv>" + body + "</tv>"));

    private static string Prog(string ch, DateTimeOffset start, string title) =>
        $"<programme start=\"{Stamp(start)}\" stop=\"{Stamp(start.AddMinutes(30))}\" channel=\"{ch}\"><title>{title}</title></programme>";

    private static string Decl(string ch) => $"<channel id=\"{ch}\"><display-name>{ch}</display-name></channel>";

    private (long A, long B) TwoLists()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("K")]);
        _channels.Replace(b, [Entry("K")]);
        return (a, b);
    }

    [Fact]
    public void Favorite_on_suffixed_key_stays_when_other_list_drops_and_returns()
    {
        var (a, b) = TwoLists();
        _channels.SetFavorite($"K#{b}", true);
        _channels.Replace(a, []);
        _channels.Replace(b, [Entry("K")]);
        _channels.Replace(a, [Entry("K")]);
        var fav = _channels.Favorites().Single();
        Assert.Equal(($"K#{b}", b), (fav.Key, fav.SourceId));
    }

    [Fact]
    public void Favorite_on_plain_key_does_not_move_to_other_list()
    {
        var (a, b) = TwoLists();
        _channels.SetFavorite("K", true);
        _channels.Replace(a, []);
        _channels.Replace(b, [Entry("K")]);
        _channels.Replace(a, [Entry("K")]);
        var fav = _channels.Favorites().Single();
        Assert.Equal(("K", a), (fav.Key, fav.SourceId));
    }

    [Fact]
    public void Favorite_on_suffixed_key_survives_removal_of_other_list()
    {
        var (a, b) = TwoLists();
        _channels.SetFavorite($"K#{b}", true);
        _sources.Remove(a);
        _channels.Replace(b, [Entry("K")]);
        Assert.Equal(1, _channels.CountFavorites());
    }

    [Fact]
    public void Replace_keeps_epg_matches_of_surviving_channels()
    {
        var (pl, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "show")), Now, 7);
        _programmes.RebuildMatches();
        _channels.Replace(pl, [Entry("A", tvgId: "e1"), Entry("New")]);
        Assert.Equal("show", _programmes.GetNowNext("A", Now.AddMinutes(1)).Now?.Title);
    }

    [Fact]
    public void Replace_resolves_key_collision_with_already_suffixed_key()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("K"), Entry($"K#{b}")]);
        _channels.Replace(b, [Entry("K")]);
        var keys = _channels.All().Select(c => c.Key).ToList();
        Assert.Equal(3, keys.Distinct().Count());
        _channels.Replace(b, [Entry("K")]);
        Assert.Equal(keys, _channels.All().Select(c => c.Key));
    }

    [Fact]
    public void Categories_keep_order_after_a_list_refreshes()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("1", category: "Zeta"), Entry("2", category: "Sport")]);
        _channels.Replace(b, [Entry("3", category: "Sport")]);
        _channels.Replace(a, [Entry("1", category: "Zeta"), Entry("2", category: "Sport")]);
        Assert.Equal(["Zeta", "Sport"], _channels.Categories().Select(c => c.Name));
    }

    [Fact]
    public void New_source_defaults_to_twelve_hour_interval()
    {
        _sources.Add(SourceKind.Playlist, "a", "A");
        var s = _sources.List(SourceKind.Playlist).Single();
        Assert.Equal((720, true), (s.IntervalMinutes, s.AutoRefresh));
    }

    [Fact]
    public void Source_timestamps_are_stored_as_integers()
    {
        var id = _sources.Add(SourceKind.Playlist, "a", "A");
        _sources.RecordAttempt(id, Now, null);
        _sources.RecordSuccess(id, Now, null, null, 0);
        using var c = _db.Open();
        Assert.Equal("integer|integer", Scalar(c, "SELECT typeof(last_attempt)||'|'||typeof(last_success) FROM source"));
    }

    [Fact]
    public void Source_ids_are_not_reused()
    {
        var first = _sources.Add(SourceKind.Playlist, "a", "A");
        _sources.Remove(first);
        Assert.NotEqual(first, _sources.Add(SourceKind.Playlist, "b", "B"));
    }

    [Fact]
    public void Import_clears_future_rows_of_channels_without_new_programmes_but_keeps_past()
    {
        var pl = _sources.Add(SourceKind.Playlist, "p", "P");
        var epg = _sources.Add(SourceKind.Epg, "e", "E");
        var h = (int n) => Now.AddHours(n);
        _programmes.ImportEpg(epg, Raw(Decl("e1") + Decl("e2") + Decl("e3") +
            Prog("e1", h(-3), "e1past") + Prog("e1", h(1), "e1old") + Prog("e2", h(-3), "e2past") +
            Prog("e2", h(1), "e2future") + Prog("e3", h(1), "e3future")), Now, 7);
        _programmes.ImportEpg(epg, Raw(Decl("e1") + Decl("e3") + Prog("e1", h(2), "e1new")), Now, 7);
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT title FROM programme ORDER BY title";
        using var r = cmd.ExecuteReader();
        var titles = new List<string>();
        while (r.Read()) titles.Add(r.GetString(0));
        Assert.Equal(["e1new", "e1old", "e1past", "e2past"], titles);
    }

    [Fact]
    public void Import_with_only_expired_programmes_throws_and_keeps_old_data()
    {
        var (_, epg) = Linked();
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "old")), Now, 7);
        Assert.Throws<InvalidDataException>(() =>
            _programmes.ImportEpg(epg, Xml("e1", (Now.AddDays(-20), Now.AddDays(-20).AddHours(1), "stale")), Now, 7));
        _programmes.RebuildMatches();
        Assert.Equal("old", _programmes.GetNowNext("A", Now.AddMinutes(1)).Now?.Title);
    }

    private sealed class HookStream(byte[] data, Action onFirstRead) : MemoryStream(data)
    {
        private bool _fired;
        private void Fire() { if (_fired) return; _fired = true; onFirstRead(); }
        public override int Read(byte[] buffer, int offset, int count) { Fire(); return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { Fire(); return base.Read(buffer); }
        public override int ReadByte() { Fire(); return base.ReadByte(); }
    }

    // ---- enabled / disabled playlists ----

    private (long A, long B) ListsWithFavorite()
    {
        var a = _sources.Add(SourceKind.Playlist, "a", "A");
        var b = _sources.Add(SourceKind.Playlist, "b", "B");
        _channels.Replace(a, [Entry("1", "Alpha", "News", tvgId: "e1")]);
        _channels.Replace(b, [Entry("2", "Beta", "Sport", tvgId: "e1")]);
        _channels.SetFavorite("2", true);
        return (a, b);
    }

    [Fact]
    public void Disabled_playlist_channels_disappear_everywhere()
    {
        var (_, b) = ListsWithFavorite();
        var epg = _sources.Add(SourceKind.Epg, "e", "E");
        _programmes.ImportEpg(epg, Xml("e1", (Now, Now.AddHours(1), "Match")), Now, 7);
        _programmes.RebuildMatches();
        Assert.Contains("2", _programmes.SearchProgrammeChannels("Match", Now));

        _sources.SetEnabled(b, false);

        Assert.DoesNotContain(_channels.All(), c => c.Key == "2");
        Assert.DoesNotContain(_channels.All(includeHidden: true), c => c.Key == "2");
        Assert.Empty(_channels.ByCategory("Sport"));
        Assert.Empty(_channels.Favorites());
        Assert.Empty(_channels.Search("Beta"));
        Assert.Null(_channels.Find("2"));
        Assert.Equal(1, _channels.CountAll());
        Assert.Equal(1, _channels.CountAll(includeHidden: true));
        Assert.Equal(0, _channels.CountFavorites());
        Assert.DoesNotContain(_channels.Categories(), c => c.Name == "Sport");
        Assert.Equal(["1"], _programmes.SearchProgrammeChannels("Match", Now));
    }

    [Fact]
    public void Reenabled_playlist_comes_back_with_its_favorite()
    {
        var (_, b) = ListsWithFavorite();
        _sources.SetEnabled(b, false);
        _sources.SetEnabled(b, true);
        var fav = Assert.Single(_channels.Favorites());
        Assert.Equal("2", fav.Key);
        Assert.True(fav.IsFavorite);
        Assert.True(_sources.List(SourceKind.Playlist).Single(s => s.Id == b).Enabled);
    }

    [Fact]
    public void Refreshing_a_disabled_playlist_keeps_it_disabled()
    {
        var (_, b) = ListsWithFavorite();
        _sources.SetEnabled(b, false);
        _channels.Replace(b, [Entry("2", "Beta", "Sport"), Entry("3", "Gamma")]);
        Assert.False(_sources.List(SourceKind.Playlist).Single(s => s.Id == b).Enabled);
        Assert.Empty(_channels.Search("Gamma"));
    }

    [Fact]
    public void Epg_child_of_disabled_playlist_reports_disabled()
    {
        var (_, b) = ListsWithFavorite();
        var child = _sources.Add(SourceKind.Epg, "c", "C", parentPlaylistId: b);
        var manual = _sources.Add(SourceKind.Epg, "m", "M");
        _sources.SetEnabled(b, false);
        var epgs = _sources.List(SourceKind.Epg);
        Assert.False(epgs.Single(s => s.Id == child).Enabled);
        Assert.True(epgs.Single(s => s.Id == manual).Enabled);
    }

    [Fact]
    public void Shared_url_tvg_guide_stays_enabled_while_an_enabled_list_uses_it()
    {
        var (a, _) = ListsWithFavorite(); // both lists carry tvg-id e1
        var child = _sources.Add(SourceKind.Epg, "u", "U", parentPlaylistId: a);
        _programmes.ImportEpg(child, Xml("e1", (Now, Now.AddHours(1), "T")), Now, 7);
        _programmes.RebuildMatches();
        _sources.SetEnabled(a, false);
        Assert.True(_sources.List(SourceKind.Epg).Single(s => s.Id == child).Enabled);
    }

    [Fact]
    public void Archive_length_still_counts_disabled_lists()
    {
        var (a, b) = ListsWithFavorite();
        _channels.Replace(b, [Entry("2", "Beta", "Sport", days: 7)]);
        _sources.SetEnabled(b, false);
        Assert.Equal(7, _channels.MaxCatchupDays()); // retention must not prune the archive a disabled list will need again
    }

    [Fact]
    public void Version_2_database_migrates_with_lists_enabled()
    {
        _sources.Add(SourceKind.Playlist, "a", "A");
        using (var c = _db.Open())
        {
            Scalar(c, "ALTER TABLE source DROP COLUMN enabled");
            Scalar(c, "PRAGMA user_version=2");
        }
        var db = new Database(_path);
        Assert.True(new SourceStore(db).List(SourceKind.Playlist).Single().Enabled);
        using var check = db.Open();
        Assert.Equal(3L, Convert.ToInt64(Scalar(check, "PRAGMA user_version")));
    }
}

/// <summary>Single-key lookup for the tests; the app only ever asks for a batch.</summary>
internal static class ProgrammeStoreTestExtensions
{
    public static NowNext GetNowNext(this ProgrammeStore store, string key, DateTimeOffset now) => store.GetNowNext([key], now)[key];
}
