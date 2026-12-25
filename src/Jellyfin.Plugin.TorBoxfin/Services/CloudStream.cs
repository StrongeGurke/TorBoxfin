using System.Buffers;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>An open download that starts at the requested position.</summary>
public sealed class CloudPart : IDisposable
{
    private readonly IDisposable? _owner;

    public CloudPart(Stream body, long total, IDisposable? owner = null)
    {
        Body = body;
        Total = total;
        _owner = owner;
    }

    public Stream Body { get; }

    /// <summary>Size of the whole file.</summary>
    public long Total { get; }

    public void Dispose()
    {
        Body.Dispose();
        _owner?.Dispose();
    }
}

public interface ICloudFile
{
    /// <summary>Identifies the file in the cache.</summary>
    string Key { get; }

    /// <param name="end">Last byte, or null for everything up to the end of the file.</param>
    /// <param name="fresh">Ask for a new link instead of using the known one.</param>
    Task<CloudPart> OpenAsync(long start, long? end, bool fresh, CancellationToken cancellationToken);
}

/// <summary>The requested range is outside of the file.</summary>
public sealed class RangeException : Exception
{
    public RangeException(long? total)
        : base("The range is outside of the file.")
    {
        Total = total;
    }

    public long? Total { get; }
}

/// <summary>
/// Reads a file from the start cache where possible and from TorBox otherwise. A connection that
/// breaks, stalls or ends early is picked up at the same byte, so whoever reads never notices.
/// </summary>
public sealed class CloudStream
{
    private const int BufferSize = 128 * 1024;
    private const int MaxFailures = 6;

    /// <summary>A player that only looks at the beginning of a file needs no connection to TorBox.</summary>
    private const long ConnectAfter = 2 * 1024 * 1024;

    private readonly ICloudFile _file;
    private readonly StartCache? _cache;
    private readonly TimeSpan _stall;
    private readonly TimeSpan _pause;

    public CloudStream(ICloudFile file, StartCache? cache, TimeSpan? stall = null, TimeSpan? pause = null)
    {
        _file = file;
        _cache = cache;
        _stall = stall ?? TimeSpan.FromSeconds(20);
        _pause = pause ?? TimeSpan.FromMilliseconds(300);
    }

    /// <summary>Called with the number of bytes passed on and whether they came from the cache.</summary>
    public Action<int, bool>? Progress { get; init; }

    /// <summary>Copies the inclusive range. An already open part for its beginning can be handed in.</summary>
    public async Task CopyAsync(long position, long end, CloudPart? opened, Stream target, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        Task<CloudPart>? ahead = null;
        long aheadAt = 0;
        var failures = 0;
        var solid = position;
        try
        {
            while (position <= end)
            {
                if (opened is null && _cache?.Find(_file.Key, position) is { } piece)
                {
                    var stop = Math.Min(piece.End, end);
                    var connectAt = stop < end && _cache.Find(_file.Key, stop + 1) is null ? position + ConnectAfter : long.MaxValue;
                    var body = _cache.Open(piece, position);
                    if (body is not null)
                    {
                        await using (body.ConfigureAwait(false))
                        {
                            while (position <= stop)
                            {
                                var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferSize, stop - position + 1)), cancellationToken).ConfigureAwait(false);
                                if (read == 0)
                                {
                                    _cache.Drop(piece);
                                    break;
                                }

                                await WriteAsync(target, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                position += read;
                                Progress?.Invoke(read, true);
                                if (ahead is null && (position >= connectAt || (position > stop && connectAt != long.MaxValue)))
                                {
                                    aheadAt = stop + 1;
                                    ahead = _file.OpenAsync(aheadAt, end, false, cancellationToken);
                                }
                            }
                        }

                        if (position <= stop)
                        {
                            Discard(ahead);
                            ahead = null;
                        }

                        continue;
                    }
                }

                if (ahead is not null && aheadAt != position)
                {
                    // More was stored in the meantime, so that connection starts too early.
                    Discard(ahead);
                    ahead = null;
                }

                try
                {
                    var next = ahead;
                    ahead = null;
                    using var part = opened ?? await (next ?? _file.OpenAsync(position, end, failures > 1, cancellationToken)).ConfigureAwait(false);
                    opened = null;
                    while (position <= end)
                    {
                        var read = await ReadAsync(part.Body, buffer.AsMemory(0, (int)Math.Min(BufferSize, end - position + 1)), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            throw new IOException("TorBox closed the connection early.");
                        }

                        await WriteAsync(target, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        position += read;
                        Progress?.Invoke(read, false);
                        if (position - solid > 1024 * 1024)
                        {
                            solid = position;
                            failures = 0;
                        }
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is IOException or HttpRequestException or TorBoxException or TimeoutException)
                {
                    if (++failures >= MaxFailures)
                    {
                        throw;
                    }

                    opened = null;
                    await Task.Delay(_pause * Math.Pow(2, failures - 1), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            opened?.Dispose();
            Discard(ahead);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Discard(Task<CloudPart>? part)
        => part?.ContinueWith(
            t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    t.Result.Dispose();
                }
                else
                {
                    _ = t.Exception;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

    /// <summary>Only the reader can fail to take data, and then there is nobody left to continue for.</summary>
    private static async ValueTask WriteAsync(Stream target, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        try
        {
            await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new OperationCanceledException("The reader is gone.", ex);
        }
    }

    private async Task<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(_stall);
        try
        {
            return await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("TorBox stopped sending.");
        }
    }
}
