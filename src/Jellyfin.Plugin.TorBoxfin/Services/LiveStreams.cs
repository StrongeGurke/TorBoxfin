using System.Collections.Concurrent;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record LiveStream(string Name, long Size, long Position, long BytesPerSecond);

/// <summary>What is being watched right now, and how much of it the cache saved.</summary>
public sealed class LiveStreams
{
    /// <summary>A player pausing for a moment between two requests is still playing.</summary>
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Playing> _playing = new();
    private long _fromTorBox;
    private long _fromCache;

    public long FromTorBox => Interlocked.Read(ref _fromTorBox);

    public long FromCache => Interlocked.Read(ref _fromCache);

    public IReadOnlyList<LiveStream> Active()
    {
        var result = new List<LiveStream>();
        foreach (var (key, playing) in _playing)
        {
            if (playing.Snapshot(Linger, Window) is { } live)
            {
                result.Add(live);
            }
            else
            {
                _playing.TryRemove(key, out _);
            }
        }

        return result.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Request Begin(string key, string name, long size, long position)
    {
        var playing = _playing.GetOrAdd(key, _ => new Playing(name, size));
        playing.Change(1);
        return new Request(this, playing, position);
    }

    public sealed class Request : IDisposable
    {
        private readonly LiveStreams _owner;
        private readonly Playing _playing;
        private long _position;

        internal Request(LiveStreams owner, Playing playing, long position)
        {
            _owner = owner;
            _playing = playing;
            _position = position;
        }

        public void Count(int bytes, bool cached)
        {
            _position += bytes;
            _playing.Served(_position, bytes);
            Interlocked.Add(ref cached ? ref _owner._fromCache : ref _owner._fromTorBox, bytes);
        }

        public void Dispose() => _playing.Change(-1);
    }

    internal sealed class Playing
    {
        private readonly string _name;
        private readonly long _size;
        private readonly Queue<(DateTime At, long Bytes)> _served = new();
        private int _requests;
        private long _position;
        private DateTime _seen = DateTime.UtcNow;

        public Playing(string name, long size)
        {
            _name = name;
            _size = size;
        }

        public void Change(int by)
        {
            lock (_served)
            {
                _requests += by;
                _seen = DateTime.UtcNow;
            }
        }

        public void Served(long position, int bytes)
        {
            lock (_served)
            {
                _position = position;
                _seen = DateTime.UtcNow;

                // One entry per half second is precise enough and keeps the list short.
                if (_served.Count > 0 && _seen - _last < TimeSpan.FromMilliseconds(500))
                {
                    _pending += bytes;
                    return;
                }

                _served.Enqueue((_seen, bytes + _pending));
                _pending = 0;
                _last = _seen;
                while (_served.TryPeek(out var old) && _seen - old.At > TimeSpan.FromSeconds(30))
                {
                    _served.Dequeue();
                }
            }
        }

        private DateTime _last;
        private long _pending;

        public LiveStream? Snapshot(TimeSpan linger, TimeSpan window)
        {
            lock (_served)
            {
                var now = DateTime.UtcNow;
                return _requests <= 0 && now - _seen > linger
                    ? null
                    : new LiveStream(_name, _size, _position, (long)(_served.Where(s => now - s.At <= window).Sum(s => s.Bytes) / window.TotalSeconds));
            }
        }
    }
}
