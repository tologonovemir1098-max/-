using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Rbx.Api.Data;

namespace Rbx.Api.Site;

[ApiController]
public class ChartsApiController(AppDb db) : ControllerBase
{
    async Task<(List<HomeFeed.Game> Popular, List<HomeFeed.Game> Newest)> Games()
    {
        async Task<List<HomeFeed.Game>> Load(IQueryable<Experience> q)
        {
            var rows = await q.Select(e => new
            {
                e.Id, e.RootPlaceId, e.Name, e.Description, e.CreatorType, e.CreatorTargetId, e.Genre, e.MaxPlayers, e.CreatedAt, e.UpdatedAt, e.Visits,
                Up = db.ExperienceVotes.Count(v => v.ExperienceId == e.Id && v.Up), Down = db.ExperienceVotes.Count(v => v.ExperienceId == e.Id && !v.Up),
                Favorites = db.ExperienceFavorites.Count(f => f.ExperienceId == e.Id),
            }).ToListAsync();
            return rows.Select(e => new HomeFeed.Game(e.Id, e.RootPlaceId, e.Name, e.Description ?? "", e.CreatorType == CreatorType.Group ? "Group" : "User", e.CreatorTargetId,
                0, e.Up, e.Down, e.Genre, e.MaxPlayers, e.CreatedAt, e.UpdatedAt, e.Favorites, e.Visits, "Minimal", null, 0, Array.Empty<string>(), false)).ToList();
        }
        var open = db.Experiences.AsNoTracking().Where(e => e.IsPublic);
        var popular = await Load(open.OrderByDescending(e => e.Visits).ThenBy(e => e.Id).Take(60));
        var newest = await Load(open.OrderByDescending(e => e.CreatedAt).ThenBy(e => e.Id).Take(60));
        return (popular, newest);
    }

    static IReadOnlyList<HomeFeed.Game> Pick(string sortId, List<HomeFeed.Game> popular, List<HomeFeed.Game> newest) =>
        sortId is "up-and-coming" ? newest : popular;

    [HttpGet("/_h/apis/charts-api/v1/charts-page")]
    public async Task<IActionResult> Page()
    {
        var (popular, newest) = await Games();
        var all = popular.Concat(newest).GroupBy(g => g.Id).Select(g => g.First()).ToList();
        return File(ChartsFeed.Page(all, id => Pick(id, popular, newest)), "application/x-protobuf");
    }

    [HttpGet("/_h/apis/charts-api/v1/charts-sort-detail")]
    public async Task<IActionResult> Detail([FromQuery] string? sortId)
    {
        var sorts = ChartsFeed.Sorts();
        var id = string.IsNullOrEmpty(sortId) ? sorts[0].Id : sortId;
        var title = sorts.FirstOrDefault(s => s.Id == id).Title ?? id;
        var (popular, newest) = await Games();
        return File(ChartsFeed.Detail(id, title, Pick(id, popular, newest)), "application/x-protobuf");
    }
}
