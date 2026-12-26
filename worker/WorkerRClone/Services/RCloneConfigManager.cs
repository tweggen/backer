namespace WorkerRClone.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

public class RCloneConfigManager
{
    private readonly object _lo = new();
    
    // In-memory representation:
    // Dictionary<remoteName, Dictionary<key, value>>
    // rclone distinguishes upper and lower case in the names of remotes.
    private readonly Dictionary<string, Dictionary<string, string>> _remotes =
        new(StringComparer.Ordinal);

    // ------------------------------------------------------------
    // Save config to file (atomic write)
    // ------------------------------------------------------------
    public void SaveToFile(string path)
    {
        lock (_lo)
        {
            string tempPath = path + ".tmp";

            using (var writer = new StreamWriter(tempPath, false, Encoding.UTF8))
            {
                foreach (var remote in _remotes)
                {
                    writer.WriteLine($"[{remote.Key}]");
                    foreach (var kv in remote.Value)
                    {
                        writer.WriteLine($"{kv.Key} = {kv.Value}");
                    }

                    writer.WriteLine();
                }
            }

            // Atomic replace
            File.Copy(tempPath, path, overwrite: true);
            File.Delete(tempPath);
        }
    }

    // ------------------------------------------------------------
    // Add or update a remote configuration
    // ------------------------------------------------------------
    public bool AddOrUpdateRemote(
        string remoteName,
        IDictionary<string, string> parameters)
    {
        lock (_lo)
        {
            bool changed = false;

            if (!_remotes.TryGetValue(remoteName, out var existing))
            {
                // Remote does not exist → everything is new
                _remotes[remoteName] = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase);
                return true;
            }

            // Compare and update keys
            foreach (var kv in parameters)
            {
                if (!existing.TryGetValue(kv.Key, out var currentValue))
                {
                    // Missing key → add it
                    existing[kv.Key] = kv.Value;
                    changed = true;
                }
                else if (!string.Equals(currentValue, kv.Value, StringComparison.Ordinal))
                {
                    // Value differs → update it
                    existing[kv.Key] = kv.Value;
                    changed = true;
                }
            }

            return changed;
        }
    }

    
    // ------------------------------------------------------------
    // Retrieve a remote configuration
    // ------------------------------------------------------------
    public Dictionary<string, string>? GetRemote(string remoteName)
    {
        lock (_lo)
        {
            if (_remotes.TryGetValue(remoteName, out var config))
                return new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);

            return null;
        }
    }
}
