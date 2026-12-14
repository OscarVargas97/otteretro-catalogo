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
            var json = url == Igdb.TokenUrl ? """{ "access_token": "token", "expires_in": 3600 }"""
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
                SELECT a.app_id || ' ' || g.igdb_id || ' ' || IFNULL(a.run, '-') FROM steam_app a
                JOIN version v ON v.id = a.version_id JOIN game g ON g.id = v.game_id ORDER BY 1
                """).ToList();
        }

        Assert.Equal("done", (await f.Run(SteamApps.Enqueue(f.Db, [100, 200]))).Status);
        Assert.Equal(["100 1 -", "200 4 -", "200 5 -"], Mapped());

        // Volver a resolver no duplica y conserva el ejecutable puesto a mano.
        using (var c = f.Db.Open()) c.Execute("UPDATE steam_app SET run = 'uno.exe' WHERE version_id = (SELECT v.id FROM version v JOIN game g ON g.id = v.game_id WHERE g.igdb_id = 4)");
        Assert.Equal("done", (await f.Run(SteamApps.Enqueue(f.Db, [100, 200]))).Status);
        Assert.Equal(["100 1 -", "200 4 uno.exe", "200 5 -"], Mapped());
    }

    /// <summary>#233: publicar Steam lleva el juego nuevo, sin las otras ediciones ni juegos sin publicar; y el .exe se valida.</summary>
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

        Assert.True(SteamApps.SetRun(f.Db, 80, 20, " juego.exe "));
        Assert.False(SteamApps.SetRun(f.Db, 80, 20, "..\\fuera.exe"));
        Assert.Equal("juego.exe", SteamApps.List(f.Db).Single(l => l.AppId == 80).Run);
        SteamApps.Remove(f.Db, 80, 20);
        Assert.Single(SteamApps.List(f.Db));
    }
}
