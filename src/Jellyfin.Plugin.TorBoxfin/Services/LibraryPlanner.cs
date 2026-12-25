namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>A file to have in the library folder: a .strm for a video, a real copy for a subtitle.</summary>
public sealed record PlannedFile(string Path, TorBoxFile Source, bool Subtitle);

public sealed record LibraryPlan(IReadOnlyList<PlannedFile> Files, int Movies, int Episodes, int HiddenDuplicates);

/// <summary>Turns the flat TorBox file list into a tidy Jellyfin layout. Pure, no input or output.</summary>
public static class LibraryPlanner
{
    public const string MoviesFolder = "Movies";
    public const string ShowsFolder = "Shows";
    public const string FilesFolder = "Files";

    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg",
    };

    private static readonly HashSet<string> Subtitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup",
    };

    private static readonly HashSet<string> ExtraFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sample", "samples", "extras", "featurettes", "proof", "trailers", "bonus",
    };

    public static bool IsVideo(string name) => Videos.Contains(Path.GetExtension(name));

    public static bool IsSubtitle(string name) => Subtitles.Contains(Path.GetExtension(name));

    public static LibraryPlan Build(IEnumerable<TorBoxFile> files, long minVideoBytes, bool subtitles, bool fileTree, IReadOnlyList<TitleRule>? rules = null)
    {
        var all = files.OrderBy(f => f.Kind).ThenBy(f => f.DownloadId).ThenBy(f => f.FileId).ToList();
        var videos = all.Where(f => IsVideo(f.Name) && f.Size >= minVideoBytes && !IsExtra(f)).ToList();
        var planned = new List<PlannedFile>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new Dictionary<TorBoxFile, string>();
        var movies = new List<(TorBoxFile File, string Title, int? Year)>();
        var episodes = new List<(TorBoxFile File, string Title, int? Year, EpisodeMarker Marker)>();

        var movieFilesPerDownload = new Dictionary<(DownloadKind, long), int>();
        var numbered = NumberedSeries(videos);
        var movieFiles = new List<TorBoxFile>();
        rules ??= Array.Empty<TitleRule>();
        foreach (var file in videos)
        {
            var rule = TitleRules.Find(rules, file);
            if (rule is { Title: null })
            {
                // Hidden from the libraries; the file tree still mirrors TorBox.
                continue;
            }

            var name = Path.GetFileNameWithoutExtension(file.Name);
            var marker = ReleaseName.Episode(name, file.Path) ?? numbered.GetValueOrDefault(file);
            if (marker is null)
            {
                var key = (file.Kind, file.DownloadId);
                movieFilesPerDownload[key] = movieFilesPerDownload.GetValueOrDefault(key) + 1;
                movieFiles.Add(file);
                continue;
            }

            var fromDownload = ReleaseName.TitleAndYear(file.DownloadName);
            var fromFile = marker.Index > 0 ? ReleaseName.TitleAndYear(name[..marker.Index]) : (Title: string.Empty, Year: (int?)null);

            // The download name is usually the clean one; scene file names are often abbreviated.
            var title = fromDownload.Title.Length > 1 ? fromDownload.Title : fromFile.Title;
            var year = fromDownload.Year ?? fromFile.Year;
            if (rule?.Title is { } fixedTitle)
            {
                (title, year) = (fixedTitle, rule.Year);
            }

            if (title.Length > 0)
            {
                episodes.Add((file, title, year, marker));
            }
        }

        foreach (var file in movieFiles)
        {
            var fromFile = ReleaseName.TitleAndYear(Path.GetFileNameWithoutExtension(file.Name));
            var fromDownload = ReleaseName.TitleAndYear(file.DownloadName);
            var single = movieFilesPerDownload[(file.Kind, file.DownloadId)] == 1;
            var best = single && fromDownload.Title.Length > 0 && (fromDownload.Year is not null || fromFile.Year is null) ? fromDownload : fromFile;
            if (best.Title.Length == 0)
            {
                best = (Path.GetFileNameWithoutExtension(file.Name), best.Year);
            }

            if (TitleRules.Find(rules, file) is { Title: { } fixedTitle } rule)
            {
                best = (fixedTitle, rule.Year);
            }

            movies.Add((file, best.Title, best.Year));
        }

        foreach (var group in movies.GroupBy(m => Fold(m.Title)))
        {
            var years = group.Where(m => m.Year is not null).Select(m => m.Year!.Value).Distinct().ToList();
            foreach (var (file, _, year) in group)
            {
                var folder = Folder(group.First().Title, year ?? (years.Count == 1 ? years[0] : null));
                if (folder is null)
                {
                    continue;
                }

                var label = ReleaseName.Quality(file.DownloadName + " " + file.Name);
                var stem = label.Length == 0 ? folder : folder + " - " + label;
                var target = Unique(taken, $"{MoviesFolder}/{folder}/{stem}", ".strm");
                targets[file] = target;
                planned.Add(new PlannedFile(target, file, false));
            }
        }

        var hidden = 0;
        var episodeCount = 0;
        foreach (var show in episodes.GroupBy(e => Fold(e.Title)))
        {
            var folder = Folder(show.First().Title, show.Select(e => e.Year).FirstOrDefault(y => y is not null));
            if (folder is null)
            {
                continue;
            }

            foreach (var same in show.GroupBy(e => (e.Marker.Season, e.Marker.Episode)))
            {
                // One entry per episode: the largest file. A stable name keeps the watch history across upgrades.
                var (file, _, _, marker) = same.OrderByDescending(e => e.File.Size).First();
                hidden += same.Count() - 1;
                var number = $"S{marker.Season:00}E{marker.Episode:00}" + (marker.LastEpisode is { } last ? $"-E{last:00}" : string.Empty);
                var target = Unique(taken, $"{ShowsFolder}/{folder}/Season {marker.Season:00}/{PathSafety.SanitizeName(show.First().Title)} {number}", ".strm");
                targets[file] = target;
                planned.Add(new PlannedFile(target, file, false));
                episodeCount++;
            }
        }

        var movieCount = planned.Count - episodeCount;
        if (subtitles)
        {
            AddSubtitles(all, targets, planned, taken);
        }

        if (fileTree)
        {
            AddTree(all, videos, subtitles, planned, taken);
        }

        return new LibraryPlan(planned, movieCount, episodeCount, hidden);
    }

    /// <summary>"Title 01" to "Title 13" in one download are episodes, although no name says so.</summary>
    private static Dictionary<TorBoxFile, EpisodeMarker> NumberedSeries(List<TorBoxFile> videos)
    {
        var result = new Dictionary<TorBoxFile, EpisodeMarker>();
        var candidates = videos
            .Where(v => ReleaseName.Episode(Path.GetFileNameWithoutExtension(v.Name), v.Path) is null)
            .Select(v => (File: v, Number: ReleaseName.Numbered(Path.GetFileNameWithoutExtension(v.Name))))
            .Where(c => c.Number is not null)
            .GroupBy(c => (c.File.Kind, c.File.DownloadId, Prefix: Fold(c.Number!.Value.Prefix)));
        foreach (var group in candidates)
        {
            // Film series are numbered too, but their names carry years or further words after the number.
            var numbers = group.Select(c => c.Number!.Value.Episode).Order().ToList();
            if (numbers.Count < 4 || numbers.Distinct().Count() != numbers.Count || numbers[0] > 1 || numbers[^1] - numbers[0] != numbers.Count - 1)
            {
                continue;
            }

            foreach (var (file, number) in group)
            {
                result[file] = new EpisodeMarker(1, number!.Value.Episode, null, number.Value.Prefix.Length);
            }
        }

        return result;
    }

    /// <summary>The same folders TorBox's WebDAV shows, with .strm files in place of the videos.</summary>
    private static void AddTree(List<TorBoxFile> all, List<TorBoxFile> videos, bool subtitles, List<PlannedFile> planned, HashSet<string> taken)
    {
        var wanted = videos.ToHashSet();
        foreach (var file in all)
        {
            var video = wanted.Contains(file);
            if (!video && !(subtitles && IsSubtitle(file.Name)))
            {
                continue;
            }

            // The folder inside a download can have another name than the download. Sonarr and Radarr look for the folder.
            var relative = file.Path.Contains('/') ? file.Path : file.DownloadName + "/" + file.Path;
            var parts = relative.Split('/').Select(PathSafety.SanitizeName).ToList();
            if (parts.Any(p => p is null))
            {
                continue;
            }

            var path = FilesFolder + "/" + string.Join('/', parts);
            var extension = video ? ".strm" : Path.GetExtension(path);
            planned.Add(new PlannedFile(Unique(taken, path[..^Path.GetExtension(path).Length], extension), file, !video));
        }
    }

    private static void AddSubtitles(List<TorBoxFile> all, Dictionary<TorBoxFile, string> targets, List<PlannedFile> planned, HashSet<string> taken)
    {
        var byDownload = targets.Keys.GroupBy(f => (f.Kind, f.DownloadId)).ToDictionary(g => g.Key, g => g.ToList());

        // The .idx and .sub of a pair must keep the same name.
        var stems = new Dictionary<(DownloadKind, long, string), string>();
        foreach (var sub in all.Where(f => IsSubtitle(f.Name) && f.Size < 50 * 1024 * 1024))
        {
            if (!byDownload.TryGetValue((sub.Kind, sub.DownloadId), out var candidates))
            {
                continue;
            }

            var name = Path.GetFileNameWithoutExtension(sub.Name);
            var video = candidates
                .Where(v => name.StartsWith(Path.GetFileNameWithoutExtension(v.Name), StringComparison.OrdinalIgnoreCase))
                .MaxBy(v => v.Name.Length);
            var marker = video is null ? ReleaseName.Episode(sub.Path.Replace('/', ' '), sub.Path) : null;
            if (marker is not null)
            {
                video = candidates.FirstOrDefault(v => MarkerOf(v) is { } other
                    && other.Season == marker.Season && marker.Episode >= other.Episode && marker.Episode <= (other.LastEpisode ?? other.Episode));
            }

            // A subtitle of another episode does not belong to the only video that is shown.
            if (video is null && candidates.Count == 1 && (marker is null || MarkerOf(candidates[0]) is null))
            {
                video = candidates[0];
            }

            if (video is null)
            {
                continue;
            }

            var target = targets[video][..^".strm".Length];
            var key = (sub.Kind, sub.DownloadId, sub.Path[..^Path.GetExtension(sub.Path).Length]);
            var extension = Path.GetExtension(sub.Name).ToLowerInvariant();
            if (!stems.TryGetValue(key, out var stem))
            {
                stem = target + Language(name);
                for (var i = 2; taken.Contains(stem + extension); i++)
                {
                    stem = target + Language(name) + "." + i;
                }

                stems[key] = stem;
            }

            if (taken.Add(stem + extension))
            {
                planned.Add(new PlannedFile(stem + extension, sub, true));
            }
        }
    }

    private static EpisodeMarker? MarkerOf(TorBoxFile video) => ReleaseName.Episode(Path.GetFileNameWithoutExtension(video.Name), video.Path);

    private static string Language(string name)
    {
        var tokens = name.ToLowerInvariant().Split(new[] { '.', ' ', '_', '-', '[', ']', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        var suffix = string.Empty;

        // Only the end of a name says the language; earlier words describe the film's audio.
        foreach (var token in tokens.TakeLast(3))
        {
            var code = token switch
            {
                "de" or "ger" or "deu" or "german" or "deutsch" => "de",
                "en" or "eng" or "english" => "en",
                "fr" or "fre" or "fra" or "french" => "fr",
                "es" or "spa" or "spanish" => "es",
                "it" or "ita" or "italian" => "it",
                _ => null,
            };
            if (code is not null)
            {
                suffix = "." + code;
            }
        }

        if (tokens.TakeLast(3).Contains("forced"))
        {
            suffix += ".forced";
        }

        return suffix;
    }

    private static bool IsExtra(TorBoxFile file)
    {
        var parts = file.Path.Split('/');
        var name = Path.GetFileNameWithoutExtension(file.Name);
        return parts.SkipLast(1).Skip(1).Any(ExtraFolders.Contains)
            || name.EndsWith("-sample", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)
            || name.Equals("sample", StringComparison.OrdinalIgnoreCase);
    }

    private static string Fold(string title)
        => new(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string? Folder(string title, int? year)
        => PathSafety.SanitizeName(year is null ? title : $"{title} ({year})");

    private static string Unique(HashSet<string> taken, string stem, string extension)
    {
        var path = stem + extension;
        for (var i = 2; !taken.Add(path); i++)
        {
            path = $"{stem} {i}{extension}";
        }

        return path;
    }
}
