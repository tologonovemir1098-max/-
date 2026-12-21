using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Rbx.Api.Infrastructure;

public class DataStoreFiles(CreatorStore store, IConfiguration config, ILogger<DataStoreFiles> log)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly UTF8Encoding Utf8 = new(false);

    public record StoreFile(string File, string? Name, long Bytes, DateTime Modified);

    string Dir(long universe) => Path.Combine(store.Root, "datastores", universe.ToString());
    bool Remote => config["Rcc:Arbiter"] is { Length: > 0 };

    public static string FileOf(string storeId)
    {
        ulong a = 14695981039346656037UL, b = 1099511628211UL;
        foreach (var c in Encoding.UTF8.GetBytes(storeId))
        {
            a = unchecked((a ^ c) * 1099511628211UL);
            b = unchecked((b + c) * 14029467366897019727UL);
        }
        return $"{a:x16}{b:x16}.json";
    }

    async Task<HttpResponseMessage> Arbiter(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, config["Rcc:Arbiter"]!.TrimEnd('/') + "/datastores/" + path);
        request.Headers.Add("X-Arbiter-Token", (await File.ReadAllTextAsync(config["Rcc:ArbiterTokenFile"] ?? "")).Trim());
        if (body is not null) request.Content = JsonContent.Create(body);
        try { return await Http.SendAsync(request); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("the RCC arbiter did not answer a data store request: {Error}", e.Message);
            throw ApiException.Conflict(20, "The game server machine isn't reachable right now. Try again in a moment.");
        }
    }

    public async Task<List<StoreFile>> List(long universe)
    {
        if (Remote)
        {
            using var r = await Arbiter(HttpMethod.Get, universe.ToString());
            if (!r.IsSuccessStatusCode) throw ApiException.Conflict(20, "The game server machine couldn't list the data stores.");
            return await r.Content.ReadFromJsonAsync<List<StoreFile>>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        var dir = Dir(universe);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.json").Select(path =>
        {
            var info = new FileInfo(path);
            var label = Path.ChangeExtension(path, ".name");
            return new StoreFile(info.Name, File.Exists(label) ? File.ReadAllText(label) : null, info.Length, info.LastWriteTimeUtc);
        }).ToList();
    }

    public async Task<string?> Read(long universe, string file)
    {
        if (Remote)
        {
            using var r = await Arbiter(HttpMethod.Get, $"{universe}/{file}");
            if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!r.IsSuccessStatusCode) throw ApiException.Conflict(20, "The game server machine couldn't read the data store.");
            return await r.Content.ReadAsStringAsync();
        }
        var path = Path.Combine(Dir(universe), file);
        return File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
    }

    public async Task Write(long universe, string file, string storeId, string content)
    {
        if (Remote)
        {
            using var r = await Arbiter(HttpMethod.Put, $"{universe}/{file}", new { name = storeId, content });
            if (!r.IsSuccessStatusCode) throw ApiException.Conflict(20, "The game server machine couldn't save the data store.");
            return;
        }
        var dir = Dir(universe);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, file);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporary, content, Utf8);
        File.Move(temporary, path, overwrite: true);
        if (storeId.Length > 0) await File.WriteAllTextAsync(Path.ChangeExtension(path, ".name"), storeId, Utf8);
    }

    public async Task Delete(long universe, string file)
    {
        if (Remote)
        {
            using var r = await Arbiter(HttpMethod.Delete, $"{universe}/{file}");
            if (!r.IsSuccessStatusCode) throw ApiException.Conflict(20, "The game server machine couldn't delete the data store.");
            return;
        }
        var path = Path.Combine(Dir(universe), file);
        File.Delete(path);
        File.Delete(Path.ChangeExtension(path, ".name"));
    }
}
