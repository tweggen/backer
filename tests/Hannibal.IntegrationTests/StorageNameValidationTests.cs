using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.IntegrationTests;

/// <summary>
/// BAK-117: the names of storages other than local ones, which have their own tests
/// (<see cref="LocalStorageValidationTests"/>).
/// </summary>
[Collection(PostgresCollection.Name)]
public class StorageNameValidationTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string StoragesRoute = "/api/hannibal/v1/storages";

    public StorageNameValidationTests(PostgresFixture fixture) : base(fixture)
    {
    }


    [SkippableTheory]
    [InlineData("onedrive", "Annas OneDrive", null)]
    [InlineData("onedrive", "", "must not be empty")]
    [InlineData("dropbox", "/Backups", "not a folder")]
    [InlineData("googledrive", "d", "longer than one letter")]
    [InlineData("nextcloud", "cloud ", "end with a space")]
    [InlineData("smb", "TAKEN", "already used")]
    [InlineData("git", "GitHub", "lower case")]
    public async Task ANewStorageAndARenamedOne_FollowTheSameRules(string technology, string name, string? error)
    {
        await ArrangeAsync();
        var (client, _) = await _newUserAsync("name");
        await _shouldAnswerAsync(await _createAsync(client, "onedrive", "taken"), null);
        await _shouldAnswerAsync(await _createAsync(client, technology, "to-be-renamed"), null);
        var renamed = (await _storagesAsync(client)).Single(s => s.UriSchema == "to-be-renamed");

        renamed.UriSchema = name;
        await _shouldAnswerAsync(await client.PutAsJsonAsync($"{StoragesRoute}/{renamed.Id}", renamed), error);

        // The name is free again for a new storage, if it was accepted at all.
        await client.DeleteAsync($"{StoragesRoute}/{renamed.Id}");
        await _shouldAnswerAsync(await _createAsync(client, technology, name), error);

        // Another user may use the same names.
        var (other, _) = await _newUserAsync("name-other");
        await _shouldAnswerAsync(await _createAsync(other, "onedrive", "taken"), null);
    }


    /// <summary>The web page did not ask for a name, so there are storages without one, even two of them.</summary>
    [SkippableFact]
    public async Task AStorageWithoutAName_GetsNewTokensAndCanBeRenamed()
    {
        await ArrangeAsync();
        var (client, userId) = await _newUserAsync("nameless");
        await using (var context = Fixture.CreateContext())
        {
            context.Storages.AddRange(
                new Storage { UserId = userId, Technology = "onedrive" },
                new Storage { UserId = userId, Technology = "dropbox" });
            await context.SaveChangesAsync();
        }

        var storage = (await _storagesAsync(client)).Single(s => s.Technology == "onedrive");
        storage.AccessToken = "new-token";
        await _shouldAnswerAsync(await client.PutAsJsonAsync($"{StoragesRoute}/{storage.Id}", storage), null);
        Api.Hub.BroadcastsOf("StorageReauthenticated").Should().OnlyContain(b => Equals(b.Args.Single(), ""));

        storage.UriSchema = "my-onedrive";
        await _shouldAnswerAsync(await client.PutAsJsonAsync($"{StoragesRoute}/{storage.Id}", storage), null);

        (await _storagesAsync(client)).Single(s => s.Technology == "onedrive")
            .Should().Match<Storage>(s => s.UriSchema == "my-onedrive" && s.AccessToken == "new-token");
        // The agents have to start rclone with the new name.
        var broadcasts = Api.Hub.BroadcastsOf("StorageReauthenticated");
        broadcasts.Should().Contain(b => Equals(b.Args.Single(), "my-onedrive"));

        storage.Networks = "home";
        await _shouldAnswerAsync(await client.PutAsJsonAsync($"{StoragesRoute}/{storage.Id}", storage), null);
        Api.Hub.BroadcastsOf("StorageReauthenticated").Should().HaveSameCount(broadcasts);
    }


    /// <summary>Everything is deleted before such an import, so it must be refused as a whole.</summary>
    [SkippableTheory]
    [InlineData("", "dropbox", "without a name")]
    [InlineData(null, "dropbox", "without a name")]
    [InlineData("/Backups", "dropbox", "not a folder")]
    [InlineData("cloud", "CLOUD", "two storages")]
    public async Task AnImportWithAnUnusableName_ChangesNothing(string? first, string second, string error)
    {
        await ArrangeAsync();
        var (client, _) = await _newUserAsync("name-import");
        await _shouldAnswerAsync(await _createAsync(client, "onedrive", "existing"), null);

        var answer = await _importAsync(client, MergeStrategy.ReplaceAll,
            new StorageExport { UriSchema = first!, Technology = "onedrive" },
            new StorageExport { UriSchema = second, Technology = "dropbox" });

        answer.Should().Contain(error);
        (await _storagesAsync(client)).Select(s => s.UriSchema).Should().Equal("existing");
    }


    /// <summary>
    /// The storage would keep its tokens and its endpoints, but become one of another type.
    /// </summary>
    [SkippableTheory]
    [InlineData("", "dropbox", "without a name")]
    [InlineData("cloud", "dropbox", "not clear")]
    [InlineData("cloud", "git", "not clear")]
    [InlineData("twice", "onedrive", "not clear")]
    public async Task AnImport_DoesNotOverwriteAnotherStorage(string name, string technology, string error)
    {
        await ArrangeAsync();
        var (client, userId) = await _newUserAsync("name-overwrite");
        await using (var context = Fixture.CreateContext())
        {
            context.Storages.AddRange(new[] { "", "cloud", "twice", "twice" }.Select(
                existing => new Storage { UserId = userId, Technology = "onedrive", UriSchema = existing }));
            await context.SaveChangesAsync();
        }

        var answer = await _importAsync(client, MergeStrategy.UpdateExisting,
            new StorageExport { UriSchema = name, Technology = technology, OAuth2Email = "other@example.com" });

        answer.Should().Contain(error);
        (await _storagesAsync(client)).Should().HaveCount(4)
            .And.OnlyContain(s => s.Technology == "onedrive" && s.OAuth2Email == "");
    }


    /// <summary>The storages may be missing in the file, when somebody has edited it.</summary>
    [SkippableTheory]
    [InlineData("", false)]
    [InlineData("cloud", true)]
    public async Task AnImportedEndpoint_NeedsOneStorageOfThatName(string storageName, bool isAccepted)
    {
        await ArrangeAsync();
        var (client, userId) = await _newUserAsync("name-endpoint");
        await using (var context = Fixture.CreateContext())
        {
            context.Storages.AddRange(new[] { "", "", "cloud" }.Select(
                existing => new Storage { UserId = userId, Technology = "onedrive", UriSchema = existing }));
            await context.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync("/api/hannibal/v1/config/import", new ConfigImportRequest
        {
            ConfigJson = JsonSerializer.Serialize(new ConfigExport
            {
                Endpoints = [new EndpointExport { Name = "pictures", Path = "Pictures", StorageRef = storageName }]
            }),
            MergeStrategy = MergeStrategy.UpdateExisting
        });

        var result = (await response.Content.ReadFromJsonAsync<ImportResult>())!;
        result.EndpointsCreated.Should().Be(isAccepted ? 1 : 0);
        result.Errors.Should().HaveCount(isAccepted ? 0 : 1);
    }


    private async Task<(HttpClient Client, string UserId)> _newUserAsync(string name)
    {
        var email = UniqueEmail(name);
        var client = await CreateAuthenticatedClientAsync(email, Password);
        await using var context = Fixture.CreateContext();
        return (client, (await context.Users.SingleAsync(u => u.Email == email)).Id);
    }

    private static async Task<string> _importAsync(
        HttpClient client, MergeStrategy strategy, params StorageExport[] storages)
    {
        var response = await client.PostAsJsonAsync("/api/hannibal/v1/config/import", new ConfigImportRequest
        {
            ConfigJson = JsonSerializer.Serialize(new ConfigExport { Storages = [..storages] }),
            MergeStrategy = strategy
        });
        return await response.Content.ReadAsStringAsync();
    }

    private static Task<HttpResponseMessage> _createAsync(HttpClient client, string technology, string name)
        => client.PostAsJsonAsync(StoragesRoute, new Storage
        {
            Technology = technology, UriSchema = name, Host = technology == "git" ? "https://github.com/" : ""
        });

    private static async Task<List<Storage>> _storagesAsync(HttpClient client)
        => (await client.GetFromJsonAsync<List<Storage>>(StoragesRoute))!;

    private static async Task _shouldAnswerAsync(HttpResponseMessage response, string? error)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(error == null ? HttpStatusCode.OK : HttpStatusCode.BadRequest, body);
        if (error != null)
        {
            body.Should().Contain(error);
        }
    }
}
