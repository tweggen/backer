namespace WorkerRClone.Client.Models;

public class JobStatusResult
{
    public float duration { get; set; }
    public string endTime { get; set; }
    public string error { get; set; }
    public bool finished { get; set; }
    public int id { get; set; }
    public string startTime { get; set; }
    public bool success { get; set; }
    public JobOutput? output { get; set; }

    public override string ToString()
    {
        return
            $"{{ duration: {duration}, endTime: {endTime}, error: {error}, finished: {finished}, id: {id}, startTime: {startTime}, success: {success} }}";
    }
}

/**
 * Only the job of a listing has any.
 */
public class JobOutput
{
    public List<ListItem>? list { get; set; }
}

public class ListItem
{
    /**
     * Relative to the uri of the listing, not to the listed folder.
     */
    public string Path { get; set; }
    public bool IsDir { get; set; }
}