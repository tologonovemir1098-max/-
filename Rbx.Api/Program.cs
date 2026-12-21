using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Rbx.Api.Controllers;
using Rbx.Api.Data;
using Rbx.Api.Infrastructure;
using Rbx.Api.Notifications;
using Rbx.Api.Premium;

var builder = WebApplication.CreateBuilder(args);

var cs = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings__Default is not set (see .env.example).");
builder.Services.AddDbContext<AppDb>(o => o.UseNpgsql(cs));
builder.Services.AddScoped<SessionService>();
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddSingleton<LoginLimiter>();
builder.Services.AddSingleton<CreatorStore>();
builder.Services.AddSingleton<DataStoreFiles>();
builder.Services.AddScoped<CreatorScope>();
builder.Services.AddSingleton<GameJobs>();
builder.Services.AddHostedService(s => s.GetRequiredService<GameJobs>());
builder.Services.AddSingleton<Rbx.Api.Site.GroupImageStore>();
builder.Services.AddSingleton<Rbx.Api.Site.GameMediaStore>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<GroupOptions>(builder.Configuration.GetSection("Groups"));
builder.Services.Configure<EconomyOptions>(builder.Configuration.GetSection("Economy"));
Rbx.Api.Economy.PendingRobux.Hold = TimeSpan.FromMinutes(builder.Configuration.GetValue("Economy:PendingMinutes", 3.0));
builder.Services.AddHostedService<Rbx.Api.Economy.PendingRobuxWorker>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<PremiumService>();
if (builder.Configuration.GetValue("Premium:RenewalWorkerEnabled", true)) builder.Services.AddHostedService<PremiumRenewalWorker>();
builder.Services.AddHttpClient("cdn");
builder.Services.AddHttpClient("render");
builder.Services.AddHttpClient("assetdelivery").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
});
builder.Services.AddHttpClient("assetdelivery-fallback").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
});
builder.Services.AddSingleton<Rbx.Api.Site.RobloxAssetFetch>();
builder.Services.AddSingleton<Rbx.Api.Site.DiscordDm>();
builder.Services.AddHttpClient<Turnstile>();
builder.Services.AddSingleton<Rbx.Api.Site.AvatarRender>();
builder.Services.AddSingleton<Rbx.Api.Site.PlatformConfig>();
builder.Services.AddSingleton<Rbx.Api.Site.SiteShell>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<Rbx.Api.Realtime.RealtimePublisher>();
builder.Services.AddSingleton<Rbx.Api.Infrastructure.PresenceService>();
builder.Services.AddHostedService<Rbx.Api.Realtime.PresenceBroadcaster>();
builder.Services.AddControllers(o => o.Filters.Add<ApiExceptionFilter>())
    .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = ValidationResponse.Factory);

builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
    o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/x-protobuf", "application/protobuf", "image/svg+xml", "text/plain"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
builder.Services.AddRequestDecompression(); 

builder.Services.AddSingleton<Rbx.Api.Site.MaintenanceMode>();
builder.Services.AddHttpForwarder();
builder.Services.AddSingleton<Rbx.Api.Site.TestSites>();
builder.Services.AddHostedService(s => s.GetRequiredService<Rbx.Api.Site.TestSites>());
Rbx.Api.Site.TestSites.Current = Rbx.Api.Site.TestSites.IsTestSite(builder.Configuration);
if (Rbx.Api.Site.TestSites.Current) builder.Services.AddHostedService<Rbx.Api.Site.TestSiteBoostPlus>();

var app = builder.Build();
                                                                                                          
app.Use((ctx, next) =>
{
    var host = ctx.Request.Host;
    if (host.Host.EndsWith('.'))
        ctx.Request.Host = host.Port is int port ? new HostString(host.Host.TrimEnd('.'), port) : new HostString(host.Host.TrimEnd('.'));
    return next();
});
Rbx.Api.Site.TestSites.UseForwarding(app);
app.UseRequestDecompression();
app.UseResponseCompression();
app.UseMiddleware<ClientDomainMiddleware>();

var assets = app.Services.GetRequiredService<Rbx.Api.Site.RobloxAssetFetch>();
var sessions = assets.Cookies();
app.Logger.LogInformation("asset delivery: {Count} alt-account cookie(s) {Files}", sessions.Count,
    sessions.Count == 0 ? "(none: set Assets:CookieFile or RBX_COOKIE_FILE)" : string.Join(", ", sessions.Select(s => Path.GetFileName(s.File))));

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<AppDb>().Database.Migrate();
}




