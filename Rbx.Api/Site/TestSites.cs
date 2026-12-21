using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rbx.Api.Data;
using Rbx.Api.Infrastructure;
using Yarp.ReverseProxy.Forwarder;

namespace Rbx.Api.Site;

public sealed partial class TestSites : BackgroundService
{
    public sealed record Site(string Name, string Host, int Port, string Secret, DateTime CreatedAt, string CreatedBy,
        DateTime? DownFrom = null, DateTime? DownUntil = null, string? DownReason = null)
    {
        public bool IsDown(DateTime now) => DownFrom is { } from && from <= now && (DownUntil is not { } until || until > now);
        public string Database => "ryzon_ts_" + Name.Replace('-', '_');
    }

    public const string ManageCookie = "rz_admin_site";
    public const string SecretHeader = "X-Ryzon-TestSite-Secret";
    public const string AgentHeader = "X-Ryzon-TestSite-Agent";
    public const string AgentIdHeader = "X-Ryzon-TestSite-AgentId";
    public const string RolesHeader = "X-Ryzon-TestSite-Roles";

    [GeneratedRegex("^[a-z][a-z0-9-]{1,30}[a-z0-9]$")] private static partial Regex ValidName();

    readonly IConfiguration cfg;
    readonly ILogger<TestSites> log;
    readonly object gate = new();
    readonly string root, file;
    readonly ConcurrentDictionary<string, Process> running = new();
    readonly ConcurrentDictionary<string, (DateTime At, int Fails)> starts = new();
    List<Site> sites;

    public TestSites(IConfiguration cfg, ILogger<TestSites> log)
    {
        this.cfg = cfg; this.log = log;
        var uploads = Path.GetFullPath(cfg["Uploads:Dir"] ?? Path.Combine(AppContext.BaseDirectory, "uploads"));
        root = Path.GetFullPath(cfg["TestSites:Root"] ?? Path.Combine(Path.GetDirectoryName(uploads.TrimEnd(Path.DirectorySeparatorChar))!, "test-sites"));
        file = Path.Combine(root, "sites.json");
        try { sites = File.Exists(file) ? JsonSerializer.Deserialize<List<Site>>(File.ReadAllText(file)) ?? [] : []; }
        catch (Exception e) { log.LogWarning(e, "test sites list unreadable"); sites = []; }
    }

    public bool Enabled => string.IsNullOrEmpty(cfg["TestSite:Name"]) && cfg.GetValue("TestSites:Enabled", true);
    public static bool IsTestSite(IConfiguration cfg) => !string.IsNullOrEmpty(cfg["TestSite:Name"]);
    public static bool Current { get; set; }
    public const string PageFlag = "<script>window.RZ_TEST_SITE=1</script>";

