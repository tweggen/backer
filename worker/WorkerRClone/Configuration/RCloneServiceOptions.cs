namespace WorkerRClone.Configuration;


public class RCloneServiceOptions
{
    public string? BackerUsername { get; set; }
    
    public string? BackerPassword { get; set; }
    
    /**
     * Where can we find the rclone executable?
     */
    public string? RClonePath { get; set; }
    
    public string? RCloneOptions { get; set; }

    /**
     * For tests only: talk to this address, login included, e.g.
     * "http://user:password@127.0.0.1:1234", instead of to the rclone the
     * agent starts itself.
     */
    public string? RCloneUrl { get; set; }

    /**
     * Never try to start an rclone process, only talk to one that is already
     * listening. Belt to RCloneUrl's braces for tests: with this set, a
     * misconfigured RClonePath cannot spawn anything.
     */
    public bool SkipProcessStart { get; set; }

    /**
     * Where backer-rclone.conf lives. Leave unset for the machine's Backer
     * config directory, which is what production uses. Tests must set it:
     * without it a hosted agent rewrites the real rclone configuration of
     * whoever runs the suite.
     */
    public string? ConfigDirectory { get; set; }

    /**
     * Log in, connect and start rclone as usual, but never acquire or execute
     * jobs - they are left for the user's other agents. For running an agent
     * that must not interfere with the machines doing the actual work, e.g. a
     * startup smoke test beside a live deployment.
     */
    public bool SkipJobAcquisition { get; set; }

    /**
     * How many connections all jobs together may have to SMB servers, see SmbLimit. Null for its default.
     */
    public int? MaxSmbConnections { get; set; }

    public string? UrlSignalR { get; set; }

    /**
     * Shall the rclone operations be started automatically on startup?
     */
    public bool Autostart { get; set; }

    /**
     * Made by the agent and kept in config.json, only on a computer whose operating system
     * has no id. Nothing reads it from another place, so it is no way to choose one.
     * See BackerAgent.ComputerIdentifier.
     */
    public string? ComputerId { get; set; }
    
    
    /**
     * This ends up in the log, so it names what may be read there. The
     * credentials, and RCloneUrl and RCloneOptions, which can contain some,
     * are left out.
     */
    public override string ToString()
    {
        return $"BackerUsername = {BackerUsername}, UrlSignalR = {UrlSignalR}, RClonePath = {RClonePath}, "
               + $"ConfigDirectory = {ConfigDirectory}, SkipProcessStart = {SkipProcessStart}, "
               + $"SkipJobAcquisition = {SkipJobAcquisition}, MaxSmbConnections = {MaxSmbConnections}, Autostart = {Autostart}";
    }

    public RCloneServiceOptions(RCloneServiceOptions o)
    {
        BackerUsername = o.BackerUsername;
        BackerPassword = o.BackerPassword;
        RClonePath = o.RClonePath;
        RCloneOptions = o.RCloneOptions;
        RCloneUrl = o.RCloneUrl;
        SkipProcessStart = o.SkipProcessStart;
        ConfigDirectory = o.ConfigDirectory;
        SkipJobAcquisition = o.SkipJobAcquisition;
        MaxSmbConnections = o.MaxSmbConnections;
        UrlSignalR = o.UrlSignalR;
        Autostart = o.Autostart;
        ComputerId = o.ComputerId;
    }

    public RCloneServiceOptions()
    {
    }
}