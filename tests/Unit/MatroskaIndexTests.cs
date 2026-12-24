using System.Buffers.Binary;
using Jellyfin.Plugin.TorBoxfin.Services;
using Xunit;

namespace Unit;

public class MatroskaIndexTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindsTheKeyFramesOfTheVideoTrack(bool chainedSeekHead)
    {
        var file = Film(new long[] { 0, 4000, 9500, 20000 }, 21000, chainedSeekHead: chainedSeekHead);
        var reads = 0L;
        var result = await MatroskaIndex.ReadAsync((offset, length, _) => { reads += Math.Min(length, file.Length - offset); return Read(file, offset, length); }, default);

        Assert.NotNull(result);
        Assert.Equal(21 * Second, result.DurationTicks);
        Assert.Equal(new[] { 0, 4 * Second, 95 * Second / 10, 20 * Second }, result.KeyframeTicks);
        Assert.True(reads < file.Length / 2, $"read {reads} of {file.Length} bytes");
    }

    [Fact]
    public async Task HonoursTheTimestampScale()
    {
        var file = Film(new long[] { 0, 40, 80 }, 100, scale: 100_000_000);
        var result = await MatroskaIndex.ReadAsync((o, l, _) => Read(file, o, l), default);
        Assert.Equal(new[] { 0, 4 * Second, 8 * Second }, result!.KeyframeTicks);
    }

    [Fact]
    public async Task RefusesAnIndexThatCoversOnlyTheBeginning()
    {
        var file = Film(new long[] { 0, 4000 }, 60_000);
        Assert.Null(await MatroskaIndex.ReadAsync((o, l, _) => Read(file, o, l), default));
    }

    [Fact]
    public async Task SurvivesDamagedAndForeignFiles()
    {
        var film = Film(new long[] { 0, 4000, 9500 }, 10_000);
        var random = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            var broken = (byte[])film.Clone();
            for (var n = 0; n < 5; n++)
            {
                broken[random.Next(0, 300)] = (byte)random.Next(256);
            }

            var cut = broken[..random.Next(0, broken.Length)];
            await MatroskaIndex.ReadAsync((o, l, _) => Read(i % 2 == 0 ? broken : cut, o, l), default);
        }

        Assert.Null(await MatroskaIndex.ReadAsync((o, l, _) => Read(new byte[5000], o, l), default));
        Assert.Null(await MatroskaIndex.ReadAsync((o, l, _) => Read(Array.Empty<byte>(), o, l), default));
    }

    private static Task<ReadOnlyMemory<byte>> Read(byte[] file, long offset, int length)
        => Task.FromResult<ReadOnlyMemory<byte>>(offset < 0 || offset >= file.Length ? Array.Empty<byte>() : file.AsMemory((int)offset, (int)Math.Min(length, file.Length - offset)));

    /// <summary>A film with an audio track in front, two megabytes of content and the index at the end.</summary>
    private static byte[] Film(long[] keyframes, double duration, uint scale = 1_000_000, bool chainedSeekHead = false)
    {
        var length = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(length, duration);
        var info = Element(0x1549A966, Element(0x2AD7B1, Number(scale)), Element(0x4489, length));
        var tracks = Element(0x1654AE6B, Track(1, 2), Track(2, 1));
        var cluster = Element(0x1F43B675, new byte[2 * 1024 * 1024]);
        var cues = Element(0x1C53BB6B, keyframes
            .SelectMany(k => new[] { Cue(k, 2), Cue(k + 1, 1) })
            .ToArray());

        // Fixed width positions, so that the seek head has the same size whatever they are.
        var headSize = SeekHead(0x1C53BB6B, 0).Length;
        long cluster0 = headSize + info.Length + tracks.Length;
        var end = cluster0 + cluster.Length;
        byte[] head, tail;
        if (chainedSeekHead)
        {
            head = SeekHead(0x114D9B74, end);
            tail = SeekHead(0x1C53BB6B, end + headSize);
        }
        else
        {
            head = SeekHead(0x1C53BB6B, end);
            tail = Array.Empty<byte>();
        }

        return Element(0x1A45DFA3, Element(0x4282, "matroska"u8.ToArray()))
            .Concat(Element(0x18538067, head, info, tracks, cluster, tail, cues))
            .ToArray();
    }

    private static byte[] SeekHead(uint id, long position)
    {
        var at = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(at, position);
        return Element(0x114D9B74, Element(0x4DBB, Element(0x53AB, Id(id)), Element(0x53AC, at)));
    }

    private static byte[] Track(byte number, byte type) => Element(0xAE, Element(0xD7, new[] { number }), Element(0x83, new[] { type }));

    private static byte[] Cue(long time, byte track)
        => Element(0xBB, Element(0xB3, Number((ulong)time)), Element(0xB7, Element(0xF7, new[] { track }), Element(0xF1, new byte[] { 0 })));

    private static byte[] Number(ulong value)
    {
        var data = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(data, value);
        return data;
    }

    private static byte[] Id(uint id)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, id);
        return data.SkipWhile(b => b == 0).ToArray();
    }

    private static byte[] Element(uint id, params byte[][] content)
    {
        var data = content.SelectMany(c => c).ToArray();
        var size = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(size, data.Length);
        size[0] = 0x01;
        return Id(id).Concat(size).Concat(data).ToArray();
    }
}
