using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;

namespace Hannibal.Client;

/// <summary>
/// Keeps the hub connections open. Automatic reconnection gives up after a few
/// attempts, or at once when the login fails; this one starts over.
/// </summary>
public class HubConnectionService : BackgroundService
{
    private static readonly TimeSpan _firstRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, HubConnection> _connections;
    private TaskCompletionSource _retryRequested = _newSignal();

    public HubConnectionService(Dictionary<string, HubConnection> connections)
    {
        _connections = connections;
    }


    /// <summary>
    /// Cuts the wait for the next attempt short, for instance because an
    /// account has just been configured. Leaves open connections alone.
    /// </summary>
    public void RetryNow() => Interlocked.Exchange(ref _retryRequested, _newSignal()).TrySetResult();


    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(_connections.Values.Select(conn => _keepConnectedAsync(conn, stoppingToken)));


    private async Task _keepConnectedAsync(HubConnection conn, CancellationToken token)
    {
        var closed = _newSignal();
        conn.Closed += _ =>
        {
            Volatile.Read(ref closed).TrySetResult();
            return Task.CompletedTask;
        };

        var retryDelay = _firstRetryDelay;
        while (!token.IsCancellationRequested)
        {
            var retryNow = Volatile.Read(ref _retryRequested).Task;
            try
            {
                await conn.StartAsync(token);
                Console.WriteLine("Connection started.");
                retryDelay = _firstRetryDelay;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Console.WriteLine($"Error starting connection: {e.Message}");
                await Task.WhenAny(Task.Delay(retryDelay, token), retryNow);
                retryDelay = retryNow.IsCompleted
                    ? _firstRetryDelay
                    : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, _maxRetryDelay.Ticks));
                continue;
            }

            while (true)
            {
                /*
                 * The signal goes first, the state second: a connection that
                 * closes in between is seen by one of them. The event of an
                 * earlier connection may arrive late, so it alone proves nothing.
                 */
                Volatile.Write(ref closed, _newSignal());
                if (conn.State == HubConnectionState.Disconnected)
                {
                    break;
                }

                await closed.Task.WaitAsync(token);
            }
        }
    }


    private static TaskCompletionSource _newSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);


    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Ends the loops above first, they would connect again.
        await base.StopAsync(cancellationToken);

        foreach (var conn in _connections.Values)
        {
            await conn.StopAsync(cancellationToken);
        }
    }
}