    public IReadOnlyList<Site> All { get { lock (gate) return sites.ToList(); } }
    public Site? Find(string? name) { lock (gate) return sites.FirstOrDefault(s => s.Name == name); }
    public Site? ForHost(string host) { lock (gate) return sites.FirstOrDefault(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase)); }
    public bool IsRunning(string name) => running.TryGetValue(name, out var p) && !HasExited(p);
    public string LogFile(string name) => Path.Combine(root, name, "site.log");

    public string MainDomain => new[] { cfg["Site:Domain"], cfg["Site:Domains"] }
        .SelectMany(s => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).FirstOrDefault() ?? "localhost";

    void Save()
    {
        Directory.CreateDirectory(root);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(sites, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, file, overwrite: true);
    }

    public string NormalizeName(string? input, IEnumerable<string> reserved)
    {
        var name = (input ?? "").Trim().ToLowerInvariant();
        var suffix = "." + MainDomain.ToLowerInvariant();
        if (name.EndsWith(suffix)) name = name[..^suffix.Length];
        if (!ValidName().IsMatch(name) || name.Contains("--"))
            throw ApiException.BadRequest(1, "Use 3-32 lowercase letters, digits or dashes, starting with a letter (for example sitetest1).");
        if (reserved.Contains(name) || name is "www" or "admin" or "create" or "setup" or "setup1" or "api" or "cdn" or "static" or "mail")
            throw ApiException.BadRequest(2, $"{name}.{MainDomain} is one of the site's own hosts.");
        return name;
    }

    public async Task<Site> CreateAsync(string name, string by)
    {
        lock (gate) if (sites.Any(s => s.Name == name)) throw ApiException.BadRequest(3, "A test site with this name already exists.");
        var basePort = cfg.GetValue("TestSites:FirstPort", 5600);
        Site site;
        lock (gate)
        {
            var port = Enumerable.Range(basePort, 200).First(p => sites.All(s => s.Port != p));
            site = new Site(name, name + "." + MainDomain, port, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), DateTime.UtcNow, by);
        }
        await using (var conn = new NpgsqlConnection(cfg.GetConnectionString("Default")))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{site.Database}\"", conn);
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (PostgresException e) when (e.SqlState == "42P04") { log.LogWarning("test site {Name}: database {Db} already exists, reusing it", name, site.Database); }
            catch (PostgresException e) when (e.SqlState == "42501") { throw ApiException.BadRequest(4, "The database user can't create databases (it needs CREATEDB)."); }
        }
        Directory.CreateDirectory(Path.Combine(root, name, "uploads"));
        lock (gate) { sites.Add(site); Save(); }
        Start(site);
        return site;
    }

    public async Task DeleteAsync(string name)
    {
        var site = Find(name) ?? throw ApiException.NotFound("No such test site.");
        lock (gate) { sites.RemoveAll(s => s.Name == name); Save(); }
        Stop(name);
        await using (var conn = new NpgsqlConnection(cfg.GetConnectionString("Default")))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{site.Database}\" WITH (FORCE)", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        try { Directory.Delete(Path.Combine(root, name), recursive: true); } catch (Exception e) { log.LogWarning(e, "test site {Name}: files not removed", name); }
    }

    public Site SetDowntime(string name, DateTime? from, DateTime? until, string? reason)
    {
        lock (gate)
        {
            var i = sites.FindIndex(s => s.Name == name);
            if (i < 0) throw ApiException.NotFound("No such test site.");
            sites[i] = sites[i] with { DownFrom = from, DownUntil = from is null ? null : until, DownReason = from is null ? null : reason };
            Save();
            return sites[i];
        }
    }

    public void Restart(string name)
    {
        var site = Find(name) ?? throw ApiException.NotFound("No such test site.");
        Stop(name);
        starts.TryRemove(name, out _);
        renderStarts.TryRemove(name, out _);
        Start(site);
    }

    static bool HasExited(Process p) { try { return p.HasExited; } catch { return true; } }

    void Stop(string name)
    {
        foreach (var list in new[] { running, renderers })
            if (list.TryRemove(name, out var p))
                try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } } catch { }
        KillStale(name);
        KillStale(name, "render.pid", "node");
    }

    void KillStale(string name) => KillStale(name, "site.pid", "dotnet", "Rbx.Api");

    void KillStale(string name, string file, params string[] processNames)
    {
        var pidFile = Path.Combine(root, name, file);
        try
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile), out var pid))
            {
                try { using var old = Process.GetProcessById(pid); if (processNames.Any(n => old.ProcessName.Contains(n, StringComparison.OrdinalIgnoreCase))) { old.Kill(entireProcessTree: true); old.WaitForExit(5000); } }
                catch (ArgumentException) { }
            }
            File.Delete(pidFile);
        }
        catch (Exception e) { log.LogDebug("test site {Name}: stale pid: {Msg}", name, e.Message); }
    }

    void Start(Site site)
    {
        if (IsRunning(site.Name)) return;
        KillStale(site.Name);
        var dir = Path.Combine(root, site.Name);
        Directory.CreateDirectory(Path.Combine(dir, "uploads"));
        var host = Environment.ProcessPath ?? "dotnet";
        var psi = new ProcessStartInfo(host) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(TestSites).Assembly.Location);
        var cs = new NpgsqlConnectionStringBuilder(cfg.GetConnectionString("Default")) { Database = site.Database }.ConnectionString;
        var env = new Dictionary<string, string>
        {
            ["ConnectionStrings__Default"] = cs,
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:" + site.Port,
            ["Database__MigrateOnStartup"] = "true",
            ["Site__Domain"] = site.Host, ["Site__Domains"] = site.Host, ["Site__Aliases"] = "", ["Site__ClientDomain"] = "", ["Site__CreatorDomains"] = "",
            ["Uploads__Dir"] = Path.Combine(dir, "uploads"),
            ["Presence__State"] = Path.Combine(dir, "presence.json"),
            ["Admin__AllowAnyHost"] = "true",
            ["TestSite__Name"] = site.Name, ["TestSite__ProxySecret"] = site.Secret,
            ["TestSites__Enabled"] = "false",
            ["Discord__ClientId"] = "", ["Discord__ClientSecret"] = "", ["Discord__BotToken"] = "", ["DISCORD_BOT_TOKEN"] = "",
            ["Discord__WebhookUrl"] = "", ["Discord__BotApiSecret"] = "", ["Discord__DevLogDms"] = "false",
            ["Render__Url"] = "http://127.0.0.1:" + RenderPort(site), ["Render__CacheDir"] = Path.Combine(dir, "render", "cache"),
            ["Rcc__Backend"] = "Off", ["Rcc__Arbiter"] = "", ["Voice__NativeEnabled"] = "false",
        };
        foreach (var (k, v) in env) psi.Environment[k] = v;
        try
        {
            var p = Process.Start(psi) ?? throw new InvalidOperationException("no process");
            var logPath = LogFile(site.Name);
            var writer = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            writer.WriteLine($"---- {DateTime.UtcNow:u} started on port {site.Port} (pid {p.Id})");
            void Line(object _, DataReceivedEventArgs e) { if (e.Data is null) return; lock (writer) writer.WriteLine(e.Data); }
            p.OutputDataReceived += Line; p.ErrorDataReceived += Line;
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => { lock (writer) { try { writer.WriteLine($"---- {DateTime.UtcNow:u} exited ({p.ExitCode})"); writer.Dispose(); } catch { } } };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            File.WriteAllText(Path.Combine(dir, "site.pid"), p.Id.ToString());
            running[site.Name] = p;
            log.LogInformation("test site {Name} started on port {Port} (pid {Pid})", site.Name, site.Port, p.Id);
        }
        catch (Exception e) { log.LogError(e, "test site {Name} failed to start", site.Name); }
        StartRender(site);
    }


    readonly ConcurrentDictionary<string, Process> renderers = new();
    readonly ConcurrentDictionary<string, DateTime> renderStarts = new();
    int RenderPort(Site site) => site.Port + cfg.GetValue("TestSites:RenderPortOffset", 1000);
    string RenderDir => Path.GetFullPath(cfg["TestSites:RenderDir"] ?? Path.Combine(cfg["Pages:Root"] ?? Path.Combine(AppContext.BaseDirectory, "pages"), "..", "render"));
    bool RenderRunning(string name) => renderers.TryGetValue(name, out var p) && !HasExited(p);

    void StartRender(Site site)
    {
        if (RenderRunning(site.Name)) return;
        if (renderStarts.TryGetValue(site.Name, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(1)) return;
        renderStarts[site.Name] = DateTime.UtcNow;
        var script = Path.Combine(RenderDir, "server.js");
        if (!File.Exists(script)) { log.LogWarning("test site {Name}: no renderer at {Script}", site.Name, script); return; }
        KillStale(site.Name, "render.pid", "node");
        var dir = Path.Combine(root, site.Name, "render");
        Directory.CreateDirectory(Path.Combine(dir, "cache", "local"));
        var psi = new ProcessStartInfo(cfg["TestSites:Node"] ?? "node") { WorkingDirectory = RenderDir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(script);
        foreach (var k in new[] { "RENDER_ASSET_CONTENT_BASE", "RENDER_ASSET_CONTENT_FALLBACK_BASE", "RENDER_ASSET_BOTAUTH" }) psi.Environment.Remove(k);
        psi.Environment["RENDER_PORT"] = RenderPort(site).ToString();
        psi.Environment["RENDER_OUT"] = Path.Combine(dir, "out");
        psi.Environment["RENDER_CACHE"] = Path.Combine(dir, "cache");
        psi.Environment["RENDER_ASSET_BASE"] = "http://127.0.0.1:" + site.Port;
        psi.Environment["RENDER_POOL"] = cfg["TestSites:RenderPool"] ?? "1";
        foreach (var kv in cfg.GetSection("TestSites:RenderEnv").GetChildren()) if (kv.Value is not null) psi.Environment[kv.Key] = kv.Value;
        try
        {
            var p = Process.Start(psi) ?? throw new InvalidOperationException("no process");
            var writer = new StreamWriter(new FileStream(Path.Combine(root, site.Name, "render.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            writer.WriteLine($"---- {DateTime.UtcNow:u} renderer started on port {RenderPort(site)} (pid {p.Id})");
            void Line(object _, DataReceivedEventArgs e) { if (e.Data is null) return; lock (writer) writer.WriteLine(e.Data); }
            p.OutputDataReceived += Line; p.ErrorDataReceived += Line;
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => { lock (writer) { try { writer.WriteLine($"---- {DateTime.UtcNow:u} renderer exited ({p.ExitCode})"); writer.Dispose(); } catch { } } };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            File.WriteAllText(Path.Combine(root, site.Name, "render.pid"), p.Id.ToString());
            renderers[site.Name] = p;
        }
        catch (Exception e) { log.LogError(e, "test site {Name}: renderer failed to start", site.Name); }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!Enabled) return;
        while (!stop.IsCancellationRequested)
        {
            foreach (var site in All)
            {
                if (IsRunning(site.Name)) { if (!RenderRunning(site.Name)) StartRender(site); continue; }
                var now = DateTime.UtcNow;
                var (at, fails) = starts.GetValueOrDefault(site.Name);
                if (now - at < TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, fails)))) continue;
                starts[site.Name] = (now, now - at < TimeSpan.FromMinutes(10) ? fails + 1 : 0);
                running.TryRemove(site.Name, out _);
                Start(site);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var name in running.Keys.ToList()) Stop(name);
        await base.StopAsync(cancellationToken);
    }


    static readonly HttpMessageInvoker Invoker = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5), ActivityHeadersPropagator = null,
    });

    sealed class KeepHost : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancel)
        {
            await base.TransformRequestAsync(ctx, proxyRequest, destinationPrefix, cancel);
            proxyRequest.Headers.Host = ctx.Request.Host.Value;
            foreach (var h in new[] { SecretHeader, AgentHeader, AgentIdHeader, RolesHeader }) proxyRequest.Headers.Remove(h);
        }
    }

    sealed class AsAgent(Site site, string agent, long agentId, string roles) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancel)
        {
            await base.TransformRequestAsync(ctx, proxyRequest, destinationPrefix, cancel);
            proxyRequest.Headers.Host = "127.0.0.1:" + site.Port;
            proxyRequest.Headers.Remove("Cookie");
            proxyRequest.Headers.Remove("x-csrf-token");
            proxyRequest.Headers.Add(SecretHeader, site.Secret);
            proxyRequest.Headers.Add(AgentHeader, agent);
            proxyRequest.Headers.Add(AgentIdHeader, agentId.ToString());
            proxyRequest.Headers.Add(RolesHeader, roles);
        }
        public override async ValueTask<bool> TransformResponseAsync(HttpContext ctx, HttpResponseMessage? proxyResponse, CancellationToken cancel)
        {
            var ok = await base.TransformResponseAsync(ctx, proxyResponse, cancel);
            ctx.Response.Headers.Remove("Set-Cookie");
            return ok;
        }
    }

    static string Page(string title, string body) => $$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{{WebUtility.HtmlEncode(title)}}</title>
