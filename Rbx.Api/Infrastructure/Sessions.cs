using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Rbx.Api.Data;

namespace Rbx.Api.Infrastructure;

public record CurrentUser(long Id, string Username, string DisplayName, bool IsUnder13, string Csrf, string TokenHash);


public class SessionService(AppDb db)
{
    public const string CookieName = "rbx_session";
    
    public const string ClientCookieName = ".ROBLOSECURITY";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public async Task<(string Token, Session Session)> CreateAsync(long userId)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var s = new Session { TokenHash = Hash(token), UserId = userId, Csrf = Base64Url(RandomNumberGenerator.GetBytes(16)), ExpiresAt = DateTime.UtcNow + Lifetime };
        db.Sessions.Add(s);
        await db.SaveChangesAsync();
        return (token, s);
    }

    public async Task<CurrentUser?> LookupAsync(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
        var h = Hash(token);
        if (SessionCache.Session(h) is { } known) return known.User;
        var s = await db.Sessions.AsNoTracking().Include(x => x.User).FirstOrDefaultAsync(x => x.TokenHash == h);
        var user = s is null || s.ExpiresAt < DateTime.UtcNow ? null : new CurrentUser(s.User.Id, s.User.Username, s.User.DisplayName, s.User.IsUnder13, s.Csrf, h);
        SessionCache.Remember(h, user, s?.ExpiresAt);
        return user;
    }

    public async Task EndAsync(string tokenHash)
    {
        await db.Sessions.Where(x => x.TokenHash == tokenHash).ExecuteDeleteAsync();
        SessionCache.Clear();
    }

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}





public static class SessionCache
{
    public static readonly TimeSpan For = TimeSpan.FromSeconds(5);
    public sealed record Known(CurrentUser? User);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Known Value, DateTime Until)> Sessions = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (bool Value, DateTime Until)> Moderation = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> Touched = new();

    public static Known? Session(string tokenHash) =>
        Sessions.TryGetValue(tokenHash, out var e) && e.Until > DateTime.UtcNow ? e.Value : null;

    public static void Remember(string tokenHash, CurrentUser? user, DateTime? expires)
    {
        var until = DateTime.UtcNow + For;
        if (expires is { } x && x < until) until = x;
        Trim(Sessions);
        Sessions[tokenHash] = (new Known(user), until);
    }

    public static bool? Moderated(long userId) =>
        Moderation.TryGetValue(userId, out var e) && e.Until > DateTime.UtcNow ? e.Value : null;

    public static bool Moderated(long userId, bool pending)
    {
        Trim(Moderation);
        Moderation[userId] = (pending, DateTime.UtcNow + For);
        return pending;
    }

    public static bool TouchDue(long userId, DateTime cutoff)
    {
        if (Touched.TryGetValue(userId, out var at) && at >= cutoff) return false;
        if (Touched.Count > 50_000) Touched.Clear();
        Touched[userId] = DateTime.UtcNow;
        return true;
    }

    public static void Clear()
    {
        Sessions.Clear();
        Moderation.Clear();
    }

    static void Trim<TKey, TValue>(System.Collections.Concurrent.ConcurrentDictionary<TKey, (TValue Value, DateTime Until)> d) where TKey : notnull
    {
        if (d.Count < 20_000) return;
        var now = DateTime.UtcNow;
        foreach (var kv in d) if (kv.Value.Until <= now) d.TryRemove(kv.Key, out _);
        if (d.Count >= 20_000) d.Clear();
    }
}

public partial class SessionMiddleware(RequestDelegate next)
{
    public const string ItemKey = "rbx.user";

