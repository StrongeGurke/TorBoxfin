using Jellyfin.Plugin.TorBoxfin.Api;
using Jellyfin.Plugin.TorBoxfin.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TorBoxfin;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<KeyStore>();
        serviceCollection.AddSingleton<TorBoxClient>();
        serviceCollection.AddSingleton<StreamLinks>();
        serviceCollection.AddSingleton<ReplacedFiles>();
        serviceCollection.AddSingleton<StartCache>();
        serviceCollection.AddSingleton<LiveStreams>();
        serviceCollection.AddSingleton<Relay>();
        serviceCollection.AddSingleton<SeekIndexService>();
        serviceCollection.AddSingleton<SyncService>();
        serviceCollection.AddSingleton<MediaLibrary>();
        serviceCollection.AddSingleton<LibrarySetup>();
        serviceCollection.AddSingleton<MountSwitcher>();
        serviceCollection.AddSingleton<BackgroundSync>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<BackgroundSync>());
        serviceCollection.AddSingleton<PrefetchService>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<PrefetchService>());
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<PlaybackInfoFilter>();
            options.Filters.Add<DirectStreamFilter>();
            options.Filters.Add<BrowseFilter>();
        });
    }
}
