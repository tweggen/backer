using Hannibal.Models;
using Microsoft.Extensions.Logging;

namespace WorkerRClone.Services.Providers.Local;

/// <summary>
/// Storage provider for local filesystem paths
/// </summary>
public class LocalProvider : StorageProviderBase
{
    public override string Technology => "local";
    public override bool RequiresOAuth => false;

    public LocalProvider(ILogger<LocalProvider> logger) 
        : base(logger) 
    { 
    }

    /// <inheritdoc />
    public override Task<Dictionary<string, string>> BuildRCloneParametersAsync(
        StorageState state, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            ["type"] = "local"
        };

        // Local storage doesn't require additional parameters
        // The path is specified in the sync/copy command itself

        return Task.FromResult(parameters);
    }
}
