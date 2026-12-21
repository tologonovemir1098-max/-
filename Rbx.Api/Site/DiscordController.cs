using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rbx.Api.Data;
using Rbx.Api.Infrastructure;

namespace Rbx.Api.Site;

[ApiController]
public class DiscordController(AppDb db, SessionService sessions, IConfiguration cfg, IHttpClientFactory http, Notifications.NotificationService notes) : ControllerBase
{
    const string DefaultGuildId = "1363553262682378422";
    const string DefaultInvite = "https://discord.gg/qJT2P7JsNg";
    const string DefaultBoosterRoleId = "1568275706084073665";
    string GuildId => cfg["Discord:GuildId"] ?? DefaultGuildId;
    string Invite => cfg["Discord:InviteUrl"] ?? DefaultInvite;
    string TesterRoleId => cfg["Discord:TesterRoleId"] ?? "";
    string BoosterRoleId => cfg["Discord:BoosterRoleId"] ?? DefaultBoosterRoleId;
    const string StateCookie = "ryzon_discord_oauth";

    record OAuthState(string Nonce, long? UserId, DateTime Expires, string? Return = null);

    string RedirectUri => cfg["Discord:RedirectUri"] ?? "https://roblox-revival-ersr.onrender.com/auth/discord/callback";
    string Key => DiscordToken.RequireKey(cfg);

    bool Configured => !string.IsNullOrEmpty(cfg["Discord:ClientId"]) && !string.IsNullOrEmpty(cfg["Discord:ClientSecret"]);

    CookieOptions Cookie(DateTime? expires = null, string path = "/auth/discord")
    {
        var opts = new CookieOptions
        {
            HttpOnly = true,
            Secure = cfg.GetValue("Cookies:Secure", true),
            SameSite = SameSiteMode.Lax,
            Path = path,
            Expires = expires
        };
        var site = cfg["Discord:SiteDomain"] ?? "ryzon.wtf";
        var host = Request.Host.Host;
        if (host.Equals(site, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase))
            opts.Domain = "." + site;
        return opts;
    }

