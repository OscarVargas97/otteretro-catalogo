using System.Net;
using Dapper;
using Otteretro.Catalog;

namespace Otteretro.Tests;

/// <summary>#231: de un id de Steam a sus juegos, con un IGDB falso.</summary>
[Collection("FakeHttp")]
public class SteamAppsTests
{
    sealed class FakeIgdb : HttpMessageHandler
    {
        static string Game(long id, string name, int type = 0, long? parent = null) =>
            $$"""{ "id": {{id}}, "name": "{{name}}", "game_type": {{type}}, {{(parent is null ? "" : $"\"version_parent\": {parent},")}} "platforms": [6] }""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var json = body.Contains("bundles != null") ? """[ { "id": 4, "bundles": [3] }, { "id": 5, "bundles": [3] } ]"""
                : body.Contains("version_parent = (") ? """[ { "id": 2, "version_parent": 1 } ]"""
                : url == Igdb.TokenUrl ? """{ "access_token": "token", "expires_in": 3600 }"""
                : url.EndsWith("/external_games") ? """[ { "uid": "100", "game": 2 }, { "uid": "200", "game": 3 } ]"""
                : body.Contains("bundles = (3)") ? $"[{Game(4, "Primero")},{Game(5, "Segundo")}]"
                : body.Contains("id = (2)") ? $"[{Game(2, "Crisis Maximum", parent: 1)}]"
                : body.Contains("id = (3)") ? $"[{Game(3, "Coleccion", type: 3)}]"
                : body.Contains("id = 1;") ? $"[{Game(1, "Crisis")}]"
                : "[]";
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    public SteamAppsTests() => IgdbImport.Handler = new FakeIgdb();

    [Fact]
    public async Task AnEditionGoesToItsOriginalAndABundleToEachGame()
    {
        await using var f = new Fixture([("igdb.clientId", "id"), ("igdb.clientSecret", "secreto")]);
        List<string> Mapped()
        {
            using var c = f.Db.Open();
            return c.Query<string>("""
                SELECT a.app_id || ' ' || g.igdb_id FROM steam_app a
                JOIN version v ON v.id = a.version_id JOIN game g ON g.id = v.game_id ORDER BY 1
                """).ToList();
        }

        Assert.Equal("done", (await f.Run(SteamApps.Enqueue(f.Db, [100, 200]))).Status);
        Assert.Equal(["100 1", "200 4", "200 5"], Mapped());

        // Volver a resolver no duplica.
        Assert.Equal("done", (await f.Run(SteamApps.Enqueue(f.Db, [100, 200]))).Status);
        Assert.Equal(["100 1", "200 4", "200 5"], Mapped());
    }

    /// <summary>#235: sin ids, parte del catálogo: la edición lleva a su juego y la colección a los que trae, sin importar nada.</summary>
    [Fact]
    public async Task WithoutIdsItLinksTheWholeCatalog()
    {
        await using var f = new Fixture([("igdb.clientId", "id"), ("igdb.clientSecret", "secreto")]);
        using (var c = f.Db.Open())
            c.Execute("""
                INSERT INTO game (id, name_es, igdb_id) VALUES (1, 'Crisis', 1), (4, 'Primero', 4), (5, 'Segundo', 5);
                INSERT INTO version (id, game_id, platform, kind) VALUES (10, 1, 'pc', 'original'), (40, 4, 'pc', 'original'), (50, 5, 'pc', 'original');
                """);

        Assert.Equal("done", (await f.Run(SteamApps.Enqueue(f.Db, []))).Status);

        using var after = f.Db.Open();
        Assert.Equal(["100 10", "200 40", "200 50"], after.Query<string>("SELECT app_id || ' ' || version_id FROM steam_app ORDER BY 1"));
        Assert.Equal(3, after.ExecuteScalar<long>("SELECT count(*) FROM game"));
        Assert.Equal(2, SteamApps.Count(f.Db));
    }

    /// <summary>#233: publicar Steam lleva el juego nuevo, sin las otras ediciones ni juegos sin publicar.</summary>
    [Fact]
    public async Task PublishingSteamCarriesOnlyWhatMainLacks()
    {
        await using var f = new Fixture();
        string main = f.Tmp["main"], local = f.Tmp["local"];
        using (var c = f.Db.Open())
            c.Execute("""
                INSERT INTO game (id, name_es) VALUES (1, 'Publicado');
                INSERT INTO version (id, game_id, platform, kind) VALUES (10, 1, 'pc', 'original');
                """);
        Published.Write(f.Db, main);
        using (var c = f.Db.Open())
            c.Execute("""
                UPDATE game SET name_es = 'Editado sin publicar' WHERE id = 1;
                INSERT INTO game (id, name_es) VALUES (2, 'De Steam'), (3, 'Otro pendiente');
                INSERT INTO version (id, game_id, platform, kind) VALUES (11, 1, 'pcvr', 'original'), (20, 2, 'pc', 'original'), (30, 3, 'pc', 'original');
                INSERT INTO steam_app (app_id, version_id) VALUES (70, 11), (80, 20);
                """);
        Published.Write(f.Db, local);

        var paths = Published.OnlySteam(main, local);

        var games = string.Join(' ', paths.Where(p => p != "steam.json").Select(p => File.ReadAllText(Path.Combine(local, p))));
        Assert.Contains("steam.json", paths);
        Assert.Contains("De Steam", games);
        Assert.Contains("\"id\": 11", games);
        Assert.Contains("\"Publicado\"", games);
        Assert.DoesNotContain("pendiente", games);
        Assert.DoesNotContain("Editado", games);
    }
}
