using System.Buffers.Binary;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Reads up to the given number of bytes at an offset. Fewer bytes mean the file ended.</summary>
public delegate Task<ReadOnlyMemory<byte>> RangeReader(long offset, int length, CancellationToken cancellationToken);

/// <summary>
/// Finds the positions of the key frames of a Matroska file by reading only its index, usually well
/// below one megabyte. Jellyfin does the same for local files, but cannot do it for a .strm.
/// </summary>
public static class MatroskaIndex
{
    private const uint Ebml = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint SeekHead = 0x114D9B74;
    private const uint Seek = 0x4DBB;
    private const uint SeekId = 0x53AB;
    private const uint SeekPosition = 0x53AC;
    private const uint Info = 0x1549A966;
    private const uint TimestampScale = 0x2AD7B1;
    private const uint Duration = 0x4489;
    private const uint Tracks = 0x1654AE6B;
    private const uint TrackEntry = 0xAE;
    private const uint TrackNumber = 0xD7;
    private const uint TrackType = 0x83;
    private const uint Cluster = 0x1F43B675;
    private const uint Cues = 0x1C53BB6B;
    private const uint CuePoint = 0xBB;
    private const uint CueTime = 0xB3;
    private const uint CueTrackPositions = 0xB7;
    private const uint CueTrack = 0xF7;

    private const int WindowSize = 256 * 1024;
    private const int MaxElement = 32 * 1024 * 1024;
    private const int MaxElements = 200;

    public sealed record Result(long DurationTicks, IReadOnlyList<long> KeyframeTicks);

    /// <summary>Returns null when the file is not Matroska or has no usable index.</summary>
    public static async Task<Result?> ReadAsync(RangeReader read, CancellationToken cancellationToken)
    {
        var file = new Window(read);
        var header = await file.HeaderAsync(0, cancellationToken).ConfigureAwait(false);
        if (header is not { Id: Ebml, Size: >= 0 } ebml)
        {
            return null;
        }

        var segment = await file.HeaderAsync(ebml.End, cancellationToken).ConfigureAwait(false);
        if (segment is not { Id: Segment } body)
        {
            return null;
        }

        var known = new Dictionary<uint, long>();
        var lists = new Queue<long>();
        var visited = new HashSet<long>();

        // Everything in front of the first cluster, then whatever the seek heads point at.
        var position = body.Data;
        for (var i = 0; i < MaxElements; i++)
        {
            var element = await file.HeaderAsync(position, cancellationToken).ConfigureAwait(false);
            if (element is not { } found || found.Id == Cluster || found.Size < 0)
            {
                break;
            }

            if (found.Id == SeekHead)
            {
                lists.Enqueue(position);
            }
            else
            {
                known.TryAdd(found.Id, position);
            }

            position = found.End;
            if (known.ContainsKey(Info) && known.ContainsKey(Tracks) && (known.ContainsKey(Cues) || lists.Count > 0))
            {
                break;
            }
        }

        while (lists.TryDequeue(out var at) && visited.Count < 8)
        {
            if (!visited.Add(at) || await file.ElementAsync(at, SeekHead, cancellationToken).ConfigureAwait(false) is not { } list)
            {
                continue;
            }

            foreach (var (_, entry) in Children(list).Where(c => c.Id == Seek))
            {
                uint id = 0;
                long? target = null;
                foreach (var (child, value) in Children(entry))
                {
                    if (child == SeekId && value.Length is > 0 and <= 4)
                    {
                        id = (uint)Unsigned(value.Span);
                    }
                    else if (child == SeekPosition)
                    {
                        target = body.Data + (long)Unsigned(value.Span);
                    }
                }

                if (target is not { } absolute || absolute < body.Data)
                {
                    continue;
                }

                if (id == SeekHead)
                {
                    lists.Enqueue(absolute);
                }
                else
                {
                    known.TryAdd(id, absolute);
                }
            }
        }

        if (!known.TryGetValue(Info, out var infoAt) || !known.TryGetValue(Tracks, out var tracksAt) || !known.TryGetValue(Cues, out var cuesAt)
            || await file.ElementAsync(infoAt, Info, cancellationToken).ConfigureAwait(false) is not { } info
            || await file.ElementAsync(tracksAt, Tracks, cancellationToken).ConfigureAwait(false) is not { } tracks
            || VideoTrack(tracks) is not { } video
            || await file.ElementAsync(cuesAt, Cues, cancellationToken).ConfigureAwait(false) is not { } cues)
        {
            return null;
        }

        var (scale, duration) = Times(info);
        var keyframes = Keyframes(cues, video, scale);
        return IsUsable(duration, keyframes) ? new Result(duration, keyframes) : null;
    }

    /// <summary>A damaged index is worse than none: Jellyfin then falls back to segments of equal length.</summary>
    private static bool IsUsable(long duration, List<long> keyframes)
        => duration > 0 && keyframes.Count > 1 && keyframes[0] < TimeSpan.TicksPerMinute
            && keyframes[^1] <= duration + TimeSpan.TicksPerMinute && keyframes[^1] > duration / 2;

