using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TorBoxfin.Configuration;

/// <summary>Settings without secrets. The API key lives in its own owner-only file, see KeyStore.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public bool IncludeTorrents { get; set; } = true;

    public bool IncludeUsenet { get; set; } = true;

    public bool IncludeWebDownloads { get; set; } = true;

    /// <summary>Empty means the torboxfin folder in Jellyfin's data folder.</summary>
    public string LibraryRoot { get; set; } = string.Empty;

    /// <summary>Also write a 1:1 tree of all downloads, for Sonarr, Radarr and scripts.</summary>
    public bool WriteFileTree { get; set; }

    public bool DownloadSubtitles { get; set; } = true;

    public int MinVideoSizeMb { get; set; } = 50;

    public int RefreshMinutes { get; set; } = 15;

    /// <summary>Players fetch the film from TorBox themselves instead of through this server.</summary>
    public bool DirectFromTorBox { get; set; }

    /// <summary>Keep the parts a player asks for first on this server.</summary>
    public bool InstantStart { get; set; } = true;

    public int StartCacheGb { get; set; } = 2;

    public bool PreloadNextEpisode { get; set; } = true;

    /// <summary>Language of the settings page: auto, en or de.</summary>
    public string UiLanguage { get; set; } = "auto";

    public bool ReadMediaInfo { get; set; } = true;

    /// <summary>One rule per line: "part of the name = Title (Year)", or "part of the name =" to hide it.</summary>
    public string TitleRules { get; set; } = string.Empty;

    /// <summary>Keep files for some hours when a large part of the library vanishes at once.</summary>
    public bool ProtectRemovals { get; set; } = true;

    /// <summary>Address under which this server reaches itself. Empty: http://127.0.0.1 and Jellyfin's port.</summary>
    public string ServerUrl { get; set; } = string.Empty;
}
