namespace Rbx.Api.Infrastructure;

public static class SafeFiles
{
    public static string? Under(string root, string? relative)
    {
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) return null;
        if (relative.IndexOfAny(['\\', ':', '\0']) >= 0) return null;
        foreach (var seg in relative.Split('/'))
            if (seg is "" or "." or "..") return null;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(top, StringComparison.Ordinal) ? full : null;
    }
}
