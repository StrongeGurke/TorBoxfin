using System.Text.Json;
using Jellyfin.Plugin.TorBoxfin.Services;
using Xunit;

namespace Unit;

public class ReleaseNameTests
{
    [Theory]
    [InlineData("Sintel.2010.German.DL.1080p.BDRip.h265-GRP", "Sintel", 2010)]
    [InlineData("[1080p] Past Lives 2023 German AC3 DL 1080p Web x265", "Past Lives", 2023)]
    [InlineData("Blade.Runner.2049.2017.2160p.UHD.BluRay.x265", "Blade Runner 2049", 2017)]
    [InlineData("www.example.com - Some Film (2001) 720p", "Some Film", 2001)]
    [InlineData("2012.2009.1080p.BluRay", "2012", 2009)]
    [InlineData("Home.Alone.1992.Ger.Eng.DTS.DL.1080p.BluRay.AVC.Remux-GRP", "Home Alone", 1992)]
    [InlineData("Some.Show.S02.German.DL.1080p.WEB.H264-GRP", "Some Show", null)]
    [InlineData("Flow", "Flow", null)]
    [InlineData("A.Complete.Unknown.2024.German.DL.1080p.WEB.H264-GRP", "A Complete Unknown", 2024)]
    [InlineData("The.English.Patient.1996.1080p.BluRay.x264", "The English Patient", 1996)]
    [InlineData("The.English.S01E02.1080p.WEB", "The English", null)]
    [InlineData("Some.Film.German.2010.AC3.BDRip", "Some Film", 2010)]
    [InlineData("Some.Film.German.DL.2010.1080p.BluRay", "Some Film", 2010)]
    [InlineData("Some.Film.Extended.Cut.2010.1080p.BluRay", "Some Film", 2010)]
    [InlineData("Some.Show.Complete.Series.S01-S03.1080p", "Some Show", null)]
    [InlineData("Some.Film.German.Subbed-GRP", "Some Film", null)]
    public void TitleAndYear(string name, string title, int? year)
    {
        Assert.Equal((title, year), ReleaseName.TitleAndYear(name));
    }

    [Theory]
    [InlineData("Show.S01E02.German.1080p", 1, 2, null)]
    [InlineData("show 3x07 final", 3, 7, null)]
    [InlineData("Show.S01E01E02.WEB", 1, 1, 2)]
    [InlineData("Show.S01E01E02E03.WEB", 1, 1, 3)]
    [InlineData("Show.S01E01-E02-E03.WEB", 1, 1, 3)]
    [InlineData("[Group] Some Anime - 07 [1080p]", 1, 7, null)]
    public void Episodes(string name, int season, int episode, int? last)
    {
        var marker = ReleaseName.Episode(name, name);
        Assert.NotNull(marker);
        Assert.Equal((season, episode, last), (marker.Season, marker.Episode, marker.LastEpisode));
    }

    [Theory]
    [InlineData("Film.2009.1080p.BluRay.x264")]
    [InlineData("Film.1920x1080.Demo")]
    public void NoEpisode(string name) => Assert.Null(ReleaseName.Episode(name, name));
}

public class PlannerTests
{
    private const long Big = 2L << 30;

    private static TorBoxFile File(long download, long id, string name, string path, long size = Big)
        => new(DownloadKind.Torrent, download, id, name, path, size);

    [Fact]
    public void MoviesShowsAndSubtitles()
    {
        var plan = LibraryPlanner.Build(
            new[]
            {
                File(1, 0, "Film.2020.1080p.BluRay-GRP", "Film.2020.1080p.BluRay-GRP/grp-film.mkv"),
                File(1, 1, "Film.2020.1080p.BluRay-GRP", "Film.2020.1080p.BluRay-GRP/Subs/grp-film.german.forced.srt", 1000),
                File(1, 2, "Film.2020.1080p.BluRay-GRP", "Film.2020.1080p.BluRay-GRP/Sample/grp-film-sample.mkv"),
                File(2, 0, "My.Show.S01.1080p.WEB", "My.Show.S01.1080p.WEB/My.Show.S01E01.mkv"),
                File(3, 0, "My.Show.S01E01.720p", "My.Show.S01E01.720p/abc-s01e01.mkv", Big / 2),
                File(4, 0, "Setup", "Setup/virus.exe"),
            },
            1024,
            true,
            false);

        Assert.Equal(
            new[]
            {
                "Movies/Film (2020)/Film (2020) - 1080p BluRay.strm",
                "Shows/My Show/Season 01/My Show S01E01.strm",
                "Movies/Film (2020)/Film (2020) - 1080p BluRay.de.forced.srt",
            },
            plan.Files.Select(f => f.Path));
        Assert.Equal((1, 1, 1), (plan.Movies, plan.Episodes, plan.HiddenDuplicates));
        Assert.Equal(2, plan.Files[1].Source.DownloadId);
    }