    public async Task InvokeAsync(HttpContext ctx, SessionService sessions, AppDb db, TimeProvider clock)
    {
        if (await Rbx.Api.Site.TestSiteAdmin.ResolveAsync(ctx, db) is { } agent)
        {
            ctx.Items[ItemKey] = agent;
            await next(ctx);
            return;
        }
        var auth = ctx.Request.Headers.Authorization.ToString();
        var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && !ctx.Request.Path.StartsWithSegments("/__admin")
            ? StudioTokens.Session(ctx.RequestServices.GetRequiredService<IConfiguration>(), auth[7..].Trim()) : null;
        var user = bearer is not null ? await sessions.LookupAsync(bearer) : null;
        if (user is null) bearer = null;
        foreach (var token in CookieValues(ctx, SessionService.CookieName)) { if (user is not null) break; user = await sessions.LookupAsync(token); }
        if (!ctx.Request.Path.StartsWithSegments("/__admin"))
            foreach (var token in CookieValues(ctx, SessionService.ClientCookieName)) { if (user is not null) break; user = await sessions.LookupAsync(token); }
        if (user is not null)
        {
            var endpoint = ctx.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<AllowModeratedAccountAttribute>() is null
                && (SessionCache.Moderated(user.Id) ?? SessionCache.Moderated(user.Id,
                    await AccountModeration.Pending(db, user.Id, clock.GetUtcNow().UtcDateTime).AnyAsync(ctx.RequestAborted))))
            {
                ctx.Response.Headers.CacheControl = "no-store";
                var action = endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>();
                if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                    && !ctx.Request.Path.StartsWithSegments("/__admin")
                    && (action?.ControllerName == "Live2026" || ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)))
                {
                    ctx.Response.Redirect("/not-approved");
                    return;
                }

                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(ApiErrorEnvelope.One(3, "The account is restricted."), ctx.RequestAborted);
                return;
            }

            ctx.Items[ItemKey] = user;
            
            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            if (SessionCache.TouchDue(user.Id, cutoff))
                await db.Users.Where(u => u.Id == user.Id && (u.LastOnlineAt == null || u.LastOnlineAt < cutoff))
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastOnlineAt, DateTime.UtcNow));
        }

        var write = !(HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsOptions(ctx.Request.Method));
        
        var exempt = ctx.Request.Path.Equals(new PathString("/_h/apis/platform-chat-api/v1/get-chat-moderation-statuses"), StringComparison.OrdinalIgnoreCase)
            || ctx.Request.Headers.UserAgent.ToString().StartsWith("Roblox/", StringComparison.OrdinalIgnoreCase)
            || ctx.Request.Path.StartsWithSegments("/_h/metrics") || ctx.Request.Path.StartsWithSegments("/_h/assetgame")
            || ctx.Request.Path.StartsWithSegments("/_h/apis/product-experimentation-platform")
            || ctx.Request.Path.StartsWithSegments("/_h/apis/user-profile-api/v1/user/profiles/get-profiles")
            || ctx.Request.Path.Equals(new PathString("/_h/groups/v1/groups/policies"), StringComparison.OrdinalIgnoreCase)
            || ctx.Request.Path.Equals(new PathString("/_h/apis/profile-platform-api/v1/profiles/get"), StringComparison.OrdinalIgnoreCase)
            
            || ctx.Request.Path.StartsWithSegments("/_h/apis/browser-tracker-api/device/initialize")
            || ctx.Request.Path.StartsWithSegments("/_h/apis/experience-signals-ingest")
            || ctx.Request.Path.StartsWithSegments("/_h/ecsv2")
            || ctx.Request.Path.StartsWithSegments("/_h/apis/profile-insights-api/v1/multiProfileInsights") 
            || ctx.Request.Path.StartsWithSegments("/_h/apis/marketplace-widgets/v1/widgets/hydrate")   
            || ctx.Request.Path.StartsWithSegments("/_h/apis/validate-machine")        
            || ctx.Request.Path.StartsWithSegments("/_h/assetdelivery/v1/assets/batch") 
            
            || Rbx.Api.Site.GameServicesController.IsLookup(ctx.Request.Path)
            || ctx.Request.Path.StartsWithSegments("/_h/thumbnails/v1/measurements")
            || ctx.Request.Path.StartsWithSegments("/_h/thumbnails/v1/batch") 
            || ctx.Request.Path.StartsWithSegments("/_h/apis/beacon-api")                                                                  
            || ctx.Request.Path.StartsWithSegments("/_h/apis/account-security-service/v1/metrics")             
            || ctx.Request.Path.StartsWithSegments("/_h/presence")                    
            || ctx.Request.Path.StartsWithSegments("/_h/apis/user-heartbeats-api")
            || ctx.Request.Path.StartsWithSegments("/_h/gamejoin")                    
            || ctx.Request.Path.StartsWithSegments("/_h/avatar/v1/avatar/render");   
        if (write && !exempt && bearer is null && user is not null && !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(ctx.Request.Headers["x-csrf-token"].ToString()), Encoding.UTF8.GetBytes(user.Csrf)))
        {
            ctx.Response.StatusCode = 403;
            ctx.Response.Headers["x-csrf-token"] = user.Csrf;
            await ctx.Response.WriteAsJsonAsync(ApiErrorEnvelope.One(0, "Token Validation Failed"));
            return;
        }
        await next(ctx);
    }
}

public partial class SessionMiddleware
{
    static IEnumerable<string> CookieValues(HttpContext ctx, string name)
    {
        var seen = 0;
        foreach (var header in ctx.Request.Headers.Cookie)
            foreach (var part in (header ?? "").Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0 || !part.AsSpan(0, eq).Trim().SequenceEqual(name)) continue;
                var value = part[(eq + 1)..].Trim();
                if (value.Length == 0) continue;
                if (++seen > 4) yield break;
                yield return Uri.UnescapeDataString(value);
            }
    }
}

public static class HttpContextUserExtensions
{
    public static CurrentUser? CurrentUserOrNull(this HttpContext ctx) => ctx.Items[SessionMiddleware.ItemKey] as CurrentUser;
    public static CurrentUser RequireUser(this HttpContext ctx) => ctx.CurrentUserOrNull() ?? throw ApiException.Unauthorized();
}


public class LoginLimiter
{
    readonly Dictionary<string, (int N, DateTime Start)> _m = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();
    public int Max { get; init; } = 5;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(1);

    public bool Blocked(string key) { lock (_lock) return _m.TryGetValue(key, out var e) && e.N >= Max && DateTime.UtcNow - e.Start < Window; }
    public void Fail(string key)
    {
        lock (_lock)
            _m[key] = _m.TryGetValue(key, out var e) && DateTime.UtcNow - e.Start < Window ? (e.N + 1, e.Start) : (1, DateTime.UtcNow);
    }
    public void Reset(string key) { lock (_lock) _m.Remove(key); }
}
