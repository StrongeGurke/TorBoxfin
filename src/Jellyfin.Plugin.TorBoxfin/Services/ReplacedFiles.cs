using System.Text.Json;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>
/// Library files that now stand for another video, as when a better version of an episode arrives.
/// Jellyfin keeps the length and tracks of the old one until they are read again. Survives a restart.
/// </summary>
public sealed class ReplacedFiles
{
    private readonly string _path;
    private readonly object _sync = new();

    public ReplacedFiles(KeyStore keys)
    {
        _path = Path.Combine(keys.Folder, "replaced.json");
    }

    public HashSet<string> All()
    {
        lock (_sync)
        {
            return Load();
        }
    }

    public void Add(string path) => Change(paths => paths.Add(path));

    public void Remove(string path) => Change(paths => paths.Remove(path));

    private void Change(Func<HashSet<string>, bool> change)
    {
        lock (_sync)
        {
            var paths = Load();
            if (change(paths))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(paths));
                File.Move(_path + ".tmp", _path, true);
            }
        }
    }

    private HashSet<string> Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_path)) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }
}