    private static (long Scale, long Duration) Times(ReadOnlyMemory<byte> info)
    {
        long scale = 1_000_000;
        double duration = 0;
        foreach (var (id, value) in Children(info))
        {
            if (id == TimestampScale)
            {
                scale = (long)Unsigned(value.Span);
            }
            else if (id == Duration)
            {
                duration = value.Length switch
                {
                    4 => BinaryPrimitives.ReadSingleBigEndian(value.Span),
                    8 => BinaryPrimitives.ReadDoubleBigEndian(value.Span),
                    _ => 0,
                };
            }
        }

        var ticks = duration * scale / 100;
        return (scale, ticks is > 0 and < long.MaxValue ? (long)ticks : 0);
    }

    private static ulong? VideoTrack(ReadOnlyMemory<byte> tracks)
    {
        foreach (var (_, entry) in Children(tracks).Where(c => c.Id == TrackEntry))
        {
            ulong number = 0, type = 0;
            foreach (var (id, value) in Children(entry))
            {
                number = id == TrackNumber ? Unsigned(value.Span) : number;
                type = id == TrackType ? Unsigned(value.Span) : type;
            }

            if (type == 1)
            {
                return number;
            }
        }

        return null;
    }

    private static List<long> Keyframes(ReadOnlyMemory<byte> cues, ulong video, long scale)
    {
        var result = new List<long>();
        foreach (var (_, point) in Children(cues).Where(c => c.Id == CuePoint))
        {
            ulong? time = null;
            var ours = false;
            foreach (var (id, value) in Children(point))
            {
                if (id == CueTime)
                {
                    time = Unsigned(value.Span);
                }
                else if (id == CueTrackPositions)
                {
                    ours |= Children(value).Any(c => c.Id == CueTrack && Unsigned(c.Data.Span) == video);
                }
            }

            var ticks = ours && time is { } t && t < (ulong)(long.MaxValue / Math.Max(1, scale)) ? (long)t * scale / 100 : -1;
            if (ticks >= 0 && (result.Count == 0 || ticks > result[^1]))
            {
                result.Add(ticks);
            }
        }

        return result;
    }

    private static IEnumerable<(uint Id, ReadOnlyMemory<byte> Data)> Children(ReadOnlyMemory<byte> data)
    {
        var at = 0;
        while (at < data.Length && Header(data.Span[at..]) is { Size: >= 0 } header && header.Size <= data.Length - at - header.Length)
        {
            yield return (header.Id, data.Slice(at + header.Length, (int)header.Size));
            at += header.Length + (int)header.Size;
        }
    }

    private static ulong Unsigned(ReadOnlySpan<byte> data)
    {
        ulong value = 0;
        foreach (var b in data)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    /// <summary>The size is -1 when it is unknown, as in recordings of a live stream.</summary>
    private static (uint Id, long Size, int Length)? Header(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] < 0x10)
        {
            return null;
        }

        var idLength = System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (data.Length <= idLength || data[idLength] == 0)
        {
            return null;
        }

        var sizeLength = System.Numerics.BitOperations.LeadingZeroCount((uint)data[idLength]) - 23;
        if (data.Length < idLength + sizeLength)
        {
            return null;
        }

        var id = (uint)Unsigned(data[..idLength]);
        var mask = (1UL << (7 * sizeLength)) - 1;
        var size = Unsigned(data.Slice(idLength, sizeLength)) & mask;
        return (id, size == mask ? -1 : (long)size, idLength + sizeLength);
    }

    private readonly record struct Element(uint Id, long Data, long Size)
    {
        public long End => Data + Size;
    }

    /// <summary>Keeps the last piece read, so that small elements next to each other cost one request.</summary>
    private sealed class Window
    {
        private readonly RangeReader _read;
        private ReadOnlyMemory<byte> _data;
        private long _start;

        public Window(RangeReader read)
        {
            _read = read;
        }

        public async Task<Element?> HeaderAsync(long offset, CancellationToken cancellationToken)
        {
            var data = await GetAsync(offset, 12, cancellationToken).ConfigureAwait(false);
            return Header(data.Span) is { } header ? new Element(header.Id, offset + header.Length, header.Size) : null;
        }

        public async Task<ReadOnlyMemory<byte>?> ElementAsync(long offset, uint id, CancellationToken cancellationToken)
        {
            if (await HeaderAsync(offset, cancellationToken).ConfigureAwait(false) is not { } header || header.Id != id || header.Size is < 0 or > MaxElement)
            {
                return null;
            }

            var data = await GetAsync(header.Data, (int)header.Size, cancellationToken).ConfigureAwait(false);
            return data.Length == header.Size ? data : null;
        }

        private async Task<ReadOnlyMemory<byte>> GetAsync(long offset, int length, CancellationToken cancellationToken)
        {
            if (offset < _start || offset + length > _start + _data.Length)
            {
                _data = await _read(offset, Math.Max(length, WindowSize), cancellationToken).ConfigureAwait(false);
                _start = offset;
            }

            var from = (int)(offset - _start);
            return _data.Slice(from, Math.Min(length, _data.Length - from));
        }
    }
}
