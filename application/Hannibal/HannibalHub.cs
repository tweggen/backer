using Microsoft.AspNetCore.SignalR;

namespace Hannibal;

/// <summary>
/// Tells agents and web pages that something of their user has changed. A
/// connection with a valid token belongs to its user. One without a token joins
/// <see cref="AnonymousGroup"/>: agents installed before the hub knew users
/// connect that way and depend on these events.
/// </summary>
public class HannibalHub : Hub
{
    public const string AnonymousGroup = "anonymous";

    public override async Task OnConnectedAsync()
    {
        if (Context.UserIdentifier == null)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, AnonymousGroup);
        }

        await base.OnConnectedAsync();

        /*
         * Whatever was announced before this moment is lost for this
         * connection, so an agent has to look for itself now. Otherwise a job
         * could wait for the agent's next poll, two minutes later.
         */
        await Clients.Caller.SendAsync("NewJobAvailable");
    }
}


public static class HannibalHubContextExtensions
{
    /// <summary>
    /// Sends an event to the user it concerns, and to the connections that did
    /// not say who they are. Cannot be cancelled: the change it tells about is
    /// already saved, and the caller may have more to do afterwards.
    /// </summary>
    public static Task NotifyUserAsync(
        this IHubContext<HannibalHub> hub,
        string userId,
        string method,
        params object?[] args)
        => Task.WhenAll(
            hub.Clients.User(userId).SendCoreAsync(method, args),
            hub.Clients.Group(HannibalHub.AnonymousGroup).SendCoreAsync(method, args));
}
