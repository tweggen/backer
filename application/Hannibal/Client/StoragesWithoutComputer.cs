using System.Net;
using Hannibal.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hannibal.Client;

/**
 * The storages whose jobs nobody gets before somebody chooses their computer on the website.
 * Whoever updates an agent is not there, so the log and YourBacker say it as well.
 */
public class StoragesWithoutComputer
{
    private readonly ILogger<StoragesWithoutComputer> _logger;
    private readonly IServiceScopeFactory _serviceScopeFactory;

    // One after the other, so that the last one to look is the last one to say it.
    private readonly SemaphoreSlim _checking = new(1, 1);

    public IReadOnlyList<string> Names { get; private set; } = [];

    public event Action? Changed;

    public StoragesWithoutComputer(
        ILogger<StoragesWithoutComputer> logger, IServiceScopeFactory serviceScopeFactory)
    {
        _logger = logger;
        _serviceScopeFactory = serviceScopeFactory;
    }


    /**
     * To be called after each request for a job, not before: the first one makes this computer
     * known. The server also tells the agents to ask when somebody has chosen a computer. Never throws.
     */
    public async Task CheckAsync()
    {
        await _checking.WaitAsync();
        try
        {
            var names = await _findAsync();
            if (names.SequenceEqual(Names))
            {
                return;
            }

            Names = names;
            if (names.Count > 0)
            {
                _logger.LogWarning(
                    "Backups of the storages {names} wait until somebody chooses their computer on the Storages page "
                    + "of the website. This computer is called {computer}.",
                    names, Environment.MachineName);
            }
            else
            {
                _logger.LogInformation("The computers of all storages are chosen.");
            }

            Changed?.Invoke();
        }
        catch (Exception e)
        {
            // The next request comes in two minutes.
            _logger.LogDebug(e, "Unable to look for storages without a computer.");
        }
        finally
        {
            _checking.Release();
        }
    }


    private async Task<List<string>> _findAsync()
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();

        bool hasComputers;
        try
        {
            hasComputers = (await hannibalService.GetComputersAsync(CancellationToken.None)).Any();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // A server that knows no computers.
            return [];
        }

        return (await hannibalService.GetStoragesAsync(CancellationToken.None))
            .Where(s => StorageComputer.IsMissing(s, hasComputers))
            .Select(s => s.UriSchema).Order(StringComparer.Ordinal).ToList();
    }
}
