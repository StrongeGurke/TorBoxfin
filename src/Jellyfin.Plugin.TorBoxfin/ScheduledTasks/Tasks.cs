using Jellyfin.Plugin.TorBoxfin.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.TorBoxfin.ScheduledTasks;

public class SyncTask : IScheduledTask
{
    private readonly SyncService _sync;

    public SyncTask(SyncService sync)
    {
        _sync = sync;
    }

    public string Name => "Sync TorBox library";

    public string Key => "TorBoxfinSync";

    public string Description => "Checks TorBox for new and removed files now. The plugin also does this on its own.";

    public string Category => "TorBoxfin";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => await _sync.RunAsync(cancellationToken).ConfigureAwait(false);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
}

public class MediaInfoTask : IScheduledTask
{
    private readonly MediaLibrary _media;

    public MediaInfoTask(MediaLibrary media)
    {
        _media = media;
    }

    public string Name => "Read media info of TorBox files";

    public string Key => "TorBoxfinMediaInfo";

    public string Description => "Reads duration, resolution and tracks of new TorBox entries, so they show quality and can be resumed.";

    public string Category => "TorBoxfin";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            await _media.ReadMediaInfoAsync(plugin.LibraryRoot, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }
}