    [Fact]
    public void TwoVersionsOfAFilmShareAFolderAndKeepTheirNames()
    {
        var plan = LibraryPlanner.Build(
            new[] { File(1, 0, "Film.2020.1080p.WEB", "Film.2020.1080p.WEB/a.mkv"), File(2, 0, "Film 2020 1080p WEB", "Film 2020 1080p WEB/b.mkv") },
            1024,
            true,
            false);
        Assert.Equal(new[] { "Movies/Film (2020)/Film (2020) - 1080p WEB.strm", "Movies/Film (2020)/Film (2020) - 1080p WEB 2.strm" }, plan.Files.Select(f => f.Path));
    }

    [Fact]
    public void SubtitlesGoToTheVideoWithTheLongestCommonName()
    {
        var plan = LibraryPlanner.Build(
            new[]
            {
                File(1, 0, "Saga.Collection", "Saga.Collection/Saga.mkv"),
                File(1, 1, "Saga.Collection", "Saga.Collection/Saga 2.mkv"),
                File(1, 2, "Saga.Collection", "Saga.Collection/Saga 2.en.srt", 1000),
            },
            1024,
            true,
            false);
        Assert.Equal("Movies/Saga 2/Saga 2.en.srt", Assert.Single(plan.Files, f => f.Subtitle).Path);
    }

    [Fact]
    public void SubtitlesOfAHiddenEpisodeAreNotGivenToAnother()
    {
        var plan = LibraryPlanner.Build(
            new[]
            {
                File(1, 0, "Show.S01.720p", "Show.S01.720p/Show.S01E01.mkv", Big / 2),
                File(1, 1, "Show.S01.720p", "Show.S01.720p/Show.S01E02.mkv", Big / 2),
                File(1, 2, "Show.S01.720p", "Show.S01.720p/Subs/x-s01e02.en.srt", 1000),
                File(2, 0, "Show.S01E02.1080p", "Show.S01E02.1080p/Show.S01E02.mkv"),
            },
            1024,
            true,
            false);
        Assert.DoesNotContain(plan.Files, f => f.Subtitle);
    }

    [Fact]
    public void CollectionsUseTheFileNames()
    {
        var plan = LibraryPlanner.Build(
            new[] { File(1, 0, "Saga.Collection", "Saga.Collection/One.2001.mkv"), File(1, 1, "Saga.Collection", "Saga.Collection/Two.2002.mkv") },
            1024,
            true,
            false);
        Assert.Equal(new[] { "Movies/One (2001)/One (2001).strm", "Movies/Two (2002)/Two (2002).strm" }, plan.Files.Select(f => f.Path));
    }

    [Fact]
    public void NumberedFilesAreEpisodes()
    {
        var files = Enumerable.Range(1, 4).Select(i => File(1, i, "[x] Spring BD 1080p", $"[x] Spring BD 1080p/Spring {i:00} [BD 1080p].mkv")).ToList();
        var plan = LibraryPlanner.Build(files, 1024, true, false);
        Assert.Equal((0, 4), (plan.Movies, plan.Episodes));
        Assert.Equal("Shows/Spring/Season 01/Spring S01E01.strm", plan.Files[0].Path);
    }

    [Fact]
    public void FileTreeMirrorsTorBoxAndStaysInside()
    {
        var plan = LibraryPlanner.Build(new[] { File(1, 0, "..", "../../etc/x.mkv"), File(2, 0, "A", "A/b/c.mkv") }, 1024, false, true);
        var tree = plan.Files.Where(f => f.Path.StartsWith("Files/", StringComparison.Ordinal)).Select(f => f.Path).ToList();
        Assert.Equal(new[] { "Files/A/b/c.strm" }, tree);
        Assert.All(plan.Files, f => Assert.DoesNotContain("..", f.Path.Split('/')));
    }

