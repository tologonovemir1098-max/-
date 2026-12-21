using Microsoft.AspNetCore.Mvc;
using System.Text.RegularExpressions;
using Rbx.Api.Infrastructure;

namespace Rbx.Api.Site;


[ApiController]
[AllowModeratedAccount]
public partial class BrandController(IConfiguration cfg) : ControllerBase
{
    static readonly Dictionary<string, string> Files = new(StringComparer.Ordinal)
    {
        ["desktop-captcha.css"] = "text/css; charset=utf-8",
        ["ReactChat.ryzon.js"] = "application/javascript; charset=utf-8",
        ["GroupDetails.ryzon.js"] = "application/javascript; charset=utf-8",
        ["wordmark.png"] = "image/png", ["classic-wordmark.png"] = "image/png", ["classic-wordmark-alt.png"] = "image/png", ["mark.png"] = "image/png", ["icon.png"] = "image/png", ["favicon.png"] = "image/png",
        ["system-mark-black.png"] = "image/png", ["system-mark-white.png"] = "image/png", ["login-bg.mp4"] = "video/mp4", ["login-bg.jpg"] = "image/jpeg", ["maintenance-bg.jpg"] = "image/jpeg",
        ["economy.js"] = "text/javascript; charset=utf-8", ["create.js"] = "text/javascript; charset=utf-8", ["daily.js"] = "text/javascript; charset=utf-8", ["economy.css"] = "text/css; charset=utf-8", ["discord.svg"] = "image/svg+xml", ["discord.js"] = "text/javascript; charset=utf-8", ["discord.css"] = "text/css; charset=utf-8",
        ["collectibles.js"] = "text/javascript; charset=utf-8", ["collectibles.css"] = "text/css; charset=utf-8",
        ["ryzon-icons.woff2"] = "font/woff2", ["ryzon-icons.ttf"] = "font/ttf", ["boost-plus.png"] = "image/png", ["app-icon.png"] = "image/png", ["ryzon-glyphs.woff2"] = "font/woff2", ["ryzon-glyphs.ttf"] = "font/ttf", ["brand.css"] = "text/css; charset=utf-8",
    };

    [GeneratedRegex(@"^Builder(?:Sans|Extended|Icons)-[A-Za-z]+\.woff2$")]
    private static partial Regex FontName();

    [HttpGet("/brand/fonts/{name}")]
    public IActionResult Font(string name)
    {
        if (!FontName().IsMatch(name)) return NotFound();
        var path = Path.Combine(AppContext.BaseDirectory, "Site", "brand", "fonts", name);
        if (!System.IO.File.Exists(path)) return NotFound();
        Response.Headers.CacheControl = "public, max-age=604800, immutable";
        return PhysicalFile(path, "font/woff2");
    }

    [HttpGet("/brand/{name}")]
    public IActionResult Get(string name)
    {
        if (!Files.TryGetValue(name, out var type)) return NotFound();
        var path = Path.Combine(AppContext.BaseDirectory, "Site", "brand", name);
        if (!System.IO.File.Exists(path)) return NotFound();
                                                                                                                               
        if (name is "login-bg.mp4" or "login-bg.jpg")
        {
            Response.Headers.CacheControl = "public, max-age=604800";
            return PhysicalFile(path, type, enableRangeProcessing: true);
        }
        if (name is "GroupDetails.ryzon.js" or "ReactChat.ryzon.js")
        {
            var (body, etag) = Infrastructure.TextFileCache.Get(path, "brand", SiteRewrite.Text);
            return Infrastructure.TextFileCache.Send(this, body, etag, type, false);
        }
        if (name == "brand.css")
        {
            var glyphs = GlyphCss();
            var (body, etag) = Infrastructure.TextFileCache.Get(path, "brand-glyphs-" + BoostIcon, css => css + "\n" + glyphs);
            return Infrastructure.TextFileCache.Send(this, body, etag, type, Request.Query["v"] == SiteRewrite.Stamp);
        }
        Response.Headers.CacheControl = "no-cache";
        var info = new FileInfo(path);
        return PhysicalFile(path, type, info.LastWriteTimeUtc,
            new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + info.LastWriteTimeUtc.Ticks.ToString("x") + "-" + info.Length.ToString("x") + "\""));
    }

                                                                                                                                                              
    [HttpGet("/brand/flags.json")]
    public object Flags() => new { boostIcon = BoostIcon };

    bool BoostIcon => cfg.GetValue("Features:BoostIcon", true);

                 
                                                                                                                                     
                                                                                                                  
                  
    string GlyphCss()
    {
        var css = "@font-face{font-family:'RyzonGlyphs';src:url('/brand/ryzon-glyphs.woff2') format('woff2'),url('/brand/ryzon-glyphs.ttf') format('truetype');font-display:block}\n";
                                                                                                                  
        css += ".icon-robux-16x16,.icon-robux-gray-16x16,.icon-robux-white-16x16,.icon-robux-gold-16x16,.icon-robux-28x28,.icon-robux{width:20px!important;height:20px!important;background-size:auto auto!important;background-position:0 -20px!important}.icon-robux-28x28{margin:4px!important}"
            + ".light-theme .icon-robux-16x16,.light-theme .icon-robux-gray-16x16,.light-theme .icon-robux-white-16x16,.light-theme .icon-robux-gold-16x16,.light-theme .icon-robux-28x28,.light-theme .icon-robux{background-image:url(https://images.rbxcdn.com/4521c2f80ff092cfe1d678e68b1deaca-economy_small_light.svg)!important}"
            + ".dark-theme .icon-robux-16x16,.dark-theme .icon-robux-gray-16x16,.dark-theme .icon-robux-white-16x16,.dark-theme .icon-robux-gold-16x16,.dark-theme .icon-robux-28x28,.dark-theme .icon-robux{background-image:url(https://images.rbxcdn.com/e3fed0d20e85a51518b2756e66343a5e-economy_small_dark.svg)!important}\n";
        if (BoostIcon)
            css += ".rz-boost{display:inline-block;font-family:'RyzonGlyphs'!important;font-style:normal;font-weight:400;line-height:1;width:1em;height:1em;vertical-align:-.15em}.rz-boost::before{content:'\\e000'}\n";
        return css;
    }
}
