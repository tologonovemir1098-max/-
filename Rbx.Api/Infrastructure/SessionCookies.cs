namespace Rbx.Api.Infrastructure;

public static class SessionCookies
{
    public const string AccountsCookie = "rbx_accounts";
    public const int MaxAccounts = 5;

    static string? Domain(HttpContext ctx)
    {
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var host = ctx.Request.Host.Host;
        var domains = (cfg["Site:Domains"] ?? cfg["Site:Domain"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var d in domains)
            if (host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase)) return "." + d;
        return null;
    }

    public static CookieOptions Options(HttpContext ctx, DateTime? expires) => new()
    {
        Domain = Domain(ctx), HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", Expires = expires,
        Secure = ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue("Cookies:Secure", false),
    };

    static CookieOptions ClientOptions(string domain, DateTime? expires) => new()
    {
        Domain = domain, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", Expires = expires, Secure = true,
    };

    public static void SetActive(HttpContext ctx, string token, DateTime expires, bool desktopRedemption = false)
    {
        ctx.Response.Cookies.Append(SessionService.CookieName, token, Options(ctx, expires));
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (ClientAuthentication.CookieDomain(ctx.Request, cfg, desktopRedemption) is { } domain)
            ctx.Response.Cookies.Append(SessionService.ClientCookieName, token, ClientOptions(domain, expires));
    }

    public static void ClearActive(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(SessionService.CookieName, Options(ctx, null));
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (ClientAuthentication.CookieDomain(ctx.Request, cfg, includeWebsiteHost: true) is { } domain)
            ctx.Response.Cookies.Delete(SessionService.ClientCookieName, ClientOptions(domain, null));
    }

    public static List<string> Remembered(HttpContext ctx) =>
        (ctx.Request.Cookies[AccountsCookie] ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length is > 0 and <= 200).Distinct().Take(MaxAccounts * 2).ToList();

    public static void WriteRemembered(HttpContext ctx, IEnumerable<string> tokens)
    {
        var list = tokens.Distinct().Take(MaxAccounts).ToList();
        if (list.Count == 0) ctx.Response.Cookies.Delete(AccountsCookie, Options(ctx, null));
        else ctx.Response.Cookies.Append(AccountsCookie, string.Join('.', list), Options(ctx, DateTime.UtcNow + SessionService.Lifetime));
    }

    public static async Task SignedIn(HttpContext ctx, SessionService sessions, string token, long userId)
    {
        var previous = ctx.Request.Cookies[SessionService.CookieName];
        var candidates = new List<string> { token };
        if (!string.IsNullOrEmpty(previous) && previous != token) candidates.Add(previous);
        candidates.AddRange(Remembered(ctx));
        var kept = new List<string>(); var users = new HashSet<long> { userId };
        kept.Add(token);
        foreach (var t in candidates.Skip(1).Distinct())
        {
            if (await sessions.LookupAsync(t) is not { } u || !users.Add(u.Id)) continue;
            kept.Add(t);
            if (kept.Count == MaxAccounts) break;
        }
        WriteRemembered(ctx, kept);
    }

    public static async Task StartAsync(HttpContext ctx, SessionService sessions, long userId, bool desktopRedemption = false)
    {
        var (token, s) = await sessions.CreateAsync(userId);
        SetActive(ctx, token, s.ExpiresAt, desktopRedemption);
        await SignedIn(ctx, sessions, token, userId);
        ctx.Response.Headers["x-csrf-token"] = s.Csrf;
    }
}