<style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#111216;color:#d5d7dd;font:16px/1.5 system-ui,sans-serif}main{max-width:480px;padding:32px;text-align:center}h1{color:#fff;font-size:24px;margin:0 0 8px}</style>
</head><body><main><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{body}}</p></main></body></html>
""";

    public static void UseForwarding(WebApplication app)
    {
        var sites = app.Services.GetRequiredService<TestSites>();
        if (!sites.Enabled) return;
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        var transformer = new KeepHost();
        app.Use(async (ctx, next) =>
        {
            var site = sites.ForHost(ctx.Request.Host.Host);
            if (site is null) { await next(); return; }
            var now = DateTime.UtcNow;
            if (site.IsDown(now) && ctx.Request.Path.StartsWithSegments("/brand"))
            {
                ctx.Request.Host = new HostString(sites.MainDomain);
                await next(); return;
            }
            if (site.IsDown(now))
            {
                ctx.Response.StatusCode = 503;
                ctx.Response.Headers.CacheControl = "no-store";
                if (site.DownUntil is { } until) ctx.Response.Headers.RetryAfter = Math.Max(1, (int)(until - now).TotalSeconds).ToString();
                var when = site.DownUntil is { } u ? $"It's back at <b data-utc=\"{u:o}\">{u:yyyy-MM-dd HH:mm} UTC</b>." : "It's back soon.";
                var reason = string.IsNullOrWhiteSpace(site.DownReason) ? "" : WebUtility.HtmlEncode(site.DownReason) + "<br>";
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(MaintenanceMode.OfflinePage(app.Configuration, reason + when).Replace("</body>",
                    "<script>document.querySelectorAll('[data-utc]').forEach(b=>b.textContent=new Date(b.dataset.utc).toLocaleString())</script></body>"));
                return;
            }
            var error = await forwarder.SendAsync(ctx, "http://127.0.0.1:" + site.Port, Invoker, ForwarderRequestConfig.Empty, transformer);
            if (error != ForwarderError.None && !ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = 502;
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(Page(site.Host + " is starting", "The test site isn't up yet. Try again in a few seconds."));
            }
        });
    }

    static bool StaysOnMain(PathString p) =>
        p.StartsWithSegments("/__admin/api/login") || p.StartsWithSegments("/__admin/api/logout") || p.StartsWithSegments("/__admin/api/me")
        || p.StartsWithSegments("/__admin/api/headshot") || p.StartsWithSegments("/__admin/api/test-sites");

    public static void UseAdminForwarding(WebApplication app)
    {
        var sites = app.Services.GetRequiredService<TestSites>();
        if (!sites.Enabled) return;
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if (!path.StartsWithSegments("/__admin/api") || StaysOnMain(path) || sites.Find(ctx.Request.Cookies[ManageCookie]) is not { } site) { await next(); return; }
            var me = ctx.CurrentUserOrNull();
            var db = ctx.RequestServices.GetRequiredService<AppDb>();
            var agent = me is null ? null : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == me.Id && u.IsAdmin);
            if (agent is null) { await next(); return; }
            var roles = string.Join(',', AdminController.RolesOf(agent));
            var error = await forwarder.SendAsync(ctx, "http://127.0.0.1:" + site.Port, Invoker, ForwarderRequestConfig.Empty, new AsAgent(site, agent.Username, agent.Id, roles));
            if (error != ForwarderError.None && !ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = 502;
                await ctx.Response.WriteAsJsonAsync(ApiErrorEnvelope.One(0, $"{site.Host} isn't running yet. Try again in a few seconds."));
            }
        });
    }
}

public static class TestSiteAdmin
{
    public static async Task<CurrentUser?> ResolveAsync(HttpContext ctx, AppDb db)
    {
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var secret = cfg["TestSite:ProxySecret"];
        if (string.IsNullOrEmpty(secret) || !ctx.Request.Path.StartsWithSegments("/__admin/api")) return null;
        if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)) return null;
        var given = ctx.Request.Headers[TestSites.SecretHeader].ToString();
        if (given.Length == 0 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(secret))) return null;
        var name = ctx.Request.Headers[TestSites.AgentHeader].ToString();
        if (!long.TryParse(ctx.Request.Headers[TestSites.AgentIdHeader], out var agentId) || string.IsNullOrWhiteSpace(name)) return null;
        var roles = ctx.Request.Headers[TestSites.RolesHeader].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Where(AdminController.AllRoles.Contains).ToArray();
        var marker = $"\"toolboxAgentOf\":{agentId}";
        var user = await db.Users.FirstOrDefaultAsync(u => u.Settings != null && u.Settings.Contains(marker));
        var settings = JsonSerializer.Serialize(new Dictionary<string, object> { ["toolboxAgentOf"] = agentId, ["toolboxRoles"] = roles.Length > 0 ? roles : new[] { "admins" } });
        if (user is null)
        {
            var username = name;
            for (var i = 2; await db.Users.AnyAsync(u => u.Username == username); i++) username = (name.Length > 17 ? name[..17] : name) + "_" + i;
            user = new User { Username = username, DisplayName = name, IsAdmin = true, Settings = settings, Birthdate = new DateOnly(2000, 1, 1) };
            user.PasswordHash = ctx.RequestServices.GetRequiredService<IPasswordHasher<User>>().HashPassword(user, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            await StarterAvatar.CreateAsync(db, user.Id);
        }
        else if (!user.IsAdmin || user.Settings != settings) { user.IsAdmin = true; user.Settings = settings; await db.SaveChangesAsync(); }
        return new CurrentUser(user.Id, user.Username, user.DisplayName, user.IsUnder13, "", "");
    }
}

public sealed class TestSiteBoostPlus(IServiceScopeFactory scopes, ILogger<TestSiteBoostPlus> log) : BackgroundService
{
    public static Task GrantAllAsync(AppDb db, CancellationToken ct = default) => db.Database.ExecuteSqlRawAsync("""
        INSERT INTO premium_memberships ("UserId", "Tier", "StartedAt", "CurrentPeriodStart", "ExpiresAt", "RenewalEnabled", "LastStipendPeriodStart", "Source")
        SELECT u."Id", 2000, now(), now(), '2100-01-01', false, now(), 0 FROM users u
        ON CONFLICT ("UserId") DO UPDATE SET "Tier" = 2000, "ExpiresAt" = '2100-01-01', "RenewalEnabled" = false,
            "LastStipendPeriodStart" = premium_memberships."CurrentPeriodStart"
        WHERE premium_memberships."Tier" <> 2000 OR premium_memberships."ExpiresAt" < '2099-01-01'
        """, ct);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { using var scope = scopes.CreateScope(); await GrantAllAsync(scope.ServiceProvider.GetRequiredService<AppDb>(), stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "test site Boost Plus sweep failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { }
        }
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class NotOnTestSiteAttribute : Microsoft.AspNetCore.Mvc.Filters.ActionFilterAttribute
{
    public override void OnActionExecuting(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context)
    {
        if (TestSites.Current) throw ApiException.NotFound("This isn't available on test sites.");
    }
}
