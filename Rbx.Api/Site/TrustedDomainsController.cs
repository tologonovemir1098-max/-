namespace Rbx.Api.Site;

using Microsoft.AspNetCore.Mvc;

[ApiController]
public class TrustedDomainsController : ControllerBase
{
    public const string Trusted = "Trusted";
    public const string Untrusted = "Untrusted";
    public const string SchemeRestricted = "SchemeRestricted";

    static readonly string[] BlacklistedPrefixes =
    [
        "file://", "javascript:", "vbscript:", "data:text/html"
    ];

    [HttpPost("/_h/apis/trusted-domains-service/v1/checkUrl")]
    public IActionResult CheckUrl([FromBody] CheckUrlRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.TargetUrl))
        {
            return Ok(new CheckUrlResponse
            {
                TargetUrlCategory = Untrusted,
                UrlTrustCategory = Untrusted,
                ContextUrl = req.ContextUrl ?? "",
            });
        }

        var target = req.TargetUrl.Trim();

        foreach (var prefix in BlacklistedPrefixes)
        {
            if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Ok(new CheckUrlResponse
                {
                    TargetUrlCategory = SchemeRestricted,
                    UrlTrustCategory = Untrusted,
                    ContextUrl = req.ContextUrl ?? "",
                });
            }
        }

        if (target.Contains(':'))
        {
            var colonIdx = target.IndexOf(':');
            var scheme = target[..colonIdx];
            if (scheme.Length > 0)
            {
                var isHttp = scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                          || scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
                if (!isHttp)
                {
                    return Ok(new CheckUrlResponse
                    {
                        TargetUrlCategory = SchemeRestricted,
                        UrlTrustCategory = Untrusted,
                        ContextUrl = req.ContextUrl ?? "",
                    });
                }
            }
        }

        if (TryParseHost(target, out var host))
        {
            var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var trusted = GetTrustedDomains(cfg);
            var isTrusted = trusted.Any(t => IsSameOrSubdomain(host, t));
            if (isTrusted)
            {
                return Ok(new CheckUrlResponse
                {
                    TargetUrlCategory = Trusted,
                    UrlTrustCategory = Trusted,
                    ContextUrl = req.ContextUrl ?? "",
                });
            }
        }

        return Ok(new CheckUrlResponse
        {
            TargetUrlCategory = Untrusted,
            UrlTrustCategory = Untrusted,
            ContextUrl = req.ContextUrl ?? "",
        });
    }

    static bool TryParseHost(string url, out string host)
    {
        host = "";
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
                return true;
            }
        }
        catch { }
        return false;
    }

    static bool IsSameOrSubdomain(string host, string trusted)
    {
        return host.Equals(trusted, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + trusted, StringComparison.OrdinalIgnoreCase);
    }

    static IEnumerable<string> GetTrustedDomains(IConfiguration cfg)
    {
        var raw = cfg["Site:Domains"] ?? "";
        var client = cfg["Site:ClientDomain"] ?? "";
        var main = cfg["Site:Domain"] ?? "";
        return new[] { client, main }
            .Concat(raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.ToLowerInvariant())
            .Distinct();
    }
}

public record CheckUrlRequest(string? TargetUrl, string? ContextUrl);

public record CheckUrlResponse
{
    public string TargetUrlCategory { get; init; } = "";
    public string UrlTrustCategory { get; init; } = "";
    public string ContextUrl { get; init; } = "";
}
