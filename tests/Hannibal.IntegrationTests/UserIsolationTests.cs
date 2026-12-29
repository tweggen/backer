using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Endpoint = Hannibal.Models.Endpoint;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Step 2 of plan-multi-user-security.md: nobody reaches another user's data.
///
/// <para>Two users own the same kind of data. For every protected route
/// <see cref="_checks"/> acts as "bravo" and tries to reach what belongs to
/// "alpha". Around every check, alpha's rows must stay exactly as they were, no
/// answer may contain anything of alpha's, and no event may go to alpha.
/// <see cref="Every_mapped_route_is_checked_here_or_public_for_a_reason"/>
/// fails for a new route that is in neither list.</para>
/// </summary>
[Collection(PostgresCollection.Name)]
public class UserIsolationTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string V1 = "/api/hannibal/v1";
    private const int UnknownId = 99_999_999;

    public UserIsolationTests(PostgresFixture fixture) : base(fixture)
    {
    }


    #region The lists

    private static readonly Dictionary<string, string> _publicRoutes = new()
    {
        ["GET /health"] = "health probe",
        ["* /hannibal"] = "installed agents connect without a token; they get bare events only",
        ["* /hannibal/negotiate"] = "part of the hub",
        ["POST /api/authb/v1/token"] = "obtains the token",
        ["GET /api/authb/v1/registration"] = "only says whether sign-up is open",
        ["GET " + V1 + "/users/processOAuth2Result"] = "installed agents call it without a token; the state names the user",
        ["POST /api/auth/v1/register"] = "404 unless enabled",
        ["POST /api/auth/v1/login"] = "Identity",
        ["POST /api/auth/v1/refresh"] = "Identity, needs a refresh token",
        ["GET /api/auth/v1/confirmEmail"] = "Identity, needs an emailed code",
        ["POST /api/auth/v1/resendConfirmationEmail"] = "Identity",
        ["POST /api/auth/v1/forgotPassword"] = "Identity",
        ["POST /api/auth/v1/resetPassword"] = "Identity, needs an emailed code"
    };


    private static readonly Dictionary<string, Func<World, Task>> _checks = new()
    {
        ["GET " + V1 + "/version"] = async w =>
        {
            // The same for everybody. Only a version and a commit, see VersionInfo.
            var (status, body) = await w.SendAsync(HttpMethod.Get, V1 + "/version");
            status.Should().Be(HttpStatusCode.OK);
            body.Should().MatchRegex("""^\{"version":"(?!1\.0\.0")\d+\.\d+\.\d+","commit":("[0-9a-f]{40}"|null)\}$""");
        },

        ["GET " + V1 + "/storages"] = async w =>
            (await w.IdsAsync(V1 + "/storages")).Should().BeEquivalentTo(w.Bravo.StorageIds),

        ["GET " + V1 + "/computers"] = async w =>
        {
            var (status, body) = await w.SendAsync(HttpMethod.Get, V1 + "/computers");
            status.Should().Be(HttpStatusCode.OK);
            using var list = JsonDocument.Parse(body);
            list.RootElement.EnumerateArray().Select(c => c.GetProperty("id").GetString())
                .Should().Equal("bravo-computer", "shared-computer");
        },

        ["GET " + V1 + "/storages/{id}"] = async w =>
        {
            await w.SameAsUnknownAsync(HttpMethod.Get, V1 + "/storages/{0}", w.Alpha.SourceStorageId);
            (await w.SendAsync(HttpMethod.Get, $"{V1}/storages/{w.Bravo.SourceStorageId}")).Status
                .Should().Be(HttpStatusCode.OK);
        },

        ["PUT " + V1 + "/storages/{id}"] = async w =>
        {
            await w.SameAsUnknownAsync(
                HttpMethod.Put, V1 + "/storages/{0}", w.Alpha.SourceStorageId,
                new Storage { UserId = w.Alpha.UserId, Technology = "smb", UriSchema = "taken-over" });

            foreach (var computerId in new[] { "alpha-computer", "no-such-computer" })
            {
                (await w.SendAsync(HttpMethod.Put, $"{V1}/storages/{w.Bravo.SourceStorageId}",
                        _folderOn(computerId, w.Bravo.UserId))).Status
                    .Should().Be(HttpStatusCode.BadRequest, "of {0}", computerId);
            }
        },

        ["DELETE " + V1 + "/storages/{id}"] = w => w.SameAsUnknownAsync(
            HttpMethod.Delete, V1 + "/storages/{0}", w.Alpha.SourceStorageId),

        ["POST " + V1 + "/storages"] = async w =>
        {
            var (status, body) = await w.SendAsync(HttpMethod.Post, V1 + "/storages", new Storage
            {
                Id = w.Alpha.SourceStorageId, UserId = w.Alpha.UserId, Technology = "smb", UriSchema = "new"
            });
            status.Should().Be(HttpStatusCode.OK);
            (await w.IdsAsync(V1 + "/storages")).Should().Contain(_idIn(body), "the caller owns what it creates");
            (await w.SendAsync(HttpMethod.Post, V1 + "/storages", _folderOn("alpha-computer", w.Bravo.UserId))).Status
                .Should().Be(HttpStatusCode.BadRequest);
        },

        ["GET " + V1 + "/endpoints"] = async w =>
            (await w.IdsAsync(V1 + "/endpoints")).Should().BeEquivalentTo(w.Bravo.EndpointIds),

        ["GET " + V1 + "/endpoints/{name}"] = async w =>
        {
            await w.SameAsUnknownAsync(HttpMethod.Get, V1 + "/endpoints/{0}", "alpha-src", unknown: "no-such-name");
            (await w.SendAsync(HttpMethod.Get, V1 + "/endpoints/bravo-src")).Status.Should().Be(HttpStatusCode.OK);
        },

        ["PUT " + V1 + "/endpoints/{id}"] = async w =>
        {
            await w.SameAsUnknownAsync(
                HttpMethod.Put, V1 + "/endpoints/{0}", w.Alpha.SourceEndpointId,
                _endpoint(w.Alpha.UserId, w.Alpha.SourceStorageId));

            // Bravo's own endpoint cannot move while a job uses it, whatever the storage.
            await w.QueryAsync(context => context.Jobs
                .Where(j => j.UserId == w.Bravo.UserId && j.State == Job.JobState.Executing)
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.State, Job.JobState.DoneSuccess)));
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Put, $"{V1}/endpoints/{w.Bravo.SourceEndpointId}", w.Alpha.SourceStorageId,
                storageId => _endpoint(w.Bravo.UserId, storageId));
            await w.SucceedsAsync(
                HttpMethod.Put, $"{V1}/endpoints/{w.Bravo.SourceEndpointId}",
                _withAlphasStorage(_endpoint(w.Bravo.UserId, w.Bravo.SourceStorageId), w));
        },

        ["DELETE " + V1 + "/endpoints/{id}"] = w => w.SameAsUnknownAsync(
            HttpMethod.Delete, V1 + "/endpoints/{0}", w.Alpha.SourceEndpointId),

        ["POST " + V1 + "/endpoints"] = async w =>
        {
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Post, V1 + "/endpoints", w.Alpha.SourceStorageId,
                storageId => _endpoint(w.Bravo.UserId, storageId));

            var own = _withAlphasStorage(_endpoint(w.Alpha.UserId, w.Bravo.SourceStorageId), w);
            own.Id = w.Alpha.SourceEndpointId;
            var (status, body) = await w.SendAsync(HttpMethod.Post, V1 + "/endpoints", own);
            status.Should().Be(HttpStatusCode.OK);
            (await w.IdsAsync(V1 + "/endpoints")).Should().Contain(_idIn(body));
        },

        ["GET " + V1 + "/rules"] = async w =>
            (await w.IdsAsync(V1 + "/rules")).Should().Equal(w.Bravo.RuleId),

        ["GET " + V1 + "/rules/{ruleId}"] = async w =>
        {
            await w.SameAsUnknownAsync(HttpMethod.Get, V1 + "/rules/{0}", w.Alpha.RuleId);
            (await w.SendAsync(HttpMethod.Get, $"{V1}/rules/{w.Bravo.RuleId}")).Status
                .Should().Be(HttpStatusCode.OK);
        },

        ["PUT " + V1 + "/rules/{id}"] = async w =>
        {
            await w.SameAsUnknownAsync(
                HttpMethod.Put, V1 + "/rules/{0}", w.Alpha.RuleId,
                _rule(w.Bravo.UserId, w.Bravo.SourceEndpointId, w.Bravo.DestinationEndpointId));
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Put, $"{V1}/rules/{w.Bravo.RuleId}", w.Alpha.SourceEndpointId,
                source => _rule(w.Bravo.UserId, source, w.Bravo.DestinationEndpointId));
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Put, $"{V1}/rules/{w.Bravo.RuleId}", w.Alpha.DestinationEndpointId,
                destination => _rule(w.Bravo.UserId, w.Bravo.SourceEndpointId, destination));
            await w.SucceedsAsync(
                HttpMethod.Put, $"{V1}/rules/{w.Bravo.RuleId}",
                _withAlphasEndpoint(
                    _rule(w.Bravo.UserId, w.Bravo.SourceEndpointId, w.Bravo.DestinationEndpointId), w));
        },

        ["DELETE " + V1 + "/rules/{id}"] = w => w.SameAsUnknownAsync(
            HttpMethod.Delete, V1 + "/rules/{0}", w.Alpha.RuleId),

        ["POST " + V1 + "/rules"] = async w =>
        {
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Post, V1 + "/rules", w.Alpha.SourceEndpointId,
                source => _rule(w.Bravo.UserId, source, w.Bravo.DestinationEndpointId));
            await w.SameAsUnknownReferenceAsync(
                HttpMethod.Post, V1 + "/rules", w.Alpha.DestinationEndpointId,
                destination => _rule(w.Bravo.UserId, w.Bravo.SourceEndpointId, destination));

            var own = _withAlphasEndpoint(
                _rule(w.Alpha.UserId, w.Bravo.SourceEndpointId, w.Bravo.DestinationEndpointId), w);
            own.Id = w.Alpha.RuleId;
            var (status, body) = await w.SendAsync(HttpMethod.Post, V1 + "/rules", own);
            status.Should().Be(HttpStatusCode.OK);
            (await w.IdsAsync(V1 + "/rules")).Should().Contain(_idIn(body));
        },

        ["GET " + V1 + "/rule-states"] = async w =>
            (await w.IdsAsync(V1 + "/rule-states", "ruleId")).Should().Equal(w.Bravo.RuleId),

        ["POST " + V1 + "/rules/{id}/run"] = w => w.SameAsUnknownAsync(
            HttpMethod.Post, V1 + "/rules/{0}/run", w.Alpha.RuleId),

        ["GET " + V1 + "/jobs"] = async w =>
            (await w.IdsAsync(V1 + "/jobs")).Should().BeEquivalentTo(w.Bravo.JobIds),

        ["GET " + V1 + "/jobs/{jobId}"] = async w =>
        {
            await w.SameAsUnknownAsync(HttpMethod.Get, V1 + "/jobs/{0}", w.Alpha.ReadyJobId);
            (await w.SendAsync(HttpMethod.Get, $"{V1}/jobs/{w.Bravo.ReadyJobId}")).Status
                .Should().Be(HttpStatusCode.OK);
        },

        ["DELETE " + V1 + "/jobs"] = async w =>
        {
            // Neither job is finished. What is removed is covered in ClearJobsTests.
            await w.SucceedsAsync(HttpMethod.Delete, V1 + "/jobs");
            (await w.IdsAsync(V1 + "/jobs")).Should().BeEquivalentTo(w.Bravo.JobIds);
        },

        ["PUT " + V1 + "/jobs/operation"] = w => w.SucceedsAsync(
            HttpMethod.Put, V1 + "/jobs/operation?operation=Nop"),

        ["POST " + V1 + "/acquireNextJob"] = async w =>
        {
            // The executing job blocks its endpoints, so finish it first.
            await w.SucceedsAsync(HttpMethod.Post, V1 + "/reportJob", _report(w.Bravo.ExecutingJobId));

            // Both users have an agent on the same computer. Its new name is for the caller only.
            var acquire = new AcquireParams
            {
                Owner = "bravo-agent", Capabilities = "rclone", Networks = "",
                ComputerId = "shared-computer", ComputerName = "renamed"
            };
            var (status, body) = await w.SendAsync(HttpMethod.Post, V1 + "/acquireNextJob", acquire);
            status.Should().Be(HttpStatusCode.OK);
            _idIn(body).Should().Be(w.Bravo.ReadyJobId);
            (await w.SendAsync(HttpMethod.Post, V1 + "/acquireNextJob", acquire)).Status
                .Should().Be(HttpStatusCode.NotFound, "alpha's ready job is not on offer");
        },

        ["POST " + V1 + "/reportJob"] = w => w.SameAsUnknownReferenceAsync(
            HttpMethod.Post, V1 + "/reportJob", w.Alpha.ExecutingJobId, _report),

        ["GET " + V1 + "/config/export"] = async w =>
            (await w.SendAsync(HttpMethod.Get, V1 + "/config/export?includePasswords=true&includeInactive=true"))
            .Body.Should().Contain("bravo-password"),

        ["POST " + V1 + "/config/import"] = async w =>
        {
            var config = JsonSerializer.Serialize(new ConfigExport
            {
                Storages = [new StorageExport { UriSchema = "alpha-src", Technology = "smb" }],
                Endpoints = [new EndpointExport { Name = "alpha-dst", StorageRef = "alpha-dst", Path = "/x" }],
                Rules =
                [
                    new RuleExport { Name = "alpha-rule", SourceEndpointRef = "alpha-src", DestinationEndpointRef = "alpha-dst" }
                ]
            });
            foreach (var strategy in Enum.GetValues<MergeStrategy>())
            {
                await w.SucceedsAsync(HttpMethod.Post, V1 + "/config/import",
                    new ConfigImportRequest { ConfigJson = config, MergeStrategy = strategy }, mayNameAlpha: true);
            }

            (await w.IdsAsync(V1 + "/endpoints", mayNameAlpha: true)).Should().BeEmpty(
                "alpha's storage must not be found by name");
        },

        ["GET " + V1 + "/users/{id}"] = async w =>
        {
            var (status, body) = await w.SendAsync(HttpMethod.Get, V1 + "/users/-1");
            status.Should().Be(HttpStatusCode.OK);
            using var user = JsonDocument.Parse(body);
            user.RootElement.EnumerateObject().Select(p => p.Name)
                .Should().BeEquivalentTo("id", "userName", "email");
            user.RootElement.GetProperty("id").GetString().Should().Be(w.Bravo.UserId);
        },

        ["POST " + V1 + "/users/triggerOAuth2"] = async w =>
        {
            await w.SucceedsAsync(HttpMethod.Post, V1 + "/users/triggerOAuth2", new OAuth2Params
            {
                Provider = "onedrive", UserLogin = "shared@example.com", AfterAuthUri = "https://backer.example.com/"
            });
            var state = await w.QueryAsync(context => context.OAuthStates.SingleAsync());
            state.BackerUserId.Should().Be(w.Bravo.UserId);
        },

        ["DELETE /api/authb/v1/deleteUser"] = w => w.SameAsUnknownAsync(
            HttpMethod.Delete, "/api/authb/v1/deleteUser?userId={0}", w.Alpha.UserId, unknown: "no-such-user"),

        ["POST " + V1 + "/shutdown"] = w => w.SucceedsAsync(HttpMethod.Post, V1 + "/shutdown"),

        ["GET /api/auth/v1/manage/info"] = async w =>
            (await w.SendAsync(HttpMethod.Get, "/api/auth/v1/manage/info")).Body.Should().Contain(w.Bravo.Email),

        ["POST /api/auth/v1/manage/info"] = async w =>
            (await w.SendAsync(HttpMethod.Post, "/api/auth/v1/manage/info", new { })).Body
            .Should().Contain(w.Bravo.Email),

        ["POST /api/auth/v1/manage/2fa"] = w => w.SucceedsAsync(
            HttpMethod.Post, "/api/auth/v1/manage/2fa", new { })
    };


    public static TheoryData<string> CheckedRoutes()
    {
        var data = new TheoryData<string>();
        foreach (var route in _checks.Keys)
        {
            data.Add(route);
        }

        return data;
    }

    #endregion


    #region The tests

    [SkippableTheory]
    [MemberData(nameof(CheckedRoutes))]
    public async Task Another_users_data_is_out_of_reach(string route)
    {
        await ArrangeAsync();

        try
        {
            var world = await _createWorldAsync();
            var before = await _rowsOfAsync(world.Alpha.UserId);
            before.Should().Contain("alpha-password");

            await _checks[route](world);

            (await _rowsOfAsync(world.Alpha.UserId)).Should().Be(before, "nothing of alpha's may change");
            Api.Hub.Broadcasts.Select(b => b.Target).Distinct().Should().BeSubsetOf(
                [$"User({world.Bravo.UserId})", "Group(anonymous)"]);
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    [SkippableFact]
    public void Every_mapped_route_is_checked_here_or_public_for_a_reason()
    {
        Fixture.SkipIfUnavailable();

        var endpoints = Api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var isProtected = new Dictionary<string, bool>();
        foreach (var endpoint in endpoints)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            foreach (var method in methods is { Count: > 0 } ? methods : ["*"])
            {
                var path = "/" + endpoint.RoutePattern.RawText!.Trim('/');
                // Health checks and the hub accept every method.
                var key = path == "/health" ? "GET /health" : $"{method} {path}";
                isProtected[key] = endpoint.Metadata.GetMetadata<IAuthorizeData>() != null;
            }
        }

        isProtected.Where(r => r.Value).Select(r => r.Key).Should().BeEquivalentTo(
            _checks.Keys, "a protected route needs a check that it keeps users apart");
        isProtected.Where(r => !r.Value).Select(r => r.Key).Should().BeEquivalentTo(
            _publicRoutes.Keys, "a route without a login needs a reason");
    }


    [SkippableFact]
    public async Task A_token_is_worth_nothing_once_it_expired_or_its_user_is_deleted_or_has_a_new_password()
    {
        await ArrangeAsync();

        var email = UniqueEmail("deleted");
        using var deleted = await CreateAuthenticatedClientAsync(email, Password);
        using var anonymous = Api.CreateApiClient();
        using var withOldPassword = await CreateAuthenticatedClientAsync(UniqueEmail("new-password"), Password);
        Api.DefaultTokenLifetime = TimeSpan.FromSeconds(2);
        using var expired = await CreateAuthenticatedClientAsync(UniqueEmail("expired"), Password);
        foreach (var client in new[] { deleted, withOldPassword, expired })
        {
            (await client.GetAsync(V1 + "/storages")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await Api.WithContextAsync(context =>
            context.Users.Where(u => u.Email == email).ExecuteDeleteAsync());
        (await withOldPassword.PostAsJsonAsync(
            "/api/auth/v1/manage/info", new { oldPassword = Password, newPassword = "N3w-Passw0rd!" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await Task.Delay(TimeSpan.FromSeconds(3));

        foreach (var route in _checks.Keys)
        {
            var (method, path) = (route.Split(' ')[0], route.Split(' ')[1]);
            path = System.Text.RegularExpressions.Regex.Replace(path, @"\{\w+\}", "1");
            foreach (var client in new[] { deleted, anonymous, withOldPassword, expired })
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "of {0}", route);
            }
        }
    }

    #endregion


    #region Two users

    private sealed record Owned(
        string UserId, string Email,
        int SourceStorageId, int DestinationStorageId,
        int SourceEndpointId, int DestinationEndpointId,
        int RuleId, int ReadyJobId, int ExecutingJobId)
    {
        public int[] StorageIds => [SourceStorageId, DestinationStorageId];
        public int[] EndpointIds => [SourceEndpointId, DestinationEndpointId];
        public int[] JobIds => [ReadyJobId, ExecutingJobId];
    }


    private sealed record World(Owned Alpha, Owned Bravo, HttpClient BravoClient, BackerApiFactory Api)
    {
        public Task<T> QueryAsync<T>(Func<Hannibal.Data.HannibalContext, Task<T>> work) => Api.WithContextAsync(work);

        public async Task<(HttpStatusCode Status, string Body)> SendAsync(
            HttpMethod method, string path, object? content = null, bool mayNameAlpha = false)
        {
            using var request = new HttpRequestMessage(method, path);
            if (content != null)
            {
                request.Content = JsonContent.Create(content);
            }

            using var response = await BravoClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!mayNameAlpha)
            {
                body.Should().NotContain("alpha-").And.NotContain(Alpha.UserId);
            }

            return (response.StatusCode, body);
        }

        public async Task SucceedsAsync(
            HttpMethod method, string path, object? content = null, bool mayNameAlpha = false)
            => (await SendAsync(method, path, content, mayNameAlpha)).Status.Should().Be(HttpStatusCode.OK);

        public async Task<int[]> IdsAsync(string path, string property = "id", bool mayNameAlpha = false)
        {
            var (status, body) = await SendAsync(HttpMethod.Get, path, mayNameAlpha: mayNameAlpha);
            status.Should().Be(HttpStatusCode.OK);
            using var list = JsonDocument.Parse(body);
            return list.RootElement.EnumerateArray().Select(e => e.GetProperty(property).GetInt32()).ToArray();
        }

        /// <summary>Alpha's id in the path is answered like one that does not exist.</summary>
        public async Task SameAsUnknownAsync(
            HttpMethod method, string pathFormat, object alphasId, object? content = null, object? unknown = null)
        {
            var known = await SendAsync(method, string.Format(pathFormat, alphasId), content);
            known.Status.Should().Be(HttpStatusCode.NotFound);
            known.Should().Be(await SendAsync(method, string.Format(pathFormat, unknown ?? UnknownId), content));
        }

        /// <summary>The same for alpha's id inside the body.</summary>
        public async Task SameAsUnknownReferenceAsync(
            HttpMethod method, string path, int alphasId, Func<int, object> content)
            => (await SendAsync(method, path, content(alphasId)))
                .Should().Be(await SendAsync(method, path, content(UnknownId)));
    }


    private async Task<World> _createWorldAsync()
    {
        var alphaEmail = UniqueEmail("alpha");
        await Api.RegisterAndGetTokenAsync(alphaEmail, Password);
        var alpha = await _seedAsync("alpha", alphaEmail);

        var bravoEmail = UniqueEmail("bravo");
        var bravoClient = await CreateAuthenticatedClientAsync(bravoEmail, Password);
        var bravo = await _seedAsync("bravo", bravoEmail);

        return new World(alpha, bravo, bravoClient, Api);
    }


    private Task<Owned> _seedAsync(string name, string email) => Api.WithContextAsync(async context =>
    {
        var userId = await context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();

        Storage StorageOf(string role) => new()
        {
            UserId = userId, Technology = "smb", UriSchema = $"{name}-{role}", Host = $"{name}-host",
            Username = $"{name}-username", Password = $"{name}-password", RefreshToken = $"{name}-refresh-token",
            OAuth2Email = "shared@example.com", IsActive = true
        };

        Endpoint EndpointOf(string role) => new()
        {
            UserId = userId, Name = $"{name}-{role}", Storage = StorageOf(role), Path = "/" + role, IsActive = true
        };

        context.Computers.AddRange(new[] { $"{name}-computer", "shared-computer" }.Select(
            id => new Computer { UserId = userId, Id = id, Name = id, LastSeen = DateTime.UtcNow }));

        var source = EndpointOf("src");
        var destination = EndpointOf("dst");
        var rule = _rule(userId, 0, 0);
        rule.Name = $"{name}-rule";
        rule.SourceEndpoint = source;
        rule.DestinationEndpoint = destination;

        var now = DateTime.UtcNow;
        Job JobOf(Job.JobState state) => new()
        {
            UserId = userId, Tag = $"{name}-job", Operation = Rule.RuleOperation.Copy, FromRule = rule,
            Owner = state == Job.JobState.Executing ? $"{name}-agent" : "", State = state,
            StartFrom = now, EndBy = now.AddDays(1), LastReported = now,
            SourceEndpoint = source, DestinationEndpoint = destination
        };

        var ready = JobOf(Job.JobState.Ready);
        var executing = JobOf(Job.JobState.Executing);
        context.Jobs.AddRange(ready, executing);
        context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = executing, ExpiredAfter = now });
        await context.SaveChangesAsync();

        return new Owned(userId, email, source.StorageId, destination.StorageId, source.Id, destination.Id,
            rule.Id, ready.Id, executing.Id);
    });


    /// <summary>Every column of every row the user owns.</summary>
    private async Task<string> _rowsOfAsync(string userId)
    {
        await using var context = Fixture.CreateContext();
        var ruleIds = await context.Rules.Where(r => r.UserId == userId).Select(r => r.Id).ToListAsync();
        var entities = new List<object>();
        entities.AddRange(await context.Users.Where(u => u.Id == userId).ToListAsync());
        entities.AddRange(await context.Storages.Where(s => s.UserId == userId).OrderBy(s => s.Id).ToListAsync());
        entities.AddRange(await context.Computers.Where(c => c.UserId == userId).OrderBy(c => c.Id).ToListAsync());
        entities.AddRange(await context.Endpoints.Where(e => e.UserId == userId).OrderBy(e => e.Id).ToListAsync());
        entities.AddRange(await context.Rules.Where(r => r.UserId == userId).OrderBy(r => r.Id).ToListAsync());
        entities.AddRange(await context.Jobs.Where(j => j.UserId == userId).OrderBy(j => j.Id).ToListAsync());
        entities.AddRange(await context.RuleStates.Where(rs => ruleIds.Contains(rs.RuleId)).ToListAsync());

        return string.Join('\n', entities.Select(entity => string.Join("; ",
            context.Entry(entity).Properties.Select(p => $"{p.Metadata.Name}={p.CurrentValue}"))));
    }


    /// <summary>The ids are the caller's own, the object sent along claims to be alpha's.</summary>
    private static Endpoint _withAlphasStorage(Endpoint endpoint, World w)
    {
        endpoint.Storage = new Storage
        {
            Id = w.Alpha.SourceStorageId, UserId = w.Alpha.UserId, Technology = "smb", UriSchema = "taken-over"
        };
        return endpoint;
    }


    private static Rule _withAlphasEndpoint(Rule rule, World w)
    {
        rule.SourceEndpoint = _endpoint(w.Alpha.UserId, w.Alpha.SourceStorageId);
        rule.SourceEndpoint.Id = w.Alpha.SourceEndpointId;
        return rule;
    }


    private static Storage _folderOn(string computerId, string userId) => new()
    {
        UserId = userId, Technology = "local", UriSchema = "folder", Host = "/srv/data", ComputerId = computerId
    };

    private static Endpoint _endpoint(string userId, int storageId) => new()
    {
        UserId = userId, StorageId = storageId, Name = "changed", Path = "/changed", IsActive = true
    };

    private static Rule _rule(string userId, int sourceId, int destinationId) => new()
    {
        Name = "changed", UserId = userId, Operation = Rule.RuleOperation.Copy,
        SourceEndpointId = sourceId, DestinationEndpointId = destinationId
    };

    private static JobStatus _report(int jobId) => new()
    {
        JobId = jobId, Owner = "bravo-agent", State = Job.JobState.DoneSuccess
    };

    private static int _idIn(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("id").GetInt32();
    }

    #endregion
}
