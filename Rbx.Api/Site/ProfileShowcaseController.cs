using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rbx.Api.Data;
using Rbx.Api.Infrastructure;

namespace Rbx.Api.Site;

[ApiController]
public partial class ProfileShowcaseController(AppDb db) : ControllerBase
{
    public const int MaxItems = 6;

    [GeneratedRegex("[^A-Za-z0-9]+")] private static partial Regex NonSlug();
    static string Slug(string name) => NonSlug().Replace(name, "-").Trim('-');

    [HttpPost("/_h/inventory/v1/collections/items/{itemType}/{id:long}")]
    [HttpPost("/v1/collections/items/{itemType}/{id:long}")]
    public async Task<object> Add(string itemType, long id)
    {
        var me = HttpContext.RequireUser();
        if (!Enum.TryParse<ItemType>(itemType, true, out var type)) throw ApiException.BadRequest(1, "Invalid item type.");
        if (!await db.CatalogItems.AnyAsync(i => i.Id == id && i.ItemType == type && i.TakenDownAt == null)) throw ApiException.NotFound("Item not found.");
        if (!await db.UserAssets.AnyAsync(a => a.UserId == me.Id && a.CatalogItemId == id)) throw ApiException.Forbidden(2, "You do not own this item.");
        if (await db.ProfileShowcase.AnyAsync(s => s.UserId == me.Id && s.CatalogItemId == id)) return new { };
        if (await Showcased(me.Id).CountAsync() >= MaxItems) throw ApiException.BadRequest(3, "Your profile already shows the maximum number of items.");
        db.ProfileShowcase.Add(new ProfileShowcaseItem { UserId = me.Id, CatalogItemId = id });
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
        return new { };
    }

    [HttpDelete("/_h/inventory/v1/collections/items/{itemType}/{id:long}")]
    [HttpDelete("/v1/collections/items/{itemType}/{id:long}")]
    public async Task<object> Remove(string itemType, long id)
    {
        var me = HttpContext.RequireUser();
        await db.ProfileShowcase.Where(s => s.UserId == me.Id && s.CatalogItemId == id).ExecuteDeleteAsync();
        return new { };
    }

    IQueryable<CatalogItem> Showcased(long userId) =>
        from s in db.ProfileShowcase
        where s.UserId == userId && db.UserAssets.Any(a => a.UserId == userId && a.CatalogItemId == s.CatalogItemId)
        join i in db.CatalogItems on s.CatalogItemId equals i.Id
        where i.TakenDownAt == null
        orderby s.AddedAt descending
        select i;

    internal static async Task<List<CatalogItem>> ItemsOf(AppDb db, long userId) =>
        await new ProfileShowcaseController(db).Showcased(userId).AsNoTracking().Take(MaxItems).ToListAsync();

    [HttpGet("/_h/apis/showcases-api/v1/users/profile/robloxcollections-json")]
    public async Task<object> Collections([FromQuery] long userId) =>
        (await ItemsOf(db, userId)).Select(i => new
        {
            id = i.Id, name = i.Name, formatName = (string?)null,
            assetSeoUrl = i.ItemType == ItemType.Bundle ? $"/bundles/{i.Id}/{Slug(i.Name)}" : $"/catalog/{i.Id}/{Slug(i.Name)}",
            thumbnail = new { final = false, url = (string?)null, retryUrl = (string?)null, userId = 0, endpointType = "Avatar" },
            assetRestrictionIcon = i.Limited == LimitedKind.Limited ? new { cssTag = "limited", loadAssetRestrictionIconCss = true }
                : i.Limited == LimitedKind.LimitedUnique || i.TotalQuantity != null ? new { cssTag = "limited-unique", loadAssetRestrictionIconCss = true } : null,
            hasPremiumBenefit = false, assetAttribution = (object?)null,
        });
}
