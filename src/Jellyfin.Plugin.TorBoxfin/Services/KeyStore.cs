using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>
/// Keeps the TorBox API key and the link signing secret in files only the Jellyfin user can read.
/// They are deliberately not part of the plugin configuration, which Jellyfin serves to browsers.
/// </summary>
public sealed class KeyStore
{
    private readonly string _folder;
    private readonly object _sync = new();
    private byte[]? _secret;

    public KeyStore(IApplicationPaths paths)
        : this(Path.Combine(paths.PluginConfigurationsPath, "TorBoxfin"))
    {
    }

    public KeyStore(string folder)
    {
        _folder = folder;
    }

    public string Folder => _folder;

    private string KeyPath => Path.Combine(_folder, "apikey");

    public string? ApiKey
    {
        get
        {
            lock (_sync)
            {
                return File.Exists(KeyPath) ? File.ReadAllText(KeyPath).Trim() : null;
            }
        }
    }

    public void SetApiKey(string? key)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                File.Delete(KeyPath);
                return;
            }

            WritePrivate(KeyPath, key.Trim());
        }
    }

    public byte[] SigningSecret
    {
        get
        {
            lock (_sync)
            {
                if (_secret is not null)
                {
                    return _secret;
                }

                var path = Path.Combine(_folder, "secret");
                if (!File.Exists(path))
                {
                    WritePrivate(path, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
                }

                return _secret = Convert.FromHexString(File.ReadAllText(path).Trim());
            }
        }
    }

    private void WritePrivate(string path, string content)
    {
        Directory.CreateDirectory(_folder);
        var temp = path + ".tmp";
        File.Delete(temp);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var writer = new StreamWriter(temp, options))
        {
            writer.Write(content);
        }

        File.Move(temp, path, true);
    }
}