if (!Rbx.Api.Site.TestSites.Current)
    _ = Task.Run(() =>
    {
        try { Rbx.Api.Site.CreatorUploadController.RepairRenderCache(app.Services.GetRequiredService<Rbx.Api.Infrastructure.CreatorStore>(), app.Configuration, app.Logger); }
        catch (Exception e) { app.Logger.LogWarning(e, "render cache repair failed"); }
    });

var adminAnyHost = app.Configuration.GetValue("Admin:AllowAnyHost", false);
app.Use((ctx, next) =>
{
    var adminHost = ctx.Request.Host.Host.StartsWith("admin.", StringComparison.OrdinalIgnoreCase);
    var path = ctx.Request.Path;
    if (Rbx.Api.Site.TestSites.Current && (path.Equals("/admin", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase, out _)))
    {
        var rest = path.Value!.Length > "/admin".Length ? path.Value["/admin".Length..] : "/";
        ctx.Request.Path = path = "/__admin" + rest;
        return next();
    }
    if (path.StartsWithSegments("/__admin"))
    {
        if (!adminHost && !adminAnyHost) { ctx.Response.StatusCode = 404; return Task.CompletedTask; }
        
        if (path == "/__admin") { ctx.Response.Redirect("/__admin/" + ctx.Request.QueryString); return Task.CompletedTask; }
    }
    else if (adminHost) ctx.Request.Path = "/__admin" + (path == "/" ? "" : path.Value);
    return next();
});



app.Use((ctx, next) =>
{
    if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) && ctx.Request.Headers.ContainsKey("Content-Type")) ctx.Request.Headers.Remove("Content-Type");
    return next();
});

