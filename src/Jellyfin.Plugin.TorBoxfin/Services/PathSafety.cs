using System.Text;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public static class PathSafety
{
    private static readonly char[] InvalidNameChars = BuildInvalidNameChars();

    public static string? SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c == '/' || c == '\\' || char.IsControl(c) || Array.IndexOf(InvalidNameChars, c) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(c);
            }
        }

        var result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0 || result == "." || result == "..")
        {
            return null;
        }

        if (result.Length > 200)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 20)
            {
                ext = string.Empty;
            }

            result = result.Substring(0, 200 - ext.Length) + ext;
        }

        return result;
    }

    public static bool IsUnder(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
    }

    private static char[] BuildInvalidNameChars()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (var c in "<>:\"|?*")
        {
            set.Add(c);
        }

        return set.ToArray();
    }
}
