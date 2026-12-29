namespace WorkerRClone.Client.Models;

public class ListParams
{
    public bool _async { get; set; }
    public string fs { get; set; }
    public string remote { get; set; }
    public ListOptions opt { get; set; } = new();
    public Filter _filter { get; set; } = new();
}

/**
 * Names are all we need. The rest costs some clouds a request for each file.
 */
public class ListOptions
{
    public bool noModTime { get; set; } = true;
    public bool noMimeType { get; set; } = true;
}
