using Microsoft.AspNetCore.SignalR.Client;

namespace Hannibal;

public class HubConnectionFactory
{
    public virtual HubConnection CreateConnection(string hubUrl, Func<Task<string?>> accessTokenProvider)
        => new HubConnectionBuilder()
            .WithUrl(hubUrl, options => options.AccessTokenProvider = accessTokenProvider)
            .WithAutomaticReconnect()
            .Build();
}