    static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '=')));
    string Sign(string payload) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(payload)));

    string SealState(OAuthState state)
    {
        var json = JsonSerializer.Serialize(state);
        return Encode(json) + "." + Sign(json);
    }

    OAuthState? OpenState(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie)) return null;
        var parts = cookie.Split('.', 2);
        if (parts.Length != 2) return null;
        var json = Decode(parts[0]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(json)), Encoding.UTF8.GetBytes(parts[1]))) return null;
        return JsonSerializer.Deserialize<OAuthState>(json);
    }

    static string? SafeReturn(string? r) => Infrastructure.SafeRedirect.Local(r);

    async Task EnsureProfiles() => await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS discord_profiles (\"UserId\" bigint PRIMARY KEY, \"DiscordId\" text NOT NULL, \"Username\" text NOT NULL DEFAULT '', \"DisplayName\" text NOT NULL DEFAULT '', \"Avatar\" text NULL)");

    [HttpGet("/help")]
    [HttpGet("/help/{**rest}")]
    [AllowModeratedAccount]
    public IActionResult Help() => Redirect(TestSites.Current ? "/home" : Invite);

    [HttpGet("/auth/discord/me")]
    public async Task<IActionResult> Me()
    {
        Response.Headers.CacheControl = "no-store";
        var user = HttpContext.CurrentUserOrNull();
        if (user == null) return new JsonResult(new { linked = false, configured = Configured });
        await EnsureProfiles();
        var row = await db.Database.SqlQuery<ProfileRow>($"SELECT d.\"DiscordId\" AS \"DiscordId\", d.\"Username\" AS \"Username\", d.\"DisplayName\" AS \"DisplayName\", d.\"Avatar\" AS \"Avatar\" FROM discord_profiles d WHERE d.\"UserId\" = {user.Id}").FirstOrDefaultAsync();
        if (row == null)
        {
            var id = await db.Database.SqlQuery<string>($"SELECT \"DiscordId\" AS \"Value\" FROM economy_accounts WHERE \"UserId\" = {user.Id} AND \"DiscordId\" IS NOT NULL").FirstOrDefaultAsync();
            return new JsonResult(id == null ? new { linked = false, configured = Configured } : new { linked = true, configured = Configured, discordId = id, username = "", displayName = "", avatarUrl = (string?)null });
        }
        var avatar = row.Avatar != null ? $"https://cdn.discordapp.com/avatars/{row.DiscordId}/{row.Avatar}.png?size=128" : $"https://cdn.discordapp.com/embed/avatars/{(ulong.TryParse(row.DiscordId, out var n) ? (n >> 22) % 6 : 0)}.png";
        return new JsonResult(new { linked = true, configured = Configured, discordId = row.DiscordId, username = row.Username, displayName = string.IsNullOrEmpty(row.DisplayName) ? row.Username : row.DisplayName, avatarUrl = avatar });
    }
    record ProfileRow(string DiscordId, string Username, string DisplayName, string? Avatar);

    [HttpGet("/auth/discord")]
    public IActionResult Start([FromQuery(Name = "return")] string? returnUrl)
    {
        if (TestSites.Current) return Redirect(SafeReturn(returnUrl) ?? "/home");
        if (!Configured) throw ApiException.BadRequest(0, "Discord verification is not configured yet.");

        var state = new OAuthState(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), HttpContext.CurrentUserOrNull()?.Id, DateTime.UtcNow.AddMinutes(10), SafeReturn(returnUrl));
        Response.Cookies.Append(StateCookie, SealState(state), Cookie(state.Expires));

        var url = "https://discord.com/oauth2/authorize"
            + "?client_id=" + Uri.EscapeDataString(cfg["Discord:ClientId"]!)
            + "&response_type=code"
            + "&scope=" + Uri.EscapeDataString("identify guilds.members.read")
            + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
            + "&state=" + state.Nonce;
        return Redirect(url);
    }

    [NotOnTestSite]
    [HttpGet("/auth/discord/callback")]
    public async Task<IActionResult> Callback([FromQuery] string? code, [FromQuery] string? state)
    {
        var saved = OpenState(Request.Cookies[StateCookie]);
        Response.Cookies.Delete(StateCookie, Cookie());

        if (saved == null || saved.Expires < DateTime.UtcNow || saved.Nonce != state || string.IsNullOrEmpty(code))
            throw ApiException.BadRequest(1, "Discord verification expired. Please try again.");

        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);

        using var token = await client.PostAsync("https://discord.com/api/v10/oauth2/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = cfg["Discord:ClientId"]!,
            ["client_secret"] = cfg["Discord:ClientSecret"]!,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri
        }));
        if (!token.IsSuccessStatusCode) throw ApiException.BadRequest(2, "Discord verification could not be completed.");

        using var td = JsonDocument.Parse(await token.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new("Bearer", td.RootElement.GetProperty("access_token").GetString());

        using var identity = await client.GetAsync("https://discord.com/api/v10/users/@me");
        if (!identity.IsSuccessStatusCode) throw ApiException.BadRequest(2, "Discord identity could not be verified.");
        using var me = JsonDocument.Parse(await identity.Content.ReadAsStringAsync());
        var discordId = me.RootElement.GetProperty("id").GetString()!;

        using var member = await client.GetAsync($"https://discord.com/api/v10/users/@me/guilds/{GuildId}/member");
        if (!member.IsSuccessStatusCode) return Redirect(Invite);
        using var md = JsonDocument.Parse(await member.Content.ReadAsStringAsync());
        var roles = md.RootElement.TryGetProperty("roles", out var roleList) && roleList.ValueKind == JsonValueKind.Array
            ? roleList.EnumerateArray().Select(r => r.GetString()).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string?>();
        var booster = roles.Contains(BoosterRoleId);
        var tester = roles.Contains(TesterRoleId);

        var verified = new DiscordIdentity(discordId, true, booster, tester, DateTime.UtcNow.AddMinutes(30));
        Response.Cookies.Append(DiscordToken.Cookie, DiscordToken.Seal(cfg, verified), Cookie(verified.Expires, "/"));

        if (saved.UserId is { } stateUser && HttpContext.CurrentUserOrNull()?.Id != stateUser)
            throw ApiException.BadRequest(1, "Discord verification expired. Please try again.");

        if (saved.UserId is { } userId)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({discordId}))");
            var taken = await db.Database.SqlQuery<long>($"SELECT \"UserId\" FROM economy_accounts WHERE \"DiscordId\" = {discordId}").ToListAsync();
            if (taken.Any(x => x != userId)) throw ApiException.Conflict(3, "This Discord account is already linked.");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO economy_accounts ("UserId", "DiscordId", "DiscordMember", "DiscordBooster", "DiscordVerifiedAt")
                VALUES ({userId}, {discordId}, true, {booster}, {DateTime.UtcNow})
                ON CONFLICT ("UserId") DO UPDATE SET "DiscordId" = EXCLUDED."DiscordId", "DiscordMember" = true,
                  "DiscordBooster" = EXCLUDED."DiscordBooster", "DiscordVerifiedAt" = EXCLUDED."DiscordVerifiedAt";
                """);
            await tx.CommitAsync();
            await EnsureProfiles();
            var uname = me.RootElement.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "";
            var gname = me.RootElement.TryGetProperty("global_name", out var gn) && gn.ValueKind == JsonValueKind.String ? gn.GetString() ?? "" : "";
            var av = me.RootElement.TryGetProperty("avatar", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO discord_profiles (\"UserId\", \"DiscordId\", \"Username\", \"DisplayName\", \"Avatar\") VALUES ({userId}, {discordId}, {uname}, {gname}, {av}) ON CONFLICT (\"UserId\") DO UPDATE SET \"DiscordId\" = EXCLUDED.\"DiscordId\", \"Username\" = EXCLUDED.\"Username\", \"DisplayName\" = EXCLUDED.\"DisplayName\", \"Avatar\" = EXCLUDED.\"Avatar\"");
        }

        if (saved.UserId is { } boostUser && booster) await EconomyController.AutoGrantBoostPlus(db, notes, boostUser, DateTime.UtcNow);

        if (saved.UserId is null)
        {
            var linked = await db.Database.SqlQuery<long>($"SELECT \"UserId\" FROM economy_accounts WHERE \"DiscordId\" = {discordId}").ToListAsync();
            if (linked.Count == 1 && !await db.Users.AnyAsync(u => u.Id == linked[0] && u.IsAdmin))
            {
                await SessionCookies.StartAsync(HttpContext, sessions, linked[0]);
                return Redirect("/home");
            }
        }

        if (saved.UserId != null && saved.Return != null) return Redirect(saved.Return);
        return Redirect("/auth/discord/register");
    }


    public record DiscordSignupRequest(string? Username, string? Birthday);

    [HttpGet("/auth/discord/register")]
    public IActionResult RegisterPage()
    {
        var identity = DiscordToken.Read(cfg, HttpContext);
        if (identity is not { Tester: true }) return Redirect("/?discord=verify");
        return Content("""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Create account · Ryzon</title><style>
