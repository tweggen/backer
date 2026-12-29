namespace Tools;

/// <summary>On which computer this agent runs. The server gives it the jobs for folders of that one.</summary>
public interface IComputerIdentifier
{
    /// <summary>
    /// Always the same one, also after a restart, an update or a new installation of Backer.
    /// </summary>
    /// <returns>
    /// Null if this computer has no id that will last, see BackerAgent.ComputerIdentifier.
    /// </returns>
    Task<ComputerIdentity?> GetAsync(CancellationToken cancellationToken);
}

/// <param name="Id">Not that of the operating system, but one made of it.</param>
/// <param name="Name">For people only.</param>
public record ComputerIdentity(string Id, string Name);
