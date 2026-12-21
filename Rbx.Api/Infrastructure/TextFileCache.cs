using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace Rbx.Api.Infrastructure;

public static class TextFileCache
{
    sealed record Entry(DateTime Stamp, long Length, byte[] Body, string ETag);

    static readonly ConcurrentDictionary<string, Entry> Entries = new();
    static long total;
    const long Cap = 256L << 20;

    public static (byte[] Body, string ETag) Get(string path, string variant, Func<string, string> rewrite)
    {
        var info = new FileInfo(path);
        var key = variant + "|" + path;
        if (Entries.TryGetValue(key, out var e) && e.Stamp == info.LastWriteTimeUtc && e.Length == info.Length) return (e.Body, e.ETag);
        var body = Encoding.UTF8.GetBytes(rewrite(File.ReadAllText(path)));
        var entry = new Entry(info.LastWriteTimeUtc, info.Length, body, ETagOf(body));
        if (e is not null && Entries.TryUpdate(key, entry, e)) Interlocked.Add(ref total, body.Length - e.Body.Length);
        else if (e is null && Interlocked.Read(ref total) + body.Length <= Cap && Entries.TryAdd(key, entry)) Interlocked.Add(ref total, body.Length);
        return (entry.Body, entry.ETag);
    }

    public static string ETagOf(byte[] body) => "\"" + Convert.ToHexString(SHA256.HashData(body))[..32] + "\"";

    public static IActionResult Send(ControllerBase c, byte[] body, string etag, string type, bool pinned)
    {
        var headers = c.Response.Headers;
        headers.ETag = etag;
        headers.CacheControl = pinned ? "public, max-age=31536000, immutable" : "no-cache";
        if (c.Request.Headers.IfNoneMatch.ToString().Split(',').Any(t => t.Trim() == etag)) return c.StatusCode(StatusCodes.Status304NotModified);
        return c.File(body, type);
    }
}
