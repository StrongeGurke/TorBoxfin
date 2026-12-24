using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>One stored part of a file. End is the last byte.</summary>
public sealed record CachePiece(string Path, string Key, long Start, long End, long Total)
{
    public long Length => End - Start + 1;
}

/// <summary>
/// Keeps the parts of films on disk that a player asks for first. What was not used for the longest
/// time goes first. File names are hashes, so they do not tell what somebody watches.
/// </summary>
public sealed class StartCache
{
    private const long MinFree = 5L << 30;

    private readonly string _folder;
    private readonly Func<long> _limit;
    private readonly object _sync = new();
    private readonly Dictionary<string, List<CachePiece>> _pieces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _used = new(StringComparer.Ordinal);
    private long _bytes;

    public StartCache(IApplicationPaths paths)
        : this(System.IO.Path.Combine(paths.CachePath, "torboxfin"), () => (long)Math.Clamp(Plugin.Instance?.Configuration.StartCacheGb ?? 0, 0, 1000) << 30)
    {
    }

    public StartCache(string folder, Func<long> limit)
    {
        _folder = folder;
        _limit = limit;
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles().OrderBy(f => f.LastWriteTimeUtc).ToList())
        {
            if (Parse(file) is { } piece)
            {
                Add(piece, file.LastWriteTimeUtc);
            }
            else if (file.Extension == ".part")
            {
                file.Delete();
            }
        }
    }

    public long Limit => _limit();

    public long Bytes
    {
        get
        {
            lock (_sync)
            {
                return _bytes;
            }
        }
    }

    public CachePiece? Find(string key, long position)
    {
        lock (_sync)
        {
            return _pieces.TryGetValue(Hash(key), out var list) ? list.Where(p => p.Start <= position && position <= p.End).MaxBy(p => p.End) : null;
        }
    }

    /// <summary>Size of the whole file, if any part of it is here.</summary>
    public long? Total(string key)
    {
        lock (_sync)
        {
            return _pieces.TryGetValue(Hash(key), out var list) && list.Count > 0 ? list[0].Total : null;
        }
    }

    public Stream? Open(CachePiece piece, long position)
    {
        try
        {
            var stream = new FileStream(piece.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
            stream.Seek(position - piece.Start, SeekOrigin.Begin);
            Touch(piece);
            return stream;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Drop(piece);
            return null;
        }
    }

    public void Touch(CachePiece piece)
    {
        lock (_sync)
        {
            if (!_used.TryGetValue(piece.Path, out var last) || DateTime.UtcNow - last < TimeSpan.FromMinutes(1))
            {
                return;
            }

            _used[piece.Path] = DateTime.UtcNow;
        }

        try
        {
            File.SetLastWriteTimeUtc(piece.Path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Stores a part written by the callback. False when there is no room or it stayed incomplete.</summary>
    public async Task<bool> PutAsync(string key, long start, long end, long total, Func<Stream, Task> write)
    {
        var length = end - start + 1;
        if (length <= 0 || length > _limit())
        {
            return false;
        }

        CreateFolder();
        if (Free() is { } free && free < MinFree + length)
        {
            return false;
        }

        var hash = Hash(key);
        var path = System.IO.Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"{hash}-{start}-{end}-{total}"));
        var temp = System.IO.Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var file = new FileStream(temp, options);
            await using (file.ConfigureAwait(false))
            {
                await write(file).ConfigureAwait(false);
                if (file.Length != length)
                {
                    return false;
                }
            }

            File.Move(temp, path, true);
            lock (_sync)
            {
                Remove(path);
                Add(new CachePiece(path, hash, start, end, total), DateTime.UtcNow);
            }

            Trim();
            return true;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public void Drop(CachePiece piece)
    {
        lock (_sync)
        {
            Remove(piece.Path);
        }

        Delete(piece.Path);
    }

    public void Clear() => Shrink(0);

    /// <summary>Also applies a limit that was lowered in the settings.</summary>
    public void Trim() => Shrink(_limit());

    private void Shrink(long limit)
    {
        var gone = new List<string>();
        lock (_sync)
        {
            foreach (var path in _used.OrderBy(u => u.Value).Select(u => u.Key).ToList())
            {
                if (_bytes <= limit)
                {
                    break;
                }

                Remove(path);
                gone.Add(path);
            }
        }

        gone.ForEach(Delete);
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16);

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
        }
    }

    private static CachePiece? Parse(FileInfo file)
    {
        var parts = file.Name.Split('-');
        return parts.Length == 4 && parts[0].Length == 32
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            && file.Length == end - start + 1
            ? new CachePiece(file.FullName, parts[0], start, end, total)
            : null;
    }

    private void Add(CachePiece piece, DateTime used)
    {
        if (!_pieces.TryGetValue(piece.Key, out var list))
        {
            _pieces[piece.Key] = list = new List<CachePiece>();
        }

        list.Add(piece);
        _used[piece.Path] = used;
        _bytes += piece.Length;
    }

    private void Remove(string path)
    {
        if (!_used.Remove(path))
        {
            return;
        }

        var key = System.IO.Path.GetFileName(path).Split('-')[0];
        var list = _pieces[key];
        _bytes -= list.Where(p => p.Path == path).Sum(p => p.Length);
        list.RemoveAll(p => p.Path == path);
        if (list.Count == 0)
        {
            _pieces.Remove(key);
        }
    }

    private void CreateFolder()
    {
        if (Directory.Exists(_folder))
        {
            return;
        }

        Directory.CreateDirectory(_folder);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private long? Free()
    {
        try
        {
            return new DriveInfo(_folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        {
            return null;
        }
    }
}
