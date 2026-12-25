namespace WorkerRClone.Configuration;


/// <summary>
/// What <c>GET /config</c> tells the control apps. The password itself never
/// leaves the agent.
/// </summary>
public record AgentConfig(string? UrlSignalR, string? BackerUsername, bool Autostart, bool HasPassword);


/// <summary>
/// What <c>PUT /config</c> accepts, and nothing else: a caller must not be able
/// to redirect where the agent writes its files or what it starts. Without a
/// password the stored one stays.
/// </summary>
public record AgentConfigUpdate(string? UrlSignalR, string? BackerUsername, string? BackerPassword, bool Autostart);
