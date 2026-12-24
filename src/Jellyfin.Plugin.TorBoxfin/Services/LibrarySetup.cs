using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record LibraryInfo(string Name, string Type, IReadOnlyList<string> Folders);

/// <summary>Adds the TorBox folders to Jellyfin libraries with options that suit cloud files.</summary>
public sealed class LibrarySetup
{
    private readonly ILibraryManager _libraryManager;

    public LibrarySetup(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public List<LibraryInfo> Libraries()
        => _libraryManager.GetVirtualFolders()
            .Select(f => new LibraryInfo(f.Name, f.CollectionType?.ToString() ?? "mixed", f.Locations))
            .ToList();

    /// <summary>Adds a folder to the library of this name, creating the library if there is none.</summary>
    public async Task AddAsync(string library, string type, string folder)
    {
        Directory.CreateDirectory(folder);
        var existing = _libraryManager.GetVirtualFolders().FirstOrDefault(f => string.Equals(f.Name, library, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            CollectionTypeOptions? kind = type switch
            {
                "movies" => CollectionTypeOptions.movies,
                "tvshows" => CollectionTypeOptions.tvshows,
                "music" => CollectionTypeOptions.music,
                _ => null,
            };
            var options = new LibraryOptions { PathInfos = new[] { new MediaPathInfo { Path = folder } } };
            CloudFriendly(options);
            await _libraryManager.AddVirtualFolder(library, kind, options, false).ConfigureAwait(false);
            return;
        }

        if (!existing.Locations.Contains(folder, StringComparer.Ordinal))
        {
            _libraryManager.AddMediaPath(existing.Name, new MediaPathInfo { Path = folder });
        }

        // Preview images and chapter images would read every film completely.
        if (_libraryManager.GetItemById(Guid.Parse(existing.ItemId)) is CollectionFolder collection)
        {
            var options = _libraryManager.GetLibraryOptions(collection);
            CloudFriendly(options);
            collection.UpdateLibraryOptions(options);
        }
    }

    private static void CloudFriendly(LibraryOptions options)
    {
        options.EnableTrickplayImageExtraction = false;
        options.ExtractTrickplayImagesDuringLibraryScan = false;
        options.EnableChapterImageExtraction = false;
        options.ExtractChapterImagesDuringLibraryScan = false;
    }
}
