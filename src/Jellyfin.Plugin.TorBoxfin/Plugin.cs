using Jellyfin.Plugin.TorBoxfin.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TorBoxfin;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginId = new("7d3f6c2a-5b19-4e8e-9a43-1c0e2f9b8d51");

    private readonly IApplicationPaths _paths;

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        _paths = applicationPaths;
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "TorBoxfin";

    public override Guid Id => PluginId;

    public override string Description => "Streams your TorBox library natively in Jellyfin.";

    public string DefaultLibraryRoot => Path.Combine(_paths.DataPath, "torboxfin");

    public string LibraryRoot
    {
        get
        {
            var configured = Configuration.LibraryRoot?.Trim();
            return string.IsNullOrEmpty(configured) || !Path.IsPathRooted(configured) ? DefaultLibraryRoot : Path.TrimEndingDirectorySeparator(configured);
        }
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "TorBoxfin",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "bolt",
            DisplayName = "TorBoxfin",
        };
    }
}