*{box-sizing:border-box}body{margin:0;min-height:100vh;display:grid;place-items:center;background:#101116;color:#f5f5f7;font:16px Arial,sans-serif;padding:20px}.card{width:min(100%,420px);padding:30px;background:#1b1c23;border:1px solid #383943;border-radius:16px}h1{font-size:24px;margin:0 0 10px}p{color:#b8b9c4;line-height:1.5}label{display:block;margin:18px 0 7px}input{width:100%;padding:13px;border:1px solid #454653;border-radius:8px;background:#111218;color:white;font:inherit}button{width:100%;margin-top:22px;padding:14px;border:0;border-radius:8px;background:#5865f2;color:white;font-weight:700;font-size:16px;cursor:pointer}button:disabled{opacity:.6}#error{color:#ff8585;min-height:20px}
</style></head><body><main class="card"><h1>Create your Ryzon account</h1><p>Discord is verified. Choose a Ryzon username and enter your birthday to finish creating your account.</p><form id="form"><label for="username">Username</label><input id="username" name="username" minlength="3" maxlength="20" pattern="[A-Za-z0-9_]+" autocomplete="username" required placeholder="Your username"><label for="birthday">Birthday</label><input id="birthday" name="birthday" type="date" required><p id="error" role="alert"></p><button id="submit" type="submit">Create account</button></form></main><script>
const form=document.getElementById('form'),error=document.getElementById('error'),button=document.getElementById('submit');
form.addEventListener('submit',async e=>{e.preventDefault();error.textContent='';button.disabled=true;button.textContent='Creating...';try{const r=await fetch('/auth/discord/register',{method:'POST',credentials:'same-origin',headers:{'content-type':'application/json'},body:JSON.stringify({username:form.username.value.trim(),birthday:form.birthday.value})});const data=await r.json().catch(()=>({}));if(!r.ok)throw new Error(data.errors?.[0]?.message||data.message||'Could not create account.');location.assign('/home?nu=true');}catch(err){error.textContent=err.message;button.disabled=false;button.textContent='Create account';}});
</script></body></html>
        """, "text/html");
    }

    [HttpPost("/auth/discord/register")]
    public async Task<IActionResult> Register([FromBody] DiscordSignupRequest req)
    {
        var identity = DiscordToken.Read(cfg, HttpContext);
        if (identity is not { Tester: true })
            throw ApiException.Forbidden(10, "Verify your Discord account and make sure you have the Tester role.");

        var username = (req.Username ?? "").Trim();
        if (!Rbx.Api.Controllers.AuthController.ValidUsername(username))
            throw ApiException.BadRequest(5, "Username must be 3-20 characters using letters, numbers, and one underscore.");
        if (Rbx.Api.Controllers.AuthController.ParseBirthday(req.Birthday) is not { } birthday)
            throw ApiException.BadRequest(4, "Enter a valid birthday.");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (birthday > today || Rbx.Api.Controllers.AuthController.AgeOn(birthday, today) > 120)
            throw ApiException.BadRequest(4, "Birthday is not valid.");

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({identity.DiscordId}))");
        var linked = await db.Database.SqlQuery<long>($"""SELECT "UserId" AS "Value" FROM economy_accounts WHERE "DiscordId" = {identity.DiscordId}""").FirstOrDefaultAsync();
        if (linked != 0)
            throw ApiException.Conflict(3, "This Discord account is already linked to a Ryzon account.");
        if (await db.Users.AnyAsync(u => u.Username == username))
            throw ApiException.BadRequest(6, "That username is already taken.");

        var user = new User
        {
            Username = username,
            DisplayName = username,
            Birthdate = birthday,
            IsUnder13 = Rbx.Api.Controllers.AuthController.AgeOn(birthday, today) < 13,
            PasswordHash = ""
        };
        db.Users.Add(user);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { throw ApiException.BadRequest(6, "That username is already taken."); }

        await Site.StarterAvatar.CreateAsync(db, user.Id);
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO economy_accounts ("UserId", "DiscordId", "DiscordMember", "DiscordBooster", "DiscordVerifiedAt")
            VALUES ({user.Id}, {identity.DiscordId}, true, {identity.Booster}, {now});
            """);
        await EnsureProfiles();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO discord_profiles ("UserId", "DiscordId", "Username", "DisplayName", "Avatar")
            VALUES ({user.Id}, {identity.DiscordId}, '', '', NULL)
            ON CONFLICT ("UserId") DO NOTHING;
            """);
        Site.MessagesController.Send(db, user.Id, Site.MessagesController.WelcomeSubject, Site.MessagesController.WelcomeBody);
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        if (identity.Booster) await EconomyController.AutoGrantBoostPlus(db, notes, user.Id, now);
        DiscordToken.Clear(HttpContext);
        await SessionCookies.StartAsync(HttpContext, sessions, user.Id);
        return Ok(new { userId = user.Id, returnUrl = "/home?nu=true" });
    }

    [HttpGet("/auth/discord/verified")]
    public IActionResult Verified()
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        var saved = DiscordToken.Read(cfg, HttpContext);
        if (saved == null) return new JsonResult(new { verified = false });
        return new JsonResult(new { verified = true, discordId = saved.DiscordId, member = saved.Member, booster = saved.Booster, tester = saved.Tester });
    }
}
