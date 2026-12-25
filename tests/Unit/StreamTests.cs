using Jellyfin.Plugin.TorBoxfin.Services;
using Xunit;

namespace Unit;

public sealed class StreamTests : IDisposable
{
    private static readonly byte[] Film = Enumerable.Range(0, 3_000_000).Select(i => (byte)(i * 31 % 251)).ToArray();

    private readonly string _folder = Directory.CreateTempSubdirectory("torboxfin-unit").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task ABrokenConnectionIsPickedUpAtTheSameByte()
    {
        var file = new FlakyFile { BreakAfter = 400_000 };
        Assert.Equal(Film[1000..2_500_001], await ReadAsync(file, null, 1000, 2_500_000));
        Assert.Equal(5, file.Opened);
    }

    [Fact]
    public async Task AStalledConnectionIsReplaced()
    {
        var file = new FlakyFile { StallOnce = true };
        Assert.Equal(Film, await ReadAsync(file, null, 0, Film.Length - 1));
        Assert.Equal(2, file.Opened);
    }

    [Fact]
    public async Task GivesUpWhenNothingArrivesAnyMore()
    {
        var file = new FlakyFile { BreakAfter = 0 };
        await Assert.ThrowsAnyAsync<IOException>(() => ReadAsync(file, null, 0, 100));
        Assert.Equal(6, file.Opened);
        Assert.True(file.AskedForFreshLink);
    }

    [Fact]
    public async Task TheBeginningComesFromTheCache()
    {
        var cache = new StartCache(_folder, () => 10_000_000);
        await PutAsync(cache, 0, 999_999);
        var file = new FlakyFile();
        Assert.Equal(Film[..500_000], await ReadAsync(file, cache, 0, 499_999));
        Assert.Equal(0, file.Opened);
        Assert.Equal(Film, await ReadAsync(file, cache, 0, Film.Length - 1));
        Assert.Equal((1, 1_000_000), (file.Opened, file.LastStart));
        Assert.Equal(Film[900_000..1_200_000], await ReadAsync(file, cache, 900_000, 1_199_999));
    }

    [Fact]
    public async Task APartStoredWhilePlayingDoesNotRepeatBytes()
    {
        var cache = new StartCache(_folder, () => 10_000_000);
        await PutAsync(cache, 0, 999_999);
        var file = new FlakyFile { WhenOpened = () => Store(cache, 1_000_000, 1_499_999) };
        Assert.Equal(Film, await ReadAsync(file, cache, 0, Film.Length - 1));
    }

    [Fact]
    public async Task ADamagedCacheIsNoticed()
    {
        var cache = new StartCache(_folder, () => 10_000_000);
        await PutAsync(cache, 0, 999_999);
        using (var stream = File.OpenWrite(Directory.GetFiles(_folder).Single()))
        {
            stream.SetLength(300_000);
        }

        Assert.Equal(Film, await ReadAsync(new FlakyFile(), cache, 0, Film.Length - 1));
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public async Task TheCacheKeepsItsLimitAndSurvivesARestart()
    {
        var limit = 2_500_000L;
        var cache = new StartCache(_folder, () => limit);
        for (var i = 0; i < 4; i++)
        {
            await PutAsync(cache, 0, 999_999, "film " + i);
            await Task.Delay(20);
        }

        Assert.Equal(2_000_000, cache.Bytes);
        Assert.Null(cache.Find("film 1", 0));

        await File.WriteAllTextAsync(Path.Combine(_folder, "left.part"), "x");
        var again = new StartCache(_folder, () => limit);
        Assert.Equal(2_000_000, again.Bytes);
        Assert.NotNull(again.Find("film 3", 999_999));
        Assert.Equal(Film.Length, again.Total("film 3"));
        Assert.Null(again.Find("film 3", 1_000_000));
        Assert.All(Directory.GetFiles(_folder), f => Assert.DoesNotContain("film", Path.GetFileName(f)));

        limit = 0;
        again.Trim();
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task AnIncompletePartIsNotKept()
    {
        var cache = new StartCache(_folder, () => 10_000_000);
        Assert.False(await cache.PutAsync("a", 0, 99, 1000, s => s.WriteAsync(new byte[50]).AsTask()));
        await Assert.ThrowsAsync<IOException>(() => cache.PutAsync("a", 0, 99, 1000, _ => throw new IOException()));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData(1000, null)]
    [InlineData(17L << 20, 0.5)]
    [InlineData(5L << 30, 0.001)]
    [InlineData(5L << 30, 0.5)]
    [InlineData(5L << 30, 0.9999)]
    public void PreparedPartsAreInsideAndDoNotOverlap(long total, double? fraction)
    {
        var parts = PrefetchService.Wanted(total, fraction).OrderBy(p => p.Start).ToList();
        Assert.Equal((0, true), (parts[0].Start, parts[^1].End == total - 1));
        Assert.All(parts, p => Assert.True(p.Start <= p.End));
        Assert.All(parts.Zip(parts.Skip(1)), p => Assert.True(p.First.End < p.Second.Start));
    }

    private static Task PutAsync(StartCache cache, int start, int end, string key = "film")
        => cache.PutAsync(key, start, end, Film.Length, s => s.WriteAsync(Film.AsMemory(start, end - start + 1)).AsTask());

    /// <summary>Done when it returns, so that the next look into the cache finds it.</summary>
    private static void Store(StartCache cache, int start, int end) => Task.Run(() => PutAsync(cache, start, end)).Wait();

    private static async Task<byte[]> ReadAsync(ICloudFile file, StartCache? cache, long start, long end)
    {
        using var target = new MemoryStream();
        await new CloudStream(file, cache, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1)).CopyAsync(start, end, null, target, default);
        return target.ToArray();
    }

    private sealed class FlakyFile : ICloudFile
    {
        public string Key => "film";

        public int? BreakAfter { get; init; }

        public Action? WhenOpened { get; init; }

        public bool StallOnce { get; init; }

        public int Opened { get; private set; }

        public long LastStart { get; private set; }

        public bool AskedForFreshLink { get; private set; }

        public Task<CloudPart> OpenAsync(long start, long? end, bool fresh, CancellationToken cancellationToken)
        {
            Opened++;
            LastStart = start;
            AskedForFreshLink |= fresh;
            var stall = StallOnce && Opened == 1;
            WhenOpened?.Invoke();
            return Task.FromResult(new CloudPart(new Body(start, end ?? Film.Length - 1, BreakAfter, stall), Film.Length));
        }

        private sealed class Body : MemoryStream
        {
            private readonly int? _breakAfter;
            private readonly bool _stall;

            public Body(long start, long end, int? breakAfter, bool stall)
                : base(Film, (int)start, (int)(end - start + 1))
            {
                _breakAfter = breakAfter;
                _stall = stall;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position >= _breakAfter)
                {
                    throw new IOException("reset");
                }

                if (_stall && Position > 100_000)
                {
                    await Task.Delay(-1, cancellationToken);
                }

                return Read(buffer.Span);
            }
        }
    }
}
