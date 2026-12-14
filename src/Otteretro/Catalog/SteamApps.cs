using System.Text.Json;
using Dapper;
using Otteretro.Api;
using Otteretro.App;
using Otteretro.Data;

namespace Otteretro.Catalog;

/// <summary>
/// Resuelve ids de Steam con IGDB (#231): una edición apunta a su juego original, una colección a cada juego que trae, y lo que
/// falte en el catálogo se importa. Los ejecutables de una colección (`run`) no los sabe IGDB y se conservan.
/// </summary>
public static class SteamApps
{
    public const string Kind = "igdb.steam";
    const int Bundle = 3;

    public record Job(long[] Ids);
    record External(string? Uid, long Game);

    /// <summary>Lo enlazado, para la pantalla (#233).</summary>
    public record SteamLink(long AppId, long VersionId, long GameId, string Game, string Platform, string? Run);

    public static List<SteamLink> List(Database db)
    {
        using var c = db.Open();
        return c.Query<(long AppId, long VersionId, long GameId, string Game, string Platform, string? Run)>("""
            SELECT a.app_id, a.version_id, g.id, g.name_es, v.platform, a.run FROM steam_app a
            JOIN version v ON v.id = a.version_id JOIN game g ON g.id = v.game_id ORDER BY a.app_id, g.name_es
            """).Select(r => new SteamLink(r.AppId, r.VersionId, r.GameId, r.Game, r.Platform, r.Run)).ToList();
    }

    /// <summary>El .exe de un juego dentro de una colección; vacío lo quita. False si no vale o no existe ese enlace.</summary>
    public static bool SetRun(Database db, long appId, long versionId, string? run)
    {
        run = string.IsNullOrWhiteSpace(run) ? null : run.Trim();
        if (run is not null && !Published.ValidRun(run)) return false;
        using var c = db.Open();
        return c.Execute("UPDATE steam_app SET run = @run WHERE app_id = @appId AND version_id = @versionId", new { appId, versionId, run }) > 0;
    }

    public static void Remove(Database db, long appId, long versionId)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM steam_app WHERE app_id = @appId AND version_id = @versionId", new { appId, versionId });
    }

    public static long Enqueue(Database db, long[] ids) =>
        TaskQueue.Enqueue(db, Kind, JsonSerializer.Serialize(new Job(ids), JsonSerializerOptions.Web));

    public static async Task Run(TaskRun run, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<Job>(run.Data!, JsonSerializerOptions.Web)!;
        var igdb = IgdbImport.Client(run);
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
        if (versions.Count > 0) c.Execute("DELETE FROM steam_app WHERE app_id = @appId AND run IS NULL AND version_id NOT IN @versions", new { appId, versions }, t);
        t.Commit();
    }
}
