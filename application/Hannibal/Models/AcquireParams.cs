namespace Hannibal.Models;

public class AcquireParams
{
    public string Capabilities { get; set; }
    public string Owner { get; set; }
    public string Networks { get; set; }

    /** On which computer the agent runs. Null from an agent before version 1.5.0, or that has no lasting id. */
    public string? ComputerId { get; set; }

    /** How people call that computer. */
    public string? ComputerName { get; set; }
}