    [Fact]
    public void FileTreeKeepsTheFolderOfADownloadWithAnotherName()
    {
        // TorBox can name a torrent after one of its files. Its WebDAV shows the folder inside the torrent.
        var plan = LibraryPlanner.Build(
            new[]
            {
                File(1, 0, "Show.S00E06.OVA.mkv", "Show.S03.1080p/Specials/Show.S00E06.OVA.mkv"),
                File(2, 0, "Loose.Files", "Loose.S01E01.mkv"),
            },
            1024,
            false,
            true);
        var tree = plan.Files.Where(f => f.Path.StartsWith("Files/", StringComparison.Ordinal)).Select(f => f.Path).ToList();
        Assert.Equal(new[] { "Files/Show.S03.1080p/Specials/Show.S00E06.OVA.strm", "Files/Loose.Files/Loose.S01E01.strm" }, tree);
    }
}

public class PathSafetyTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("ж")]
    [InlineData("映")]
    [InlineData("🎬")]
    public void LongNamesFitIntoAFileSystem(string letter)
    {
        // 255 bytes is the usual limit, and a quality, a language and an extension are still added.
        var name = PathSafety.SanitizeName(string.Concat(Enumerable.Repeat(letter, 300)) + ".mkv")!;
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 190, 200);
        Assert.EndsWith(letter + ".mkv", name, StringComparison.Ordinal);
    }
}

public class LinkAndListTests
{
    [Fact]
    public void SignedAddressesRoundTripAndRejectChanges()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var keys = new KeyStore(folder);
        var links = new StreamLinks(keys, new TorBoxClient(keys, new HttpClient()));
        var url = "http://127.0.0.1:8096" + links.PathFor(new TorBoxFile(DownloadKind.Usenet, 5, 7, "n", "n/a.mkv", 1));

