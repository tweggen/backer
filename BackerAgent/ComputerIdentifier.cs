using System.Security.Cryptography;
using System.Text;
using Tools;
using WorkerRClone.Configuration;

namespace BackerAgent;

/// <summary>
/// The id of the operating system decides, whenever there is one: it does not go along when
/// somebody copies Backer's settings to another computer, and is another one after the system was
/// installed again. Both times the folders under the same paths are others, and a Sync from
/// them would delete the backup (plan-computers.md, D2).
///
/// Without it, the agent makes an id and keeps it in config.json. It does not remember that of
/// the system there: an agent in a container that uses the settings of its host would then
/// pass for the host. If the system's id cannot be read for once, the agent is on a computer that
/// nobody has chosen until the next start. Its folders wait, which harms nothing.
/// </summary>
public class ComputerIdentifier : IComputerIdentifier
{
    private const int _tries = 5;

    private readonly SystemId _systemId;
    private readonly ConfigHelper<RCloneServiceOptions> _configHelper;
    private readonly ILogger<ComputerIdentifier> _logger;

    // Both workers ask at the same moment, and have to get the same one.
    private readonly SemaphoreSlim _finding = new(1, 1);
    private ComputerIdentity? _computer;
    private bool _hasWarned;

    // internal so a test does not have to wait that long.
    internal TimeSpan _retryDelay = TimeSpan.FromSeconds(1);

    public ComputerIdentifier(
        SystemId systemId,
        ConfigHelper<RCloneServiceOptions> configHelper,
        ILogger<ComputerIdentifier> logger)
    {
        _systemId = systemId;
        _configHelper = configHelper;
        _logger = logger;
    }


    public async Task<ComputerIdentity?> GetAsync(CancellationToken cancellationToken)
    {
        await _finding.WaitAsync(cancellationToken);
        try
        {
            if (_computer == null && await _findIdAsync(cancellationToken) is { } id)
            {
                _computer = new ComputerIdentity(id, Environment.MachineName);
                _logger.LogInformation(
                    "This computer is called {name}. For Backer it has the id {id}.", _computer.Name, _computer.Id);
            }

            return _computer;
        }
        finally
        {
            _finding.Release();
        }
    }


    private async Task<string?> _findIdAsync(CancellationToken cancellationToken)
    {
        if (await _readSystemIdAsync(cancellationToken) is { } systemId)
        {
            // Everybody who knows the id of a system could recognise it elsewhere, hence the hash.
            return Convert.ToHexStringLower(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(systemId.ToString("N")), Encoding.UTF8.GetBytes("Backer computer")))[..32];
        }

        try
        {
            var id = _configHelper.Load().ComputerId;
            if (string.IsNullOrWhiteSpace(id))
            {
                id = Guid.NewGuid().ToString("N");
                _configHelper.Update(stored => stored.ComputerId = id);
            }

            _logger.LogWarning(
                "The operating system has no id that Backer can read, so Backer uses one of its own and keeps it in "
                + "its config.json. Do not copy that file to another computer: both would count as the same one.");
            return id;
        }
        catch (Exception e)
        {
            /*
             * With an id that is not kept, this would be a new computer at every start: each time
             * its folders would have to be chosen again, and the list of the computers would
             * grow. Without one, the agent goes on as before version 1.5.0: it gets jobs for
             * folders only as long as the account has no known computer.
             */
            if (!_hasWarned)
            {
                _hasWarned = true;
                _logger.LogError(e,
                    "This computer has no id, and Backer cannot save one of its own in its config.json. "
                    + "Jobs for folders of this computer will not run here.");
            }

            return null;
        }
    }


    private async Task<Guid?> _readSystemIdAsync(CancellationToken cancellationToken)
    {
        for (int i = 1;; ++i)
        {
            try
            {
                return _systemId.Read();
            }
            catch (Exception e) when (i < _tries)
            {
                _logger.LogDebug(e, "The id of the operating system cannot be read, trying again.");
                await Task.Delay(_retryDelay, cancellationToken);
            }
            catch (Exception e)
            {
                if (!_hasWarned)
                {
                    _logger.LogError(e,
                        "The id of the operating system cannot be read. If this computer was chosen on the website "
                        + "before, its folders wait until the agent can read it again after a restart.");
                }

                return null;
            }
        }
    }
}
