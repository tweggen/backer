using System.Net.Http.Headers;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using TestSupport.Api;
using Xunit;

namespace Hannibal.IntegrationTests;

/// <summary>"Clear Finished Jobs" (BAK-101), against the Api with its real scheduler.</summary>
[Collection(PostgresCollection.Name)]
public class ClearJobsTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";

    public ClearJobsTests(PostgresFixture fixture) : base(fixture)
    {
    }


    [SkippableFact]
    public async Task Only_older_finished_jobs_go_and_nothing_starts()
    {
        await ArrangeAsync();
        try
        {
            List<int> expected;
            using (var api = new BackerApiFactory(Fixture, SchedulerMode.Enabled))
            {
                var email = UniqueEmail("clear-jobs");
                var token = await api.RegisterAndGetTokenAsync(email, Password);
                using var client = api.CreateApiClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var ownJobs = await _seedAsync(email);
                var othersJobs = await _seedAsync(null);
                expected = ownJobs.Kept.Concat(othersJobs.Finished).Concat(othersJobs.Kept).Order().ToList();

                (await client.DeleteAsync("/api/hannibal/v1/jobs")).EnsureSuccessStatusCode();
                await _jobsStayAsync(expected);
            }

            // A restarted scheduler has only the database to go by.
            using (var restarted = new BackerApiFactory(Fixture, SchedulerMode.Enabled))
            {
                using var client = restarted.CreateApiClient();
                await _jobsStayAsync(expected);
            }
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    /// <summary>
    /// One rule per state of its latest job, each with one older job in every
    /// finished state and one that still runs. No rule is due within a day.
    /// </summary>
    private async Task<(List<int> Finished, List<int> Kept)> _seedAsync(string? email)
    {
        await using var context = Fixture.CreateContext();
        var userId = email == null
            ? "somebody-else"
            : await context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
        var storage = new Storage { UserId = userId, Technology = "local", UriSchema = "disk", IsActive = true };
        var now = DateTime.UtcNow;
        var finished = new List<Job>();
        var kept = new List<Job>();

        foreach (var latest in new[]
                 {
                     Job.JobState.Ready, Job.JobState.Executing, Job.JobState.DoneFailure,
                     Job.JobState.DoneSuccess, Job.JobState.DoneWithErrors
                 })
        {
            Endpoint endpointOf(string path) => new()
            {
                Name = path, UserId = userId, Storage = storage, Path = path, IsActive = true
            };
            var rule = new Rule
            {
                Name = $"{latest}", Comment = "", UserId = userId, Operation = Rule.RuleOperation.Copy,
                SourceEndpoint = endpointOf($"/{latest}/from"), DestinationEndpoint = endpointOf($"/{latest}/to"),
                MaxDestinationAge = TimeSpan.FromDays(1), MinRetryTime = TimeSpan.FromDays(1)
            };
            Job jobOf(Job.JobState state) => new()
            {
                UserId = userId, Tag = "clear-jobs", Operation = rule.Operation, FromRule = rule, Owner = "",
                State = state, StartFrom = now, EndBy = now.AddDays(1), LastReported = now,
                SourceEndpoint = rule.SourceEndpoint, DestinationEndpoint = rule.DestinationEndpoint
            };

            finished.AddRange(new[]
            {
                Job.JobState.DoneFailure, Job.JobState.DoneSuccess, Job.JobState.DoneWithErrors, Job.JobState.Cancelled
            }.Select(jobOf));
            // Unfinished, although it is not the latest.
            kept.Add(jobOf(Job.JobState.Executing));
            var latestJob = jobOf(latest);
            kept.Add(latestJob);
            context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = latestJob, ExpiredAfter = now });
        }

        context.Jobs.AddRange(finished.Concat(kept));
        await context.SaveChangesAsync();
        return (finished.Select(j => j.Id).ToList(), kept.Select(j => j.Id).ToList());
    }


    private async Task _jobsStayAsync(List<int> expected)
    {
        for (var end = DateTime.UtcNow.AddSeconds(2); DateTime.UtcNow < end; await Task.Delay(50))
        {
            await using var context = Fixture.CreateContext();
            (await context.Jobs.OrderBy(j => j.Id).Select(j => j.Id).ToListAsync()).Should().Equal(expected);
        }
    }
}