        Assert.Equal((DownloadKind.Usenet, 5L, 7L), links.TryRead(url));
        Assert.Null(links.TryRead(url.Replace("/5/", "/6/", StringComparison.Ordinal)));
        Assert.Null(links.TryRead("https://example.com/movie.mkv"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(Path.Combine(folder, "secret")));
        }

        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task ASlowSubtitleDoesNotLookLikeACancelledSync()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var keys = new KeyStore(folder);
        keys.SetApiKey("key");
        var client = new TorBoxClient(keys, new HttpClient(new Answer(_ => Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"success":true,"data":"https://cdn.example/a"}""") }))));
        var sync = new SyncService(client, new StreamLinks(keys, client), keys, new ReplacedFiles(keys), null!, null!, null!)
        {
            Http = new HttpClient(new Answer(async token =>
            {
                await Task.Delay(-1, token);
                return new HttpResponseMessage();
            })) { Timeout = TimeSpan.FromMilliseconds(50) },
        };
        await Assert.ThrowsAsync<TorBoxException>(() => sync.DownloadAsync(new TorBoxFile(DownloadKind.Torrent, 1, 2, "n", "n/a.srt", 1), Path.Combine(folder, "a.srt"), default));
        Directory.Delete(folder, true);
    }

    [Fact]
    public void ReplacedFilesAreRememberedUntilTheyWereRead()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var keys = new KeyStore(folder);
        new ReplacedFiles(keys).Add("/a.strm");
        new ReplacedFiles(keys).Add("/b.strm");
        new ReplacedFiles(keys).Remove("/a.strm");
        Assert.Equal(new[] { "/b.strm" }, new ReplacedFiles(keys).All());
        System.IO.File.WriteAllText(Path.Combine(folder, "replaced.json"), "broken");
        Assert.Empty(new ReplacedFiles(keys).All());
        Directory.Delete(folder, true);
    }

    private sealed class Answer(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(cancellationToken);
    }

    [Fact]
    public void OnlyFinishedCleanFilesAreListed()
    {
        using var json = JsonDocument.Parse("""
            [{"id":1,"download_type":"torrent","download_present":true,"name":"A","files":[{"id":0,"name":"A/a.mkv","size":5},{"id":1,"name":"A/b.mkv","infected":true}]},
             {"id":2,"download_type":"usenet","download_present":false,"name":"B","files":[{"id":0,"name":"B/b.mkv","size":5}]},
             {"id":3,"download_type":"webdl","download_present":true,"name":"C","files":null}]
            """);
        var file = Assert.Single(TorBoxClient.Parse(json.RootElement));
        Assert.Equal("A/a.mkv", file.Path);
    }

    [Fact]
    public void MountLinksMatchByNameFolderAndSize()
    {
        var files = new[]
        {
            new TorBoxFile(DownloadKind.Torrent, 1, 0, "Pack", "Pack/E01.mkv", 10),
            new TorBoxFile(DownloadKind.Torrent, 2, 0, "Other", "Other/E01.mkv", 20),
        }.ToLookup(f => f.Name, StringComparer.Ordinal);

        Assert.Equal(2, MountSwitcher.Match(files, "Other/E01.mkv", null)!.DownloadId);
        Assert.Equal(1, MountSwitcher.Match(files, "Renamed/E01.mkv", 10)!.DownloadId);
        Assert.Null(MountSwitcher.Match(files, "Renamed/E01.mkv", null));
        Assert.Null(MountSwitcher.Match(files, "Pack/E02.mkv", 10));
    }
}

public class NewFeatureTests
{
    private static TorBoxFile File(long download, string name, string path)
        => new(DownloadKind.Torrent, download, 0, name, path, 2L << 30);

    [Fact]
    public void TitleRulesRenameAndHide()
    {
        var rules = TitleRules.Parse("# comment\nweird.name = Real Film (1999)\nhome video =\nx = ignored\nkimetsu = Demon Slayer (2019)");
        Assert.Equal(3, rules.Count);
        var plan = LibraryPlanner.Build(
            new[]
            {
                File(1, "Weird.Name.1080p", "Weird.Name.1080p/Weird.Name.1080p.mkv"),
                File(2, "My.Home.Video", "My.Home.Video/My.Home.Video.mkv"),
                File(3, "Kimetsu.no.Yaiba.S01", "Kimetsu.no.Yaiba.S01/Kimetsu.no.Yaiba.S01E01.mkv"),
            },
            0,
            false,
            true,
            rules);
        var paths = plan.Files.Select(f => f.Path).ToList();
        Assert.Contains("Movies/Real Film (1999)/Real Film (1999) - 1080p.strm", paths);
        Assert.Contains(paths, p => p.StartsWith("Shows/Demon Slayer (2019)/Season 01/", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.StartsWith("Movies/", StringComparison.Ordinal) && p.Contains("Home", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.StartsWith("Files/My.Home.Video/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("magnet:?xt=urn:btih:abc", null, DownloadKind.Torrent)]
    [InlineData("https://indexer.example/get/release.nzb", null, DownloadKind.Usenet)]
    [InlineData("https://indexer.example/api?t=get&id=1", null, DownloadKind.Usenet)]
    [InlineData("https://indexer.example/dl/1", "usenet", DownloadKind.Usenet)]
    [InlineData("https://hoster.example/file.mkv", null, DownloadKind.WebDl)]
    public void AddDetectsKind(string link, string? type, DownloadKind kind)
        => Assert.Equal(kind, AddInput.Read(link, null, null, type)!.Kind);

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("just words")]
    [InlineData("https://a.example/x\r\ny")]
    public void AddRefusesOtherInput(string link) => Assert.Null(AddInput.Read(link, null, null, null));

    [Fact]
    public void AddTakesOnlyTorrentAndNzbFiles()
    {
        Assert.Equal(DownloadKind.Usenet, AddInput.Read(null, "a.NZB", Convert.ToBase64String(new byte[] { 1 }), null)!.Kind);
        Assert.Null(AddInput.Read(null, "a.exe", Convert.ToBase64String(new byte[] { 1 }), null));
        Assert.Null(AddInput.Read(null, "a.torrent", "not base64!", null));
    }

    [Fact]
    public void DownloadStates()
    {
        using var doc = JsonDocument.Parse("""[{"id":1,"download_type":"usenet","name":"a","download_state":"failed (x)","download_present":false},{"id":2,"download_type":"torrent","name":"b","download_state":"downloading","progress":0.5,"eta":60,"download_present":false},{"id":3,"download_type":"torrent","name":"c","download_state":"cached","download_present":true,"expires_at":"2030-01-01T00:00:00Z"}]""");
        var list = TorBoxClient.ParseDownloads(doc.RootElement).ToList();
        Assert.True(list[0].Failed && !list[0].Running);
        Assert.True(list[1].Running);
        Assert.Equal(60, list[1].EtaSeconds);
        Assert.True(!list[2].Running && list[2].ExpiresAt is not null);
    }

    [Fact]
    public void LargeRemovals()
    {
        Assert.False(RemovalGuard.IsLarge(10, 12));
        Assert.False(RemovalGuard.IsLarge(30, 1000));
        Assert.True(RemovalGuard.IsLarge(50, 60));
    }
}
