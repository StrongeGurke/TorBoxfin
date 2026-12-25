using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record EpisodeMarker(int Season, int Episode, int? LastEpisode, int Index);

/// <summary>Reads title, year, episode and quality from release names.</summary>
public static partial class ReleaseName
{
    [GeneratedRegex(@"(?<![a-z0-9])s(\d{1,2})[ ._-]?e(\d{1,3})(?:-?e(\d{1,3}))*(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"(?<![a-z0-9])(\d{1,2})x(\d{2,3})(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CrossEpisode();

    [GeneratedRegex(@"(?<![a-z0-9])(?:s|season[ ._]?|staffel[ ._]?)(\d{1,2})(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonOnly();

    [GeneratedRegex(@"(?<![a-z0-9])(?:e|ep|episode|folge)[ ._]?(\d{1,3})(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeOnly();

    // "[Group] Title - 07 [1080p]"
    [GeneratedRegex(@"^\[[^\]]+\].*? - (\d{1,3})(?:v\d)?(?=\s*(?:\[|\(|$))")]
    private static partial Regex AbsoluteEpisode();

    [GeneratedRegex(@"(?<![a-z0-9])(19\d\d|20\d\d)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Year();

    [GeneratedRegex(@"(?<![a-z0-9])(2160p|1080[pi]|720p|576p|480p|4k|uhd|bluray|blu-ray|bdrip|bd|brrip|web-?dl|webrip|web|hdtv|dvdrip|remux|x26[45]|h\.?26[45]|hevc|avc|av1|german|deutsch|english|multi|dual|dubbed|subbed|dl|ac3d?|eac3|dts|aac|opus|hdr|dv|remastered|extended|uncut|unrated|proper|repack|imax|complete|md|ger|eng)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();

    /// <summary>Tags that are ordinary words too: "A Complete Unknown", "The English Patient".</summary>
    private static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        "complete", "web", "german", "deutsch", "english", "multi", "dual", "dubbed", "subbed", "extended", "uncut", "unrated", "proper", "remastered", "imax",
    };

    /// <summary>These stand between tags but do not start them.</summary>
    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cut", "edition", "version", "directors", "theatrical", "series", "season", "staffel", "serie", "collection",
    };

    private static readonly HashSet<string> Articles = new(StringComparer.OrdinalIgnoreCase) { "the", "a", "an", "der", "die", "das" };

    [GeneratedRegex(@"^(?:\s*(?:\[[^\]]*\]|\([^)]*\)|\{[^}]*\}|www\.[a-z0-9.-]+\.[a-z]{2,}))+[\s._-]*", RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    // "Title 07", "Title - 07 [BD 1080p]": nothing but tags in brackets may follow the number.
    [GeneratedRegex(@"^(?<title>.*?[^\d\s._-])[\s._-]+(?<number>\d{2})(?:v\d)?(?:\s*[\[\(][^\]\)]*[\]\)])*$")]
    private static partial Regex TrailingNumber();

    /// <summary>The part before a bare episode number, if the name ends in one.</summary>
    public static (string Prefix, int Episode)? Numbered(string name)
    {
        var match = TrailingNumber().Match(name);
        return match.Success ? (match.Groups["title"].Value, int.Parse(match.Groups["number"].Value)) : null;
    }

    public static EpisodeMarker? Episode(string fileName, string context)
    {
        var match = SeasonEpisode().Match(fileName);
        if (!match.Success)
        {
            match = CrossEpisode().Match(fileName);
        }

        if (match.Success)
        {
            int? last = match.Groups.Count > 3 && match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : null;
            return new EpisodeMarker(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), last, match.Index);
        }

        var season = SeasonOnly().Match(context);
        var episode = EpisodeOnly().Match(fileName);
        if (season.Success && episode.Success)
        {
            return new EpisodeMarker(int.Parse(season.Groups[1].Value), int.Parse(episode.Groups[1].Value), null, episode.Index);
        }

        var absolute = AbsoluteEpisode().Match(fileName);
        if (absolute.Success)
        {
            return new EpisodeMarker(season.Success ? int.Parse(season.Groups[1].Value) : 1, int.Parse(absolute.Groups[1].Value), null, absolute.Groups[1].Index - 3);
        }

        return null;
    }

    /// <summary>The title and year a name starts with. Title is empty when the name holds none.</summary>
    public static (string Title, int? Year) TitleAndYear(string name)
    {
        var text = Prefix().Replace(name, string.Empty).Replace('_', ' ');
        if (!text.Contains(' ') || text.Count(c => c == '.') > 2)
        {
            text = text.Replace('.', ' ');
        }

        var end = text.Length;
        int? year = null;

        // The last year in the name is the release year: "Blade Runner 2049 2017".
        var years = Year().Matches(text).Where(m => m.Index > 0).ToList();
        if (years.Count > 0)
        {
            year = int.Parse(years[^1].Value);
            end = years[^1].Index;
        }

        // Between a title and its year or season, a word followed by further words is part of the title.
        var certain = year is not null;
        foreach (Regex marker in new[] { SeasonEpisode(), CrossEpisode(), SeasonOnly() })
        {
            var match = marker.Matches(text).FirstOrDefault(m => m.Index > 0);
            if (match is not null && match.Index < end)
            {
                end = match.Index;
                certain = true;
            }
        }

        foreach (Match tag in Tag().Matches(text))
        {
            if (tag.Index >= end)
            {
                break;
            }

            if (tag.Index > 0 && !(Words.Contains(tag.Value) && IsPartOfTitle(text[..tag.Index], text[tag.Index..end], certain)))
            {
                end = tag.Index;
                break;
            }
        }

        var cut = text.IndexOfAny(new[] { '[', '{' });
        if (cut > 0 && cut < end)
        {
            end = cut;
        }

        var title = Spaces().Replace(text[..end], " ").Trim(' ', '-', '(', '[', '.', '+', '|');
        return (title, year);
    }

    private static bool IsPartOfTitle(string before, string rest, bool certain)
        => Articles.Contains(before.Trim(' ', '.', '-'))
            || (certain && rest.Split(new[] { ' ', '.', '-', '(', ')', '[', ']', '+' }, StringSplitOptions.RemoveEmptyEntries).Any(w => !Fillers.Contains(w) && !Tag().IsMatch(w)));

    /// <summary>A short, stable version name such as "1080p BluRay".</summary>
    public static string Quality(string name)
    {
        var parts = new List<string>(3);
        var lower = name.ToLowerInvariant();
        foreach (var resolution in new[] { "2160p", "1080p", "720p", "576p", "480p" })
        {
            if (lower.Contains(resolution, StringComparison.Ordinal))
            {
                parts.Add(resolution);
                break;
            }
        }

        var tokens = lower.Split(new[] { '.', ' ', '_', '-', '[', ']', '(', ')' }, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (tokens.Contains("remux"))
        {
            parts.Add("Remux");
        }
        else if (tokens.Contains("bluray") || tokens.Contains("bdrip"))
        {
            parts.Add("BluRay");
        }
        else if (tokens.Contains("web") || tokens.Contains("webrip") || tokens.Contains("webdl"))
        {
            parts.Add("WEB");
        }
        else if (tokens.Contains("hdtv"))
        {
            parts.Add("HDTV");
        }
        else if (tokens.Contains("cam") || tokens.Contains("telesync"))
        {
            parts.Add("CAM");
        }

        if (tokens.Contains("hdr") || tokens.Contains("dv"))
        {
            parts.Add("HDR");
        }

        return string.Join(' ', parts);
    }
}
