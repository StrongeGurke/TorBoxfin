namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>A broken or partial answer from TorBox must not empty the library in one go.</summary>
public static class RemovalGuard
{
    public const int Minimum = 20;
    public const double Share = 0.3;

    public static readonly TimeSpan Wait = TimeSpan.FromHours(6);

    /// <summary>True when so much is missing that it should be confirmed by time first.</summary>
    public static bool IsLarge(int obsolete, int known) => obsolete > Minimum && obsolete > known * Share;
}
