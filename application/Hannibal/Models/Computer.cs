namespace Hannibal.Models;

/** A computer of a user. It gets here when an agent on it asks for a job. */
public class Computer
{
    public string UserId { get; set; } = "";

    /** What its agent sends, see AcquireParams. The same computer has it for every user. */
    public string Id { get; set; } = "";

    /** For people only: two computers may have the same one. */
    public string Name { get; set; } = "";

    /** Up to an hour old, see HannibalService._rememberComputerAsync. */
    public DateTime LastSeen { get; set; }
}

/**
 * Which computer works on a storage that is a folder: a job must not get to an agent
 * that has another folder under the same path (plan-computers.md).
 */
public static class StorageComputer
{
    /** Everything else is reached over the network, and is the same for all computers. */
    public static bool IsInFolder(string? technology, string? host)
        => technology == LocalStorage.Technology || technology == "git" && !GitRemoteUrl.IsHttpUrl(host);

    public static bool IsInFolder(Storage storage) => IsInFolder(storage.Technology, storage.Host);

    /**
     * @param computerId
     *     That of the agent. Null for one that is too old to send it.
     * @param hasComputers
     *     Whether the user has any known computer. From then on nobody works on a folder
     *     of which nobody has said where it is.
     */
    public static bool MayWork(Storage storage, string? computerId, bool hasComputers)
        => !IsInFolder(storage)
           || (storage.ComputerId == null ? !hasComputers : storage.ComputerId == computerId);

    /** Whether nobody gets jobs of this storage until somebody has chosen its computer. */
    public static bool IsMissing(Storage storage, bool hasComputers)
        => hasComputers && storage.ComputerId == null && IsInFolder(storage);

    /** Whether no agent can reach both. */
    public static bool AreApart(Storage source, Storage destination)
        => source.ComputerId != null && destination.ComputerId != null
                                     && source.ComputerId != destination.ComputerId;
}
