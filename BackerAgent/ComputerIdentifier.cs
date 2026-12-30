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
/// If the system has none, the agent makes an id and keeps it in config.json. It does not remember
/// that of the system there: an agent in a container that uses the settings of its host would then
/// pass for the host. Nor does it make one if the system's id cannot be read for once: that would
/// be a second computer in the account for ever. Such an agent has no id until it can read it.
/// </summary>
public class ComputerIdentifier : IComputerIdentifier
{
    private readonly SystemId _systemId;
    private readonly ConfigHelper<RCloneServiceOptions> _configHelper;
    private readonly ILogger<ComputerIdentifier> _logger;

    // Both workers ask at the same moment, and have to get the same one.
    private readonly SemaphoreSlim _finding = new(1, 1);
    private ComputerIdentity? _computer;
    private bool _hasWarned;

    public ComputerIdentifier(
        SystemId systemId,
        ConfigHelper<RCloneServiceOptions> configHelper,
        ILogger<ComputerIdentifier> logger)
    {
        _systemId = systemId;
        _configHelper = configHelper;
        _logger = logger;
    }


    /// <summary>The workers ask before each request for a job, so without an id it looks again.</summary>
    public async Task<ComputerIdentity?> GetAsync(CancellationToken cancellationToken)
    {
        await _finding.WaitAsync(cancellationToken);
        try
        {
            if (_computer == null && _findId() is { } id)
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


    private string? _findId()
    {
        Guid? systemId;
        try
        {
            systemId = _systemId.Read();
        }
        catch (Exception e)
        {
            _warnOnce(e,
                "The id of the operating system cannot be read. Once the account has a known computer, jobs for "
                + "folders of this one wait until it can be. Backer goes on trying.");
            return null;
        }

        if (systemId != null)
        {
            // Everybody who knows the id of a system could recognise it elsewhere, hence the hash.
            return Convert.ToHexStringLower(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(systemId.Value.ToString("N")), Encoding.UTF8.GetBytes("Backer computer")))[..32];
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
                "The operating system has no id, so Backer uses one of its own and keeps it in "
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
            _warnOnce(e,
                "This computer has no id, and Backer cannot save one of its own in its config.json. Once the "
                + "account has a known computer, jobs for folders of this one wait until it can.");
            return null;
        }
    }


    private void _warnOnce(Exception e, string message)
    {
        if (!_hasWarned)
        {
            _hasWarned = true;
            _logger.LogError(e, "{message}", message);
        }
    }
}
