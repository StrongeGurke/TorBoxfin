using System.Text;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public static class PathSafety
{
    /// <summary>File systems allow 255 bytes, not characters, and endings are still added to a name.</summary>
    private const int MaxNameBytes = 200;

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

        if (Encoding.UTF8.GetByteCount(result) > MaxNameBytes)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 20)
            {
                ext = string.Empty;
            }

            result = Shorten(result, MaxNameBytes - Encoding.UTF8.GetByteCount(ext)).TrimEnd('.', ' ') + ext;
        }

        return result;
    }

    /// <summary>The longest beginning that fits, without cutting a character in half.</summary>
    private static string Shorten(string text, int bytes)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes -= rune.Utf8SequenceLength;
            if (bytes < 0)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }

        return text[..length];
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
