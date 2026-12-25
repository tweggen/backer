using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.IntegrationTests;

/// <summary>
/// BAK-97: what the server accepts as the name and the base path of a local
/// storage, and that storages from before stay usable.
/// </summary>
[Collection(PostgresCollection.Name)]
public class LocalStorageValidationTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string StoragesRoute = "/api/hannibal/v1/storages";
    private const string EndpointsRoute = "/api/hannibal/v1/endpoints";

    public LocalStorageValidationTests(PostgresFixture fixture) : base(fixture)
    {
    }


    [SkippableTheory]
    [InlineData("mypc", @"D:\Daten für alle\", null)]
    [InlineData("Büro PC", "/srv/data", null)]
    [InlineData("mypc", "", null)]
    [InlineData("/srv/data", "", "storage name")]
    [InlineData("d", "D:/", "storage name")]
    [InlineData("mypc", "srv/data", "base path")]
    [InlineData("mypc", "/srv/../etc", "base path")]
    [InlineData("mypc", "D:/Backup ", "base path")]
    [InlineData("TAKEN", "/srv/data", "already used")]
    public async Task ANewStorageAndARenamedOne_FollowTheSameRules(string name, string basePath, string? error)
    {
        await ArrangeAsync();
        using var client = await CreateAuthenticatedClientAsync(UniqueEmail("local-new"), Password);
        await _createdIdAsync(await _createAsync(client, "taken", "/srv/other"));

        var renamedId = await _createdIdAsync(await _createAsync(client, "to-be-renamed", ""));

        await _shouldAnswerAsync(await _changeAsync(client, renamedId, s =>
        {
            s.UriSchema = name;
            s.Host = basePath;
        }), error);

        // The name is free again for a new storage, if it was accepted at all.
        await client.DeleteAsync($"{StoragesRoute}/{renamedId}");
        await _shouldAnswerAsync(await _createAsync(client, name, basePath), error);
    }


    /// <summary>The web page used to ask for a path, and stored it as the name.</summary>
    [SkippableFact]
    public async Task AStorageWithAnUnusableName_CanBeEditedRepairedAndDeleted()
    {
        await ArrangeAsync();
        var email = UniqueEmail("local-existing");
        using var client = await CreateAuthenticatedClientAsync(email, Password);
        int id;
        await using (var context = Fixture.CreateContext())
        {
            var user = await context.Users.SingleAsync(u => u.Email == email);
            var storage = new Storage { UserId = user.Id, Technology = "local", UriSchema = "/srv/data" };
            context.Storages.Add(storage);
            await context.SaveChangesAsync();
            id = storage.Id;
        }

        await _shouldAnswerAsync(await _changeAsync(client, id, s => s.Networks = "home"), null);
        await _shouldAnswerAsync(await _changeAsync(client, id, s => s.Host = "/srv/data"), "storage name");
        await _shouldAnswerAsync(await _changeAsync(client, id, s =>
        {
            s.UriSchema = "mypc";
            s.Host = "/srv/data";
        }), null);

        (await client.GetFromJsonAsync<Storage>($"{StoragesRoute}/{id}"))!
            .Should().Match<Storage>(s => s.UriSchema == "mypc" && s.Host == "/srv/data" && s.Networks == "home");
        await _shouldAnswerAsync(await _changeAsync(client, id, s => s.Host = ""), "cannot be removed");
        (await client.DeleteAsync($"{StoragesRoute}/{id}")).IsSuccessStatusCode.Should().BeTrue();
    }


    [SkippableTheory]
    [InlineData("/srv/data", "Documents/Übung 1", null)]
    [InlineData("/srv/data", "Documents/../../etc", "must not contain")]
    [InlineData("D:/Data", @"..\Other", "must not contain")]
    [InlineData("D:/Data", "D:/Data/Documents", "must not name a drive")]
    [InlineData("", "srv/../data", null)]
    public async Task ThePathOfAnEndpoint_StaysBelowTheBasePath(string basePath, string path, string? error)
    {
        await ArrangeAsync();
        using var client = await CreateAuthenticatedClientAsync(UniqueEmail("local-endpoint"), Password);
        var storageId = await _createdIdAsync(await _createAsync(client, "mypc", basePath));

        await _shouldAnswerAsync(await client.PostAsJsonAsync(
            EndpointsRoute, new Endpoint { StorageId = storageId, Name = "new", Path = path }), error);

        await client.PostAsJsonAsync(
            EndpointsRoute, new Endpoint { StorageId = storageId, Name = "changed", Path = "Documents" });
        var changed = (await client.GetFromJsonAsync<List<Endpoint>>(EndpointsRoute))!.Single(e => e.Name == "changed");
        changed.Path = path;
        await _shouldAnswerAsync(await client.PutAsJsonAsync($"{EndpointsRoute}/{changed.Id}", changed), error);
    }


    [SkippableFact]
    public async Task NameAndBasePath_SurviveExportAndImport()
    {
        await ArrangeAsync();
        using var client = await CreateAuthenticatedClientAsync(UniqueEmail("local-porter"), Password);
        await _createdIdAsync(await _createAsync(client, "Büro PC", @"D:\Daten für alle"));
        await _createdIdAsync(await _createAsync(client, "root", ""));

        var export = await client.GetStringAsync("/api/hannibal/v1/config/export?includePasswords=false&includeInactive=false");
        var import = await client.PostAsJsonAsync("/api/hannibal/v1/config/import", new ConfigImportRequest
        {
            ConfigJson = export, MergeStrategy = MergeStrategy.ReplaceAll
        });

        (await import.Content.ReadFromJsonAsync<ImportResult>())!.StoragesCreated.Should().Be(2);
        (await client.GetFromJsonAsync<List<Storage>>(StoragesRoute))!.Select(s => (s.UriSchema, s.Host))
            .Should().BeEquivalentTo(new[] { ("Büro PC", @"D:\Daten für alle"), ("root", "") });
    }


    /// <summary>Exports from before BAK-97 have no base path.</summary>
    [SkippableFact]
    public async Task ImportingAnOlderExport_KeepsTheBasePath()
    {
        await ArrangeAsync();
        using var client = await CreateAuthenticatedClientAsync(UniqueEmail("local-older"), Password);
        var id = await _createdIdAsync(await _createAsync(client, "mypc", ""));
        var export = await client.GetStringAsync("/api/hannibal/v1/config/export?includePasswords=false&includeInactive=false");
        await _shouldAnswerAsync(await _changeAsync(client, id, s => s.Host = "D:/Backup"), null);

        var import = await client.PostAsJsonAsync("/api/hannibal/v1/config/import", new ConfigImportRequest
        {
            ConfigJson = export, MergeStrategy = MergeStrategy.UpdateExisting
        });

        (await import.Content.ReadFromJsonAsync<ImportResult>())!.StoragesUpdated.Should().Be(1);
        (await client.GetFromJsonAsync<Storage>($"{StoragesRoute}/{id}"))!.Host.Should().Be("D:/Backup");
    }


    private static Task<HttpResponseMessage> _createAsync(HttpClient client, string name, string basePath)
        => client.PostAsJsonAsync(StoragesRoute, new Storage { Technology = "local", UriSchema = name, Host = basePath });

    private static async Task<HttpResponseMessage> _changeAsync(HttpClient client, int id, Action<Storage> change)
    {
        var storage = (await client.GetFromJsonAsync<Storage>($"{StoragesRoute}/{id}"))!;
        change(storage);
        return await client.PutAsJsonAsync($"{StoragesRoute}/{id}", storage);
    }

    private static async Task<int> _createdIdAsync(HttpResponseMessage response)
        => (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CreateStorageResult>())!.Id;

    private static async Task _shouldAnswerAsync(HttpResponseMessage response, string? error)
    {
        response.StatusCode.Should().Be(error == null ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        if (error != null)
        {
            (await response.Content.ReadAsStringAsync()).Should().Contain(error);
        }
    }
}
