using FluentAssertions;
using Hannibal.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkerRClone.Configuration;
using WorkerRClone.Services;
using WorkerRClone.Services.Providers;
using Xunit;

namespace WorkerRClone.Tests.Services;

public class RCloneStoragesTests
{
    /// <summary>Jobs start side by side (BAK-130), and the dictionary does not survive that by itself.</summary>
    [Fact]
    public void FindStorageState_KeepsEachState_WhenManyAskAtOnce()
    {
        var storages = new RCloneStorages(
            NullLogger<RCloneStorages>.Instance, new AnyProvider(), new UnchangedOptions());
        StorageState Find(int i) => storages.FindStorageState(
            new Storage { Technology = $"cloud{i}", UriSchema = "cloud" }, CancellationToken.None).Result;
        var first = new StorageState[20000];

        Parallel.For(0, first.Length, i => first[i] = Find(i));

        Enumerable.Range(0, first.Length).Count(i => ReferenceEquals(Find(i), first[i])).Should().Be(first.Length);
    }


    private sealed class AnyProvider() : StorageProviderBase(NullLogger.Instance), IStorageProviderFactory
    {
        public override string Technology => "any";
        public override bool RequiresOAuth => false;
        public IStorageProvider GetProvider(string technology) => this;
        public bool IsSupported(string technology) => true;
        public IEnumerable<string> GetSupportedTechnologies() => [];

        public override Task<Dictionary<string, string>> BuildRCloneParametersAsync(
            StorageState state, CancellationToken cancellationToken)
            => Task.FromResult(new Dictionary<string, string> { ["type"] = "any" });
    }

    private sealed class UnchangedOptions : IOptionsMonitor<RCloneServiceOptions>
    {
        public RCloneServiceOptions CurrentValue => new();
        public RCloneServiceOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<RCloneServiceOptions, string?> listener) => null;
    }
}
