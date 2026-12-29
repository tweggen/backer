namespace WorkerRClone.Client.Models;

public class Filter
{
    public List<string> ExcludeRule { get; set; } = new();

    /**
     * What a transfer leaves out. Who wants to know what a transfer would find has to use the same.
     */
    public static Filter ForTransfers => new()
    {
        ExcludeRule = ["_backer", "desktop.ini", "Desktop.ini", ".DS_Store", "[tT]humbs.db"]
    };
}