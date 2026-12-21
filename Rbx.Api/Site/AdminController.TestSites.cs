using Microsoft.AspNetCore.Mvc;
using Rbx.Api.Infrastructure;

namespace Rbx.Api.Site;

public partial class AdminController
{
    public record TestSiteCreate(string? Name);
    public record TestSiteManage(string? Name);
    public record TestSiteDowntime(DateTime? From, DateTime? Until, string? Reason);

    TestSites Sites => HttpContext.RequestServices.GetRequiredService<TestSites>();

    Task<Data.User> SiteAdmin()
    {
        if (!Sites.Enabled) throw ApiException.NotFound("Test sites are managed from the main site.");
        return Admin("test-sites");
    }

    object Describe(TestSites.Site s)
    {
        var now = DateTime.UtcNow;
        var https = cfg.GetValue("Cookies:Secure", false) || Request.IsHttps;
        return new
        {
            s.Name, s.Host, url = (https ? "https://" : "http://") + s.Host, s.Port, s.CreatedAt, s.CreatedBy, s.DownFrom, s.DownUntil, s.DownReason,
            status = s.IsDown(now) ? "down" : s.DownFrom > now ? "scheduled" : Sites.IsRunning(s.Name) ? "running" : "starting",
            database = s.Database,
        };
    }

    [HttpGet("/__admin/api/test-sites")]
    public async Task<object> TestSitesList()
    {
        await SiteAdmin();
        var managing = Sites.Find(Request.Cookies[TestSites.ManageCookie])?.Name;
        return new { managing, domain = cfg["Site:Domain"], sites = Sites.All.OrderBy(s => s.CreatedAt).Select(Describe) };
    }

    [HttpPost("/__admin/api/test-sites")]
    public async Task<object> TestSiteCreateAction(TestSiteCreate req, [FromServices] EndpointDataSource endpoints)
    {
        var u = await SiteAdmin();
        var reserved = endpoints.Endpoints.OfType<RouteEndpoint>().Select(e => (e.RoutePattern.RawText ?? "").TrimStart('/'))
            .Where(t => t.StartsWith("_h/", StringComparison.Ordinal)).Select(t => t[3..].Split('/')[0].ToLowerInvariant())
            .Where(x => x.Length > 0 && !x.Contains('{')).ToHashSet();
        var name = Sites.NormalizeName(req.Name, reserved);
        var site = await Sites.CreateAsync(name, u.Username);
        await Audit(u.Id, "test-site-create", "TestSite", 0, site.Host);
        return Describe(site);
    }

    [HttpPost("/__admin/api/test-sites/manage")]
    public async Task<object> TestSiteManageAction(TestSiteManage req)
    {
        await SiteAdmin();
        var opts = new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", Secure = cfg.GetValue("Cookies:Secure", false) };
        if (string.IsNullOrEmpty(req.Name)) { Response.Cookies.Delete(TestSites.ManageCookie, opts); return new { managing = (string?)null }; }
        var site = Sites.Find(req.Name) ?? throw ApiException.NotFound("No such test site.");
        Response.Cookies.Append(TestSites.ManageCookie, site.Name, opts);
        return new { managing = site.Name, host = site.Host };
    }

    [HttpPost("/__admin/api/test-sites/{name}/downtime")]
    public async Task<object> TestSiteDowntimeAction(string name, TestSiteDowntime req)
    {
        var u = await SiteAdmin();
        var from = (req.From ?? DateTime.UtcNow).ToUniversalTime();
        var until = req.Until?.ToUniversalTime();
        if (until is { } t && t <= from) throw ApiException.BadRequest(1, "The end must be after the start.");
        var reason = req.Reason?.Trim();
        if (reason?.Length > 300) throw ApiException.BadRequest(2, "The reason is too long.");
        var site = Sites.SetDowntime(name, from, until, string.IsNullOrEmpty(reason) ? null : reason);
        await Audit(u.Id, "test-site-downtime", "TestSite", 0, $"{site.Host} {from:u} - {(until is { } x ? x.ToString("u") : "until brought up")}");
        return Describe(site);
    }

    [HttpPost("/__admin/api/test-sites/{name}/up")]
    public async Task<object> TestSiteUpAction(string name)
    {
        var u = await SiteAdmin();
        var site = Sites.SetDowntime(name, null, null, null);
        await Audit(u.Id, "test-site-up", "TestSite", 0, site.Host);
        return Describe(site);
    }

    [HttpPost("/__admin/api/test-sites/{name}/restart")]
    public async Task<object> TestSiteRestartAction(string name)
    {
        var u = await SiteAdmin();
        Sites.Restart(name);
        await Audit(u.Id, "test-site-restart", "TestSite", 0, name);
        return Describe(Sites.Find(name)!);
    }

    [HttpDelete("/__admin/api/test-sites/{name}")]
    public async Task<object> TestSiteDeleteAction(string name)
    {
        var u = await SiteAdmin();
        var host = Sites.Find(name)?.Host ?? throw ApiException.NotFound("No such test site.");
        await Sites.DeleteAsync(name);
        if (Request.Cookies[TestSites.ManageCookie] == name) Response.Cookies.Delete(TestSites.ManageCookie, new CookieOptions { Path = "/" });
        await Audit(u.Id, "test-site-delete", "TestSite", 0, host);
        return new { deleted = name };
    }

    [HttpGet("/__admin/api/test-sites/{name}/log")]
    public async Task<object> TestSiteLog(string name)
    {
        await SiteAdmin();
        if (Sites.Find(name) is null) throw ApiException.NotFound("No such test site.");
        var file = Sites.LogFile(name);
        if (!System.IO.File.Exists(file)) return new { lines = Array.Empty<string>() };
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > 64 * 1024) fs.Seek(-64 * 1024, SeekOrigin.End);
        using var r = new StreamReader(fs);
        var lines = (await r.ReadToEndAsync()).Split('\n');
        return new { lines = lines.TakeLast(200) };
    }
}
