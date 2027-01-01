using System.Text.Json.Serialization;

namespace WorkerRClone.Client.Models;

public class Config
{
    // "Exclude": ["backup/**", "**/tmp/**"]
    //   "Exclude": ["directory1/**", "path/to/directory2/**"]
    // The exclude patterns follow the same syntax as regular rclone commands:
    //
    // Use ** to match any number of directories
    //    Use * to match any characters except /
    // Patterns are matched relative to the root of the transfer
    // Multiple patterns can be specified in the array
    public List<string> Exclude { get; set;} = new();
    public bool CheckSum { get; set; } = false;
    public int verbose { get; set; } = 2;
    public int Retries { get; set; } = 3;
    public double TPSLimit { get; set; } = 0;

    // rclone decides about those that are null.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Transfers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Checkers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MultiThreadStreams { get; set; }
}