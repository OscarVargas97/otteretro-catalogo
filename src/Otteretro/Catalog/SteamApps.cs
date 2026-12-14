using System.Text.Json;
using Dapper;
using Otteretro.Api;
using Otteretro.App;
using Otteretro.Data;

namespace Otteretro.Catalog;

/// <summary>
/// Qué juegos hay detrás de cada id de Steam, según IGDB (#231, #235): una edición apunta a su juego original y una colección a cada
/// juego que trae. Sin ids, recorre todo el catálogo y no importa nada; con ids, además trae los juegos que falten.
/// </summary>
public static class SteamApps
{
    public const string Kind = "igdb.steam";
    const int Bundle = 3;

    public record Job(long[] Ids);
    record External(string? Uid, long Game);
    record Related(long Id, long[]? Bundles, long? VersionParent);

    public static int Count(Database db)
    {
        using var c = db.Open();
        return c.ExecuteScalar<int>("SELECT count(DISTINCT app_id) FROM steam_app");
    }

    public static long Enqueue(Database db, long[] ids) =>
        TaskQueue.Enqueue(db, Kind, JsonSerializer.Serialize(new Job(ids), JsonSerializerOptions.Web));

    public static async Task Run(TaskRun run, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<Job>(run.Data!, JsonSerializerOptions.Web)!;
        var igdb = IgdbImport.Client(run);
        if (job.Ids.Length == 0)
        {
            await All(run, igdb, ct);
            return;
        }
        var externals = new List<External>();
        foreach (var chunk in job.Ids.Chunk(100))
            externals.AddRange(await igdb.Query<External>("external_games",
                $"fields uid, game; where external_game_source = 1 & uid = ({string.Join(',', chunk.Select(i => $"\"{i}\""))}); limit 500;", ct));

        async Task<IgdbGame[]> Games(string where) => await igdb.Query<IgdbGame>("games", $"{IgdbGame.Fields} where {where}; limit 500;", ct);
        async Task<IgdbGame?> Original(IgdbGame g)
        {
            for (var i = 0; i < 5 && g.VersionParent is { } parent; i++)
                if ((await Games($"id = {parent}")).FirstOrDefault() is { } up) g = up;
                else return null;
            return g;
        }

        var done = 0;
        foreach (var app in externals.Where(e => long.TryParse(e.Uid, out _)).GroupBy(e => long.Parse(e.Uid!)))
        {
            var targets = new List<IgdbGame>();
            foreach (var g in await Games($"id = ({string.Join(',', app.Select(e => e.Game))})"))
            {
                if (await Original(g) is not { } root) continue;
                if (root.Type != Bundle) targets.Add(root);
                else
                    foreach (var member in await Games($"bundles = ({root.Id})"))
                        if (await Original(member) is { } m) targets.Add(m);
            }
            targets = targets.Where(g => IgdbGame.PlayableTypes.Contains(g.Type)).DistinctBy(g => g.Id).ToList();
            await IgdbImport.Import(run.Db, igdb, targets, null, ct, owned: true);
            Save(run.Db, app.Key, targets);
            done++;
            run.Report(done * 100 / Math.Max(job.Ids.Length, 1), ApiError.Of("tasks.igdb.steam", ("done", done.ToString()), ("total", job.Ids.Length.ToString())));
        }
        IgdbImport.QueueFollowUps(run.Db); // las portadas y códigos de lo nuevo
    }

    /// <summary>#235: parte de los juegos del catálogo y pregunta qué ids de Steam los traen (ellos, sus ediciones y sus colecciones).</summary>
    static async Task All(TaskRun run, Igdb igdb, CancellationToken ct)
    {
        Dictionary<long, long> games; // id de IGDB → juego del catálogo
        using (var c = run.Db.Open())
            games = c.Query<(long Igdb, long Game)>("SELECT igdb_id, id FROM game WHERE igdb_id IS NOT NULL UNION ALL SELECT igdb_id, game_id FROM version WHERE igdb_id IS NOT NULL")
                .GroupBy(g => g.Igdb).ToDictionary(g => g.Key, g => g.First().Game);

        async Task<List<T>> Pages<T>(string endpoint, string query)
        {
            var all = new List<T>();
            while (true)
            {
                var page = await igdb.Query<T>(endpoint, $"{query} sort id asc; limit 500; offset {all.Count};", ct);
                all.AddRange(page);
                if (page.Length < 500) return all;
            }
        }

        var direct = new Dictionary<long, long>(games); // id de IGDB (juego o edición) → juego del catálogo
        var bundles = new Dictionary<long, HashSet<long>>(); // id de IGDB de una colección → juegos del catálogo que trae
        var ids = games.Keys.Order().ToArray();
        var done = 0;
        foreach (var chunk in ids.Chunk(500))
        {
            var list = string.Join(',', chunk);
            foreach (var g in await Pages<Related>("games", $"fields bundles; where id = ({list}) & bundles != null;"))
                foreach (var bundle in g.Bundles ?? [])
                    (bundles.TryGetValue(bundle, out var members) ? members : bundles[bundle] = []).Add(games[g.Id]);
            foreach (var g in await Pages<Related>("games", $"fields version_parent; where version_parent = ({list});"))
                if (g.VersionParent is { } parent && games.TryGetValue(parent, out var game)) direct.TryAdd(g.Id, game);
            done += chunk.Length;
            run.Report(done * 80 / ids.Length, ApiError.Of("tasks.igdb.steamAll", ("done", done.ToString()), ("total", ids.Length.ToString())));
        }

        var found = new List<External>();
        foreach (var chunk in direct.Keys.Union(bundles.Keys).Order().Chunk(500))
            found.AddRange(await Pages<External>("external_games", $"fields uid, game; where external_game_source = 1 & game = ({string.Join(',', chunk)});"));

        using var db = run.Db.Open();
        using var t = db.BeginTransaction();
        var pc = db.Query<(long Id, long GameId, long? SteamAppId)>("SELECT id, game_id, steam_app_id FROM version WHERE platform IN ('pc', 'pcvr') ORDER BY platform, kind <> 'original', id", transaction: t)
            .ToLookup(v => v.GameId);
        foreach (var app in found.Where(e => long.TryParse(e.Uid, out _)).GroupBy(e => long.Parse(e.Uid!)))
        {
            // Una colección manda sobre lo suelto; dos juegos sueltos con el mismo id son un error de IGDB: queda el primero.
            var members = app.SelectMany(e => bundles.GetValueOrDefault(e.Game) ?? []).Distinct().ToList();
            var targets = members.Count > 0 ? members
                : app.Where(e => direct.ContainsKey(e.Game)).OrderBy(e => e.Game).Select(e => direct[e.Game]).Take(1).ToList();
            // Lo que ya dice el `steam_app_id` de una versión no se repite.
            if (targets.Count == 1 && pc[targets[0]].Any(v => v.SteamAppId == app.Key)) continue;
            var versions = targets.Where(g => pc[g].Any()).Select(g => pc[g].First().Id).ToList();
            if (versions.Count == 0) continue;
            db.Execute("DELETE FROM steam_app WHERE app_id = @appId AND version_id NOT IN @versions", new { appId = app.Key, versions }, t);
            foreach (var version in versions)
                db.Execute("INSERT OR IGNORE INTO steam_app (app_id, version_id) VALUES (@appId, @version)", new { appId = app.Key, version }, t);
        }
        t.Commit();
    }

    static void Save(Database db, long appId, List<IgdbGame> targets)
    {
        using var c = db.Open();
        using var t = c.BeginTransaction();
        var versions = new HashSet<long>();
        foreach (var g in targets)
        {
            if ((c.ExecuteScalar<long?>("SELECT game_id FROM version WHERE igdb_id = @Id LIMIT 1", g, t)
                    ?? c.ExecuteScalar<long?>("SELECT id FROM game WHERE igdb_id = @Id", g, t)) is not { } game) continue;
            var version = c.ExecuteScalar<long?>("""
                SELECT id FROM version WHERE game_id = @game AND platform = 'pc'
                ORDER BY igdb_id = @Id DESC, kind = 'original' DESC, id LIMIT 1
                """, new { game, g.Id }, t)
                ?? c.ExecuteScalar<long>("INSERT INTO version (game_id, platform, kind, igdb_id) VALUES (@game, 'pc', 'original', @Id) RETURNING id", new { game, g.Id }, t);
            versions.Add(version);
            c.Execute("INSERT OR IGNORE INTO steam_app (app_id, version_id) VALUES (@appId, @version)", new { appId, version }, t);
        }
        // Sin nada que enlazar se deja lo que había.
        if (versions.Count > 0) c.Execute("DELETE FROM steam_app WHERE app_id = @appId AND version_id NOT IN @versions", new { appId, versions }, t);
        t.Commit();
    }
}
