using System.Collections.Concurrent;
using System.Net;

namespace Rbx.Api.Infrastructure;

public static class PendingJoins
{
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    static readonly ConcurrentDictionary<(long UserId, int Port), (string? Ip, DateTime Expires)> Live = new();

    public static void Add(long userId, int port, string? ip)
    {
        var now = DateTime.UtcNow;
        foreach (var (key, value) in Live) if (value.Expires < now) Live.TryRemove(key, out _);
        Live[(userId, port)] = (ip, now + Lifetime);
    }

    public static bool Take(long userId, int port, string? ip)
    {
        if (!Live.TryGetValue((userId, port), out var found) || found.Expires < DateTime.UtcNow) return false;
        if (IPAddress.TryParse(found.Ip, out var asked) && IPAddress.TryParse(ip, out var connected)
            && asked.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && connected.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !asked.Equals(connected)) return false;
        return Live.TryRemove((userId, port), out _);
    }
}
