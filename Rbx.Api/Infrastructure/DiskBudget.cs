using System.Collections.Concurrent;

namespace Rbx.Api.Infrastructure;

public static class DiskBudget
{
    static readonly ConcurrentDictionary<string, long[]> Used = new();

    public static long Cap(IConfiguration cfg, string name, long defaultMb) => (cfg.GetValue<long?>($"Caches:{name}MaxMB") ?? defaultMb) * 1024 * 1024;

    public static bool TryReserve(string dir, long bytes, long cap)
    {
        var cell = Used.GetOrAdd(Path.GetFullPath(dir), Measure);
        if (Interlocked.Add(ref cell[0], bytes) <= cap) return true;
        Interlocked.Add(ref cell[0], -bytes);
        return false;
    }

    static long[] Measure(string dir)
    {
        long total = 0;
        try
        {
            if (Directory.Exists(dir))
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                    try { total += f.Length; } catch (IOException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return [total];
    }
}
