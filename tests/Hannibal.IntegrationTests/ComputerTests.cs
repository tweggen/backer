using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Step 1 of plan-computers.md: a storage that is a folder belongs to a computer, and only
/// the agent of that computer gets its jobs.
/// </summary>
[Collection(PostgresCollection.Name)]
public class ComputerTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string V1 = "/api/hannibal/v1";
    private const string InUse = "A job is using this storage";

    public ComputerTests(PostgresFixture fixture) : base(fixture)
    {
    }


    #region Who gets a job (gates 1.1 and 1.2)

    /// <summary>
    /// The table of the plan, with the folder as source and as destination. The other side
    /// is reached over the network.
    /// </summary>
    [SkippableTheory]
    // The storage has a computer.
    [InlineData("pc", "pc", true, true)]
    [InlineData("pc", "laptop", true, false)]
    [InlineData("pc", null, true, false)]
    // It has none. An agent with an id makes its computer known by asking, also with its very first request.
    [InlineData(null, "pc", false, false)]
    [InlineData(null, "pc", true, false)]
    [InlineData(null, null, true, false)]
    [InlineData(null, null, false, true)]
    [InlineData(null, "", false, true)]
    public Task Only_the_computer_of_a_folder_gets_its_jobs(
        string? computerOfStorage, string? computerOfAgent, bool isAnyKnown, bool expected) => _runAsync(async world =>
    {
        (string Technology, string Host, string Network, string NetworkHost)[] kinds =
        [
            ("local", "/srv/data", "smb", "nas"),
            ("local", "", "onedrive", ""),
            ("git", "/srv/git", "git", "https://github.com/"),
            // Not a complete path for a server on Linux.
            ("git", "D:/git", "git", "https://github.com/")
        ];

        foreach (var kind in kinds)
        {
            foreach (var isSource in new[] { true, false })
            {
                await Fixture.ResetAsync();
                if (isAnyKnown)
                {
                    await _addComputersAsync(world.UserId, "pc", "laptop");
                }

                var folder = _storage(world.UserId, kind.Technology, kind.Host, computerOfStorage);
                var network = _storage(world.UserId, kind.Network, kind.NetworkHost);
                await _addJobAsync(world.UserId, isSource ? folder : network, isSource ? network : folder);

                (await _acquireAsync(world.Client, computerOfAgent)).StatusCode.Should().Be(
                    expected ? HttpStatusCode.OK : HttpStatusCode.NotFound, "of {0}, source: {1}", kind, isSource);
            }
        }
    });


    [SkippableTheory]
    [InlineData("pc", "pc", "pc", true)]
    [InlineData("pc", "laptop", "pc", false)]
    [InlineData("pc", "laptop", "laptop", false)]
    [InlineData("pc", null, "pc", false)]
    public Task Both_folders_have_to_allow_it(
        string source, string? destination, string agent, bool expected) => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        await _addJobAsync(world.UserId, _storage(world.UserId, "local", "/a", source),
            _storage(world.UserId, "local", "/b", destination));

        (await _acquireAsync(world.Client, agent)).StatusCode
            .Should().Be(expected ? HttpStatusCode.OK : HttpStatusCode.NotFound);
    });


    [SkippableTheory]
    [InlineData("onedrive", "")]
    [InlineData("smb", "nas")]
    [InlineData("nextcloud", "cloud.example.com")]
    [InlineData("git", "https://github.com/")]
    public Task Jobs_over_the_network_go_to_every_agent(string technology, string host) => _runAsync(async world =>
    {
        foreach (var agent in new[] { null, "pc", "laptop", null })
        {
            await _addJobAsync(world.UserId, _storage(world.UserId, technology, host), _storage(world.UserId, technology, host));
            (await _acquireAsync(world.Client, agent)).StatusCode.Should().Be(HttpStatusCode.OK, "of agent {0}", agent);
        }
    });

    #endregion


    #region The known computers (gate 1.3)

    [SkippableFact]
    public Task An_agent_makes_its_computer_known_by_asking_for_a_job() => _runAsync(async world =>
    {
        await _acquireAsync(world.Client, null);
        (await _computersAsync(world)).Should().BeEmpty("an old agent sends no id");

        await _acquireAsync(world.Client, "pc", "Desk");
        var first = (await _computersAsync(world)).Should().ContainSingle().Subject;
        first.Should().Match<Computer>(c => c.Id == "pc" && c.Name == "Desk");
        first.LastSeen.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(30));

        await _acquireAsync(world.Client, "pc", "Desk");
        (await _computersAsync(world)).Single().LastSeen.Should().Be(first.LastSeen, "it is written once an hour at most");

        await _acquireAsync(world.Client, "pc", "Attic");
        (await _computersAsync(world)).Single().Name.Should().Be("Attic");

        await _writeAsync(context => context.Computers.ExecuteUpdateAsync(
            set => set.SetProperty(c => c.LastSeen, DateTime.UtcNow.AddMinutes(-61))));
        await _acquireAsync(world.Client, "pc", "Attic");
        (await _computersAsync(world)).Single().LastSeen.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(30));
    });


    [SkippableFact]
    public Task An_agent_that_asks_twice_at_once_is_there_once() => _runAsync(async world =>
    {
        for (var round = 0; round < 10; round++)
        {
            var id = $"pc-{round}";
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _acquireAsync(world.Client, id)));
            answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.NotFound);
        }

        (await _computersAsync(world)).Should().HaveCount(10);
    });

    #endregion


    #region Choosing and changing it (gates 1.2, 1.5 and 1.6)

    [SkippableFact]
    public Task The_waiting_job_starts_once_the_computer_is_chosen() => _runAsync(async world =>
    {
        var jobId = await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data"), _storage(world.UserId, "smb", "nas"));
        (await _acquireAsync(world.Client, "pc")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        Api.Hub.Clear();
        (await _changeAsync(world, "local", s => s.ComputerId = "pc")).Should().BeNull();
        Api.Hub.BroadcastsOf("NewJobAvailable").Should().NotBeEmpty("the agent should not have to wait for its next look");

        var job = await (await _acquireAsync(world.Client, "pc")).Content.ReadFromJsonAsync<Job>();
        job!.Id.Should().Be(jobId);
    });


    /// <summary>Old agents write back whole storages, for instance after refreshing a token.</summary>
    [SkippableFact]
    public Task A_request_without_the_field_keeps_the_computer() => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        await _addStoragesAsync(_storage(world.UserId, "local", "/srv/data", "pc"));

        foreach (var nothing in new[] { null, "" })
        {
            (await _changeAsync(world, "local", s => (s.ComputerId, s.Networks) = (nothing, "home"))).Should().BeNull();
            (await _storageAsync("local")).Should().Match<Storage>(s => s.ComputerId == "pc" && s.Networks == "home");
        }

        (await _changeAsync(world, "local", s => s.ComputerId = "unknown")).Should().Contain("not known");
        (await _changeAsync(world, "local", s => s.ComputerId = "laptop")).Should().BeNull();
        (await _storageAsync("local")).ComputerId.Should().Be("laptop");
    });


    [SkippableFact]
    public Task Only_a_storage_in_a_folder_has_a_computer() => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc");

        async Task<string?> CreateAsync(string technology, string host)
        {
            var storage = _storage("", technology, host, "pc");
            (await world.Client.PostAsJsonAsync(V1 + "/storages", storage)).StatusCode.Should().Be(HttpStatusCode.OK);
            return (await _storageAsync(technology)).ComputerId;
        }

        (await CreateAsync("smb", "nas")).Should().BeNull();
        (await CreateAsync("local", "/srv/data")).Should().Be("pc");
        // Chosen with a server on Linux for an agent on Windows.
        (await CreateAsync("git", "D:/git")).Should().Be("pc");

        (await _changeAsync(world, "git", s => s.Host = "https://github.com/")).Should().BeNull();
        (await _storageAsync("git")).ComputerId.Should().BeNull();
        (await _changeAsync(world, "git", s => s.Host = "D:/git")).Should().BeNull();
        (await _storageAsync("git")).ComputerId.Should().BeNull("nobody has said that it is the same folder");
        (await _changeAsync(world, "git", s => s.ComputerId = "pc")).Should().BeNull();
        (await _storageAsync("git")).ComputerId.Should().Be("pc");

        var refused = await world.Client.PostAsJsonAsync(V1 + "/storages", _storage("", "local", "/srv", "unknown"));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    });


    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task The_computer_stays_while_a_job_uses_the_storage(bool isSource) => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        var folder = _storage(world.UserId, "git", "/srv/git", "pc");
        var other = _storage(world.UserId, "git", "https://github.com/");
        other.UriSchema = "forge";
        var jobId = await _addJobAsync(world.UserId, isSource ? folder : other, isSource ? other : folder);
        (await _acquireAsync(world.Client, "pc")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await _changeAsync(world, "git", s => s.ComputerId = "laptop")).Should().Contain(InUse);
        (await _changeAsync(world, "git", s => s.Host = "https://github.com/")).Should().Contain(InUse);
        (await _changeAsync(world, "forge", s => s.Host = "/srv/forge")).Should().Contain(InUse);
        (await _changeAsync(world, "git", s => s.Networks = "home")).Should().BeNull();
        (await _storageAsync("git")).Should().Match<Storage>(
            s => s.ComputerId == "pc" && s.Host == "/srv/git" && s.Networks == "home");

        (await _reportAsync(world.Client, jobId, Job.JobState.DoneSuccess)).Should().Be(0);
        (await _changeAsync(world, "git", s => s.ComputerId = "laptop")).Should().BeNull();
        (await _storageAsync("git")).ComputerId.Should().Be("laptop");
    });


    [SkippableTheory]
    [InlineData(Job.JobState.Executing)]
    [InlineData(Job.JobState.DoneFailure)]
    [InlineData(Job.JobState.DoneSuccess)]
    public Task An_agent_that_was_silent_has_to_stop_after_the_change(Job.JobState reported) => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        var jobId = await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data", "pc"), _storage(world.UserId, "smb", "nas"));

        async Task FallSilentAsync()
        {
            await _writeAsync(context => context.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(set => set
                .SetProperty(j => j.State, Job.JobState.DoneFailure).SetProperty(j => j.Owner, Owner)));
        }

        await FallSilentAsync();
        (await _changeAsync(world, "local", s => s.Networks = "home")).Should().BeNull();
        (await _reportAsync(world.Client, jobId, Job.JobState.Executing)).Should().Be(0, "nothing has moved");

        await FallSilentAsync();
        (await _changeAsync(world, "local", s => s.ComputerId = "laptop")).Should().BeNull();
        (await _reportAsync(world.Client, jobId, reported)).Should().Be(-1);
        (await _readAsync(context => context.Jobs.SingleAsync(j => j.Id == jobId))).State
            .Should().Be(Job.JobState.DoneFailure);
    });


    /// <summary>Whatever comes first: no agent works on a folder of another computer.</summary>
    [SkippableFact]
    public Task A_change_while_the_agent_takes_the_job_is_refused_or_comes_first() => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        var jobId = await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data", "pc"), _storage(world.UserId, "smb", "nas"));

        for (var round = 0; round < 30; round++)
        {
            await _writeAsync(async context =>
            {
                await context.Jobs.ExecuteUpdateAsync(set => set
                    .SetProperty(j => j.State, Job.JobState.Ready).SetProperty(j => j.Owner, ""));
                await context.Storages.Where(s => s.Technology == "local")
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.ComputerId, "pc"));
            });

            var acquiring = _acquireAsync(world.Client, "pc");
            await Task.Delay(round % 6);
            await Task.WhenAll(acquiring, _changeAsync(world, "local", s => s.ComputerId = "laptop"));

            var isTaken = (await _readAsync(context => context.Jobs.SingleAsync(j => j.Id == jobId))).State
                          == Job.JobState.Executing;
            (await _storageAsync("local")).ComputerId.Should().Be(isTaken ? "pc" : "laptop", "this is round {0}", round);
        }
    });

    #endregion


    #region Export and import (gates 1.5 and 1.6)

    [SkippableTheory]
    [InlineData(MergeStrategy.UpdateExisting, "laptop", "laptop")]
    [InlineData(MergeStrategy.UpdateExisting, "unknown", "pc")]
    [InlineData(MergeStrategy.UpdateExisting, null, "pc")]
    [InlineData(MergeStrategy.SkipExisting, "laptop", "pc")]
    [InlineData(MergeStrategy.ReplaceAll, "laptop", "laptop")]
    [InlineData(MergeStrategy.ReplaceAll, "unknown", null)]
    [InlineData(MergeStrategy.ReplaceAll, null, null)]
    public Task An_import_only_sets_a_computer_that_is_known(
        MergeStrategy strategy, string? imported, string? expected) => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        await _addStoragesAsync(
            _storage(world.UserId, "local", "/srv/data", "pc"), _storage(world.UserId, "smb", "nas"));

        var config = await _exportAsync(world.Client);
        config.Storages.Single(s => s.Technology == "local").ComputerId.Should().Be("pc");
        foreach (var storage in config.Storages)
        {
            storage.ComputerId = imported;
        }

        (await _importAsync(world.Client, config, strategy)).Errors.Should().BeEmpty();
        (await _storageAsync("local")).ComputerId.Should().Be(expected);
        (await _storageAsync("smb")).ComputerId.Should().BeNull();
        (await _computersAsync(world)).Should().HaveCount(2);
    });


    [SkippableFact]
    public Task An_import_does_not_change_the_computer_of_a_storage_in_use() => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        var jobId = await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data", "pc"), _storage(world.UserId, "smb", "nas"));
        var config = await _exportAsync(world.Client);
        config.Storages.Single(s => s.Technology == "local").ComputerId = "laptop";

        await _acquireAsync(world.Client, "pc");
        (await _importAsync(world.Client, config, MergeStrategy.UpdateExisting)).Warnings
            .Should().ContainSingle(w => w.Contains("in use"));
        (await _storageAsync("local")).ComputerId.Should().Be("pc");

        await _reportAsync(world.Client, jobId, Job.JobState.DoneSuccess);
        (await _importAsync(world.Client, config, MergeStrategy.UpdateExisting)).Warnings.Should().BeEmpty();
        (await _storageAsync("local")).ComputerId.Should().Be("laptop");
    });

    #endregion


    #region Users and the database (gates 1.4)

    [SkippableFact]
    public Task The_database_refuses_the_computer_of_another_user() => _runAsync(async world =>
    {
        await _addComputersAsync("somebody-else", "theirs");
        await _addComputersAsync(world.UserId, "pc");

        await _addStoragesAsync(_storage(world.UserId, "local", "/a", "pc"));
        var adding = () => _addStoragesAsync(_storage(world.UserId, "local", "/b", "theirs"));

        await adding.Should().ThrowAsync<DbUpdateException>();
    });


    /// <summary>Or the first updated agent of one user would pause the backups of all the others.</summary>
    [SkippableFact]
    public Task The_computer_of_another_user_changes_nothing() => _runAsync(async world =>
    {
        await _addComputersAsync("somebody-else", "theirs");
        await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data"), _storage(world.UserId, "smb", "nas"));

        var state = await _stateAsync(world);
        state.StoragesWithoutComputer.Should().BeEmpty();
        await _shouldRefuseToRunAsync(world, state.RuleId, "already waiting or running");
        (await _acquireAsync(world.Client, null)).StatusCode.Should().Be(HttpStatusCode.OK);
    });

    #endregion


    #region What people see (gate 1.8, the server's part)

    [SkippableFact]
    public Task A_rule_says_that_its_storage_needs_a_computer() => _runAsync(async world =>
    {
        await _addJobAsync(world.UserId,
            _storage(world.UserId, "local", "/srv/data"), _storage(world.UserId, "smb", "nas"));
        var ruleId = (await _stateAsync(world)).RuleId;
        (await _stateAsync(world)).StoragesWithoutComputer.Should().BeEmpty("old agents still do it");

        await _acquireAsync(world.Client, "pc");
        (await _stateAsync(world)).Should().Match<RuleStateDto>(
            s => s.StoragesWithoutComputer.Single() == "local" && !s.IsBetweenComputers);
        await _shouldRefuseToRunAsync(world, ruleId, "choose the computer of “local”");

        await _changeAsync(world, "local", s => s.ComputerId = "pc");
        (await _stateAsync(world)).StoragesWithoutComputer.Should().BeEmpty();
    });


    [SkippableFact]
    public Task A_rule_between_two_computers_says_that_nobody_can_run_it() => _runAsync(async world =>
    {
        await _addComputersAsync(world.UserId, "pc", "laptop");
        var destination = _storage(world.UserId, "local", "/b", "laptop");
        destination.UriSchema = "other";
        await _addJobAsync(world.UserId, _storage(world.UserId, "local", "/a", "pc"), destination);

        var state = await _stateAsync(world);
        state.IsBetweenComputers.Should().BeTrue();
        await _shouldRefuseToRunAsync(world, state.RuleId, "two different computers");

        await _changeAsync(world, "other", s => s.ComputerId = "pc");
        (await _stateAsync(world)).IsBetweenComputers.Should().BeFalse();
    });

    #endregion


    #region Helpers

    private const string Owner = "an-agent";

    private sealed record World(HttpClient Client, string UserId);

    private async Task _runAsync(Func<World, Task> test)
    {
        await ArrangeAsync();
        try
        {
            var email = UniqueEmail("computers");
            using var client = await CreateAuthenticatedClientAsync(email, Password);
            var userId = await _readAsync(context => context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync());
            await test(new World(client, userId));
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }

    private async Task<T> _readAsync<T>(Func<Hannibal.Data.HannibalContext, Task<T>> read)
    {
        await using var context = Fixture.CreateContext();
        return await read(context);
    }

    private async Task _writeAsync(Func<Hannibal.Data.HannibalContext, Task> write)
    {
        await using var context = Fixture.CreateContext();
        await write(context);
    }

    private Task _addComputersAsync(string userId, params string[] ids) => _writeAsync(context =>
    {
        context.Computers.AddRange(ids.Select(
            id => new Computer { UserId = userId, Id = id, Name = "Name of " + id, LastSeen = DateTime.UtcNow }));
        return context.SaveChangesAsync();
    });

    /// <summary>Its name is the technology, which makes it easy to find.</summary>
    private static Storage _storage(string userId, string technology, string host, string? computerId = null) => new()
    {
        UserId = userId, Technology = technology, UriSchema = technology, Host = host, ComputerId = computerId,
        IsActive = true
    };

    private Task _addStoragesAsync(params Storage[] storages) => _writeAsync(context =>
    {
        context.Storages.AddRange(storages);
        return context.SaveChangesAsync();
    });

    /// <summary>A rule with a job that waits for an agent.</summary>
    private Task<int> _addJobAsync(string userId, Storage source, Storage destination) => _readAsync(async context =>
    {
        Endpoint EndpointOf(Storage storage, string path) => new()
        {
            UserId = userId, Name = $"{path} {Guid.NewGuid():N}", Path = path, Storage = storage, IsActive = true
        };

        var from = EndpointOf(source, $"owner/from-{Guid.NewGuid():N}");
        var to = EndpointOf(destination, $"owner/to-{Guid.NewGuid():N}");
        var rule = new Rule
        {
            UserId = userId, Name = "rule", Comment = "", Operation = Rule.RuleOperation.Copy,
            SourceEndpoint = from, DestinationEndpoint = to
        };
        var now = DateTime.UtcNow;
        var job = new Job
        {
            UserId = userId, Tag = "job", Operation = Rule.RuleOperation.Copy, Owner = "", State = Job.JobState.Ready,
            StartFrom = now, EndBy = now.AddDays(1), LastReported = now,
            SourceEndpoint = from, DestinationEndpoint = to, FromRule = rule
        };
        context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = job, ExpiredAfter = now });
        await context.SaveChangesAsync();
        return job.Id;
    });

    private Task<Storage> _storageAsync(string name)
        => _readAsync(context => context.Storages.SingleAsync(s => s.UriSchema == name));

    private static async Task<List<Computer>> _computersAsync(World world)
        => (await world.Client.GetFromJsonAsync<List<Computer>>(V1 + "/computers"))!;

    private static async Task<RuleStateDto> _stateAsync(World world)
        => (await world.Client.GetFromJsonAsync<List<RuleStateDto>>(V1 + "/rule-states"))!.Single();

    private static async Task _shouldRefuseToRunAsync(World world, int ruleId, string reason)
    {
        var response = await world.Client.PostAsync($"{V1}/rules/{ruleId}/run", null);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error").GetString()
            .Should().Contain(reason);
    }

    /// <summary>Changes a storage as the website does. Returns the server's answer if it refuses.</summary>
    private async Task<string?> _changeAsync(World world, string name, Action<Storage> change)
    {
        var id = (await _storageAsync(name)).Id;
        var storage = (await world.Client.GetFromJsonAsync<Storage>($"{V1}/storages/{id}"))!;
        change(storage);
        var response = await world.Client.PutAsJsonAsync($"{V1}/storages/{id}", storage);
        if (response.IsSuccessStatusCode)
        {
            return null;
        }

        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        return await response.Content.ReadAsStringAsync();
    }

    private static Task<HttpResponseMessage> _acquireAsync(HttpClient client, string? computerId, string name = "PC")
        => client.PostAsJsonAsync(V1 + "/acquireNextJob", new AcquireParams
        {
            Owner = Owner, Capabilities = "rclone,git,local-base-path", Networks = "",
            ComputerId = computerId, ComputerName = computerId == null ? null : name
        });

    private static async Task<int> _reportAsync(HttpClient client, int jobId, Job.JobState state)
    {
        var response = await client.PostAsJsonAsync(V1 + "/reportJob",
            new JobStatus { JobId = jobId, Owner = Owner, State = state, Terminal = true });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Result>())!.Status;
    }

    private static async Task<ConfigExport> _exportAsync(HttpClient client)
        => (await client.GetFromJsonAsync<ConfigExport>(
            V1 + "/config/export?includePasswords=false&includeInactive=false"))!;

    private static async Task<ImportResult> _importAsync(HttpClient client, ConfigExport config, MergeStrategy strategy)
    {
        var response = await client.PostAsJsonAsync(V1 + "/config/import", new ConfigImportRequest
        {
            ConfigJson = System.Text.Json.JsonSerializer.Serialize(config), MergeStrategy = strategy
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ImportResult>())!;
    }

    #endregion
}