app.Use((ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (path.StartsWith("/thumbs/x", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.Match(path, @"^/thumbs/x([A-Za-z0-9_-]{4,600})/\d+/\d+/[A-Za-z0-9]+/[A-Za-z]+/[A-Za-z]+$") is { Success: true } m)
    {
        try
        {
            var s = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
            var original = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')));
            var q = original.IndexOf('?');
            var p = q < 0 ? original : original[..q];
            string[] allowed = ["/thumbs/", "/group-images/", "/game-media/", "/uploaded-assets/", "/images/", "/cdn/", "/landing-assets/"];
            if (p.Length < 300 && !p.Contains("..") && allowed.Any(a => p.StartsWith(a, StringComparison.Ordinal)) && !p.StartsWith("/thumbs/x", StringComparison.Ordinal))
            {
                ctx.Request.Path = p;
                ctx.Request.QueryString = q < 0 ? QueryString.Empty : new QueryString(original[q..]);
            }
        }
        catch (FormatException) { }
    }
    return next();
});

app.Use((ctx, next) =>
{
    var host = ctx.Request.Host.Host;
                                                                                                                                 
    if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
        && !ctx.Request.Path.StartsWithSegments("/Login", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/Game", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/asset", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/thumbs", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/group-images", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/game-media", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/uploaded-assets", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/images", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/cdn", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/brand", StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.Equals(new PathString("/captcha/app/login"), StringComparison.OrdinalIgnoreCase)
        && !ctx.Request.Path.StartsWithSegments("/oauth", StringComparison.OrdinalIgnoreCase))
    {
        var apex = host[4..];
        ctx.Response.Redirect($"https://{apex}{ctx.Request.Path}{ctx.Request.QueryString}", permanent: false);
        return Task.CompletedTask;
    }
    return next();
});

var siteDomains = new[] { app.Configuration["Site:Domains"], app.Configuration["Site:Domain"], app.Configuration["Site:Aliases"] }
    .SelectMany(s => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();
                                                                                                                                 
if (siteDomains.Length > 0)
    app.Use((ctx, next) =>
    {
        var host = ctx.Request.Host.Host;
        if (HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments("/_h/create", out var rest))
        {
            var main = siteDomains.FirstOrDefault(d => host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.Equals("www." + d, StringComparison.OrdinalIgnoreCase));
            if (main is not null)
            {
                ctx.Response.Redirect($"https://create.{main}{(rest.HasValue ? rest.Value : "/")}{ctx.Request.QueryString}");
                return Task.CompletedTask;
            }
        }
        return next();
    });
if (siteDomains.Length > 0)
    app.Use((ctx, next) =>
    {
        var host = ctx.Request.Host.Host;
        var matched = siteDomains.FirstOrDefault(d => host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
        if (matched is not null)
        {
            var service = host[..^(matched.Length + 1)].ToLowerInvariant();
                                                                                                                    
            if (service == "setup1") service = "setup";
                                                                                                                                       
            var sharedPath = (service == "create" || System.Text.RegularExpressions.Regex.IsMatch(service, "^t[0-9]+$")) && new[] { "/thumbs", "/group-images", "/game-media", "/uploaded-assets", "/landing-assets", "/cdn", "/images", "/fonts", "/asset", "/asset-cache", "/asset-content", "/brand", "/js", "/css" }
                .Any(prefix => ctx.Request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
            if (service is not ("www" or "admin") && !sharedPath && !ctx.Request.Path.StartsWithSegments("/_h") && !ctx.Request.Path.StartsWithSegments("/__admin") && !ctx.Request.Path.StartsWithSegments("/creator-hub"))
                ctx.Request.Path = $"/_h/{service}" + ctx.Request.Path.Value;
        }
        return next();
    });


app.Use((ctx, next) =>
{
    var p = ctx.Request.Path.Value;
    if (p is not null && p.StartsWith("/_h/", StringComparison.Ordinal))
        while (p.Contains("//")) ctx.Request.Path = p = p.Replace("//", "/");
    return next();
});


Rbx.Api.Site.WebClientProxy.Use(app);
app.Use((ctx, next) => { if (ctx.Request.Path.StartsWithSegments("/_h/www", out var rest)) ctx.Request.Path = rest.HasValue ? rest : "/"; return next(); });
                                                                                                                                     
                                                                                                                     
if (Environment.GetEnvironmentVariable("Api__LogRequests") == "1")
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Method == "POST" && new[] { "thumbnails", "get-profiles", "widgets/hydrate", "assets/batch" }.Any(s => ctx.Request.Path.Value?.Contains(s) == true))
        {
            ctx.Request.EnableBuffering();
            using var r = new StreamReader(ctx.Request.Body, leaveOpen: true);
            Console.WriteLine($"REQ {ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString} BODY {await r.ReadToEndAsync()}");
            ctx.Request.Body.Position = 0;
        }
        else Console.WriteLine($"REQ {ctx.Request.Method} {ctx.Request.Path}{(ctx.Request.Path.StartsWithSegments("/auth/discord") ? "" : ctx.Request.QueryString.ToString())}");
        await next();
    });
app.UseWebSockets();

app.UseStatusCodePagesWithReExecute("/_404", "?path={0}");
app.UseMiddleware<LocaleHtmlMiddleware>();
app.UseRouting(); 
app.UseMiddleware<SessionMiddleware>();
Rbx.Api.Site.TestSites.UseAdminForwarding(app);
Rbx.Api.Site.MaintenanceMode.Use(app);

                                                                                 
                                                                       
app.Use(async (ctx, next) =>
{
    if (ctx.CurrentUserOrNull() is not null || !(HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)))
    {
        await next();
        return;
    }

    var path = ctx.Request.Path;
    var value = path.Value ?? "/";
    var publicPath = value is "/" or "/login" or "/newlogin" or "/signup" or "/CreateAccount"
            or "/account/signupredir" or "/health" or "/favicon.ico" or "/robots.txt"
        || path.StartsWithSegments("/auth/discord")
        || path.Equals(new PathString("/v1/discord/bot/accounts"))
        || path.StartsWithSegments("/__admin")
        || path.StartsWithSegments("/cdn") || path.StartsWithSegments("/js") || path.StartsWithSegments("/css")
        || path.StartsWithSegments("/fonts") || path.StartsWithSegments("/images") || path.StartsWithSegments("/pages")
        || path.StartsWithSegments("/brand") || path.StartsWithSegments("/thumbs")
        || path.StartsWithSegments("/help", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/uploaded-assets") || path.StartsWithSegments("/landing-assets")
        || path.StartsWithSegments("/group-images") || path.StartsWithSegments("/game-media")
        || path.StartsWithSegments("/Login", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/Game", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/asset", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/asset-cache", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/asset-content", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/marketplace", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/oauth", StringComparison.OrdinalIgnoreCase)
        || path.Equals(new PathString("/captcha/app/login"), StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/v2", StringComparison.OrdinalIgnoreCase)
        || (path.StartsWithSegments("/_h") && !path.StartsWithSegments("/_h/create"));

    if (publicPath)
    {
        await next();
        return;
    }

    var host = ctx.Request.Host.Host;
    ctx.Response.Redirect(host.StartsWith("create.", StringComparison.OrdinalIgnoreCase)
        ? $"https://{host[7..]}/"
        : "/?returnUrl=" + Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString));
});

app.MapControllers();

app.MapHub<Rbx.Api.Realtime.UserHub>("/_h/realtime", o => o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets);
app.MapHub<Rbx.Api.Realtime.UserHub>("/_h/realtime-signalr/userhub", o => o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets);
app.MapGet("/health", () => Results.Ok(new { ok = true }));

if (await OperatorCommands.TryRunAsync(app.Services, args)) return;

app.Run();

public partial class Program;
