namespace Rbx.Api.Infrastructure;

public static class SafeRedirect
{
    public static string? Local(string? url)
    {
        if (string.IsNullOrEmpty(url) || url[0] != '/') return null;
        foreach (var c in url) if (c <= ' ' || c == '\\' || c == '\x7f') return null;
        return url.Length > 1 && url[1] == '/' ? null : url;
    }
}
