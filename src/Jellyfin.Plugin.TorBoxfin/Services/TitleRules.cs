namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>A correction: names containing <see cref="Match"/> get this title, or are hidden when there is none.</summary>
public sealed record TitleRule(string Match, string? Title, int? Year);

/// <summary>The user's corrections for names that were read wrongly.</summary>
public static class TitleRules
{
    public static IReadOnlyList<TitleRule> Parse(string? text)
    {
        var rules = new List<TitleRule>();
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cut = line.LastIndexOf('=');
            if (line.StartsWith('#') || cut < 0)
            {
                continue;
            }

            var match = Normalize(line[..cut]);
            if (match.Length < 2)
            {
                continue;
            }

            var title = line[(cut + 1)..].Trim();
            int? year = null;
            if (title.Length > 6 && title[^1] == ')' && title[^6] == '(' && int.TryParse(title.AsSpan(title.Length - 5, 4), out var number))
            {
                year = number;
                title = title[..^6].Trim();
            }

            rules.Add(new TitleRule(match, title.Length == 0 ? null : title, year));
        }

        return rules;
    }

    /// <summary>The first rule that fits the download or the file name.</summary>
    public static TitleRule? Find(IReadOnlyList<TitleRule> rules, TorBoxFile file)
    {
        if (rules.Count == 0)
        {
            return null;
        }

        var text = Normalize(file.DownloadName) + "\n" + Normalize(file.Path);
        return rules.FirstOrDefault(r => text.Contains(r.Match, StringComparison.Ordinal));
    }

    // Dots, underscores and spaces are the same thing in release names.
    private static string Normalize(string value)
        => value.Trim().ToLowerInvariant().Replace('.', ' ').Replace('_', ' ');
}
