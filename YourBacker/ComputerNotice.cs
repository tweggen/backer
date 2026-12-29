namespace YourBacker;

/// <summary>
/// What the user has to do on the website before this account's folders are backed up again.
/// </summary>
public static class ComputerNotice
{
    /// <returns>Null if there is nothing to do.</returns>
    public static string? For(IReadOnlyList<string> storagesWithoutComputer)
        => storagesWithoutComputer.Count == 0
            ? null
            : $"Backups of {string.Join(", ", storagesWithoutComputer.Select(name => $"“{name}”"))} wait. "
              + "Please choose the computer on the Storages page of the website. "
              + $"This one is called {Environment.MachineName}.";
}
