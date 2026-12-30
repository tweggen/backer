using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using System.Runtime.InteropServices;
using Hannibal;
using Hannibal.Client;
using Hannibal.Client.Configuration;
using BackerAgent;
using Microsoft.AspNetCore.Http.HttpResults;
using WorkerRClone;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Serilog;
using Serilog.Events;
using Tools;
using WorkerRClone.Configuration;
using WorkerRClone.Services;
using WorkerGit;
using WorkerGit.Services;

var builder = WebApplication.CreateBuilder(args);

// Detect platform at runtime
if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    builder.Host.UseWindowsService(options =>
    {
        options.ServiceName = "BackerAgent";
    });
    builder.Logging.AddEventLog(settings =>
    {
        settings.SourceName = "BackerService";
    });
}

// Tells systemd when the agent is ready and when it stops. Without systemd it does nothing.
builder.Host.UseSystemd();

string appName = "Backer";
var env = builder.Environment;
Tools.EnvironmentDetector.IsDevelopment = builder.Environment?.IsDevelopment() ?? false;
Tools.EnvironmentDetector.IsSystemdService = SystemdHelpers.IsSystemdService();

string logDir = EnvironmentDetector.GetLogDir(appName);
EnvironmentDetector.EnsureDirectory(logDir);

// Build final file path (use rolling file)
string logPath = Path.Combine(logDir, "service-.log");

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    // Its messages about requests contain the address, and with it the code of an OAuth2 login.
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .WriteTo.File(
        path: logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        shared: true) // useful when multiple processes/threads may write
    .WriteTo.Console(theme: Serilog.Sinks.SystemConsole.Themes.ConsoleTheme.None) // monochrome output
    .CreateLogger();

Log.Information("BackerAgent {Version} starts.", Tools.VersionInfo.Current);

builder.Host.UseSerilog();

// Add basic services
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(opt =>
{
    opt.SwaggerDoc("v1", new OpenApiInfo { Title = "hannibal", Version = "v1"});
    opt.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        In = ParameterLocation.Header,
        Description = "Please enter token",
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        BearerFormat = "JWT",
        Scheme = "bearer"
    });
    
    opt.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});
builder.Services.AddHealthChecks();
builder.Services.AddSignalR();
builder.Services.AddHttpContextAccessor();
builder.Services
    .AddIdentityApiClient(builder.Configuration)
    .AddHttpContextAccessor()
    ;

// One token for the whole agent, see AgentLogin.
builder.Services.AddSingleton<IStaticTokenProvider, ConstantTokenProvider>();
builder.Services.AddSingleton<INetworkIdentifier, NetworkIdentifierHostedService>();
builder.Services.AddHostedService<NetworkIdentifierHostedService>();

builder.Services.AddSingleton<ConfigHelper<RCloneServiceOptions>>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<ConfigHelper<RCloneServiceOptions>>>();
    var helper = new ConfigHelper<RCloneServiceOptions>(logger,
        // Not as a service, which may run for somebody who also develops here.
        b => EnvironmentDetector.IsInteractiveDev() ? b.AddUserSecrets<Program>(optional: true) : b);

    builder.Configuration.AddConfiguration(helper.Configuration);

    return helper;
});

// One for both workers: together they are the agent of this computer.
builder.Services.AddSingleton<SystemId>();
builder.Services.AddSingleton<IComputerIdentifier, ComputerIdentifier>();
builder.Services.AddSingleton<StoragesWithoutComputer>();

builder.Services.Configure<RCloneServiceOptions>(
    builder.Configuration.GetSection("RCloneService"));

builder.Services.AddDataProtection();

// Add application services
builder.Services
        // Tools
    .AddProcessManager()
        // ClientHannibalServiceClient
    .AddBackgroundHannibalServiceClient(builder.Configuration)
        // Workers - this registers OAuth2ClientFactory, storage providers, and RCloneStorages
    .AddRCloneService(builder.Configuration)
        // Git mirror engine (plan-git-repo-storage.md Gate D) - a second, independent transfer engine
    .AddGitWorker(builder.Configuration)
    ;


builder.Services.AddSingleton<HttpBaseUrlAccessor>();

// Enhance RCloneService registration with BackerControl callbacks
builder.Services.AddSingleton(sp =>
{
    // Get the already-registered RCloneService
    var rcloneService = sp.GetServices<IHostedService>()
        .OfType<RCloneService>()
        .First();
    
    // Wire up callbacks for BackerControl notifications
    var hubContext = sp.GetRequiredService<IHubContext<BackerAgent.Hubs.BackerControlHub>>();
    
    rcloneService.OnStateChanged = (state) =>
    {
        // Broadcast state changes to all connected BackerControl clients
        _ = hubContext.Clients.All.SendAsync("ServiceStateChanged", state);
    };
    
    rcloneService.OnTransferStatsChanged = (stats) =>
    {
        // Broadcast job transfer stats to all connected BackerControl clients
        _ = hubContext.Clients.All.SendAsync("JobTransferStatsUpdated", stats);
    };
    
    return rcloneService;
});

// Enhance GitWorkerService registration with BackerControl progress wiring.
// Resolved through the IHostedService pool (not GetRequiredService<GitWorkerService>())
// for the same reason as above: this factory is itself registering another
// GitWorkerService descriptor, so resolving the type directly here would recurse.
builder.Services.AddSingleton(sp =>
{
    var gitWorkerService = sp.GetServices<IHostedService>()
        .OfType<GitWorkerService>()
        .First();

    var hubContext = sp.GetRequiredService<IHubContext<BackerAgent.Hubs.BackerControlHub>>();

    gitWorkerService.OnJobProgress = (jobId, phase) =>
    {
        _ = hubContext.Clients.All.SendAsync("GitJobProgressUpdated", jobId, phase);
    };

    return gitWorkerService;
});

builder.Services.AddSingleton<HubConnectionFactory>();
builder.Services.AddSingleton(provider =>
{
    /*
     * The hub is part of the API. Its address comes from there and not from
     * UrlSignalR, so that the login goes to no other server and a mistyped
     * "Cloud URL" does not cut the agent off.
     */
    var apiUrl = provider.GetRequiredService<IOptions<HannibalServiceClientOptions>>().Value.BaseUrl;
    var hannibalConnection = provider.GetRequiredService<HubConnectionFactory>().CreateConnection(
        $"{apiUrl.TrimEnd('/')}/hannibal",
        () => provider.GetRequiredService<AgentLogin>().GetHubTokenAsync());
    return new Dictionary<string, HubConnection>
    {
        { "hannibal", hannibalConnection }
    };
});

builder.Services.AddSingleton<HubConnectionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HubConnectionService>());



builder.WebHost.ConfigureKestrel(options =>
{
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
    {
        // On Linux, you don't need special hosting code.
        // The app will be wrapped by systemd as a daemon.
        // But you can add logging tweaks if desired:
        options.UseSystemd();
    }
    
    /*
     * Default port listener, for this computer only.
     * Hard coded also in client.
     */
    options.ListenLocalhost(5931);
    
    /*
     * OAuth2 rclone redirect
     */
    options.ListenLocalhost(LocalRequestGuard.OAuth2ReturnPort);
});

// Build the application
var app = builder.Build();

app.UseLocalRequestGuard();

/*
 * Adds config.json to the configuration. This comes before any service that
 * reads it: added later, it would look like a change made by the user while
 * those services are still being constructed.
 */
app.Services.GetRequiredService<ConfigHelper<RCloneServiceOptions>>();

/*
 * The workers would do it when they first ask for a job. Doing it now puts the id into the log also
 * of an agent that never asks, see SkipJobAcquisition.
 */
_ = app.Services.GetRequiredService<IComputerIdentifier>().GetAsync(CancellationToken.None);

/*
 * An agent without a working account waits longer and longer between attempts
 * to connect to the hub. A new configuration is a reason to try at once.
 */
{
    var hubConnectionService = app.Services.GetRequiredService<HubConnectionService>();
    app.Services.GetRequiredService<IOptionsMonitor<RCloneServiceOptions>>()
        .OnChange(_ => hubConnectionService.RetryNow());
}

app.MapPost("/quit", async (
    RCloneService rCloneService,
    HttpContext ctx,
    CancellationToken cancellationToken
) =>
{
    await rCloneService.StopAsync(cancellationToken);
});


app.MapPost("/start", async (
    RCloneService rcloneService,
    HttpContext ctx,
    CancellationToken cancellationToken
) =>
{
    await rcloneService.StartJobsAsync(cancellationToken);
});


app.MapPost("/stop", async (
    RCloneService rcloneService,
    HttpContext ctx,
    CancellationToken cancellationToken
) =>
{
    await rcloneService.StopJobsAsync(cancellationToken);
});


app.MapGet("/config", async (
    HttpContext ctx,
    IOptionsMonitor<RCloneServiceOptions> options,
    CancellationToken CancellationToken
) =>
{
    var current = options.CurrentValue;
    return Results.Ok(new AgentConfig(
        current.UrlSignalR,
        current.BackerUsername,
        current.Autostart,
        HasPassword: !string.IsNullOrWhiteSpace(current.BackerPassword)));
});


app.MapGet("/version", () => Tools.VersionInfo.Current);


app.MapGet("/jobtransfers", async (
    RCloneService rcloneService,
    HttpContext ctx,
    CancellationToken cancellationToken
) =>
{
    return Results.Ok(await rcloneService.GetJobTransferStatsAsync(cancellationToken));
});


app.MapPost("/jobs/{jobId}/abort", async (
    int jobId,
    RCloneService rcloneService,
    GitWorkerService gitWorkerService,
    CancellationToken cancellationToken
) =>
{
    /*
     * Route by ownership rather than a guessed engine: TryAbortJobAsync has
     * no side effect at all when the job is not its own, and
     * RCloneService.AbortJobAsync equally no-ops (logs "not found") for a
     * job it does not own - so trying both in a fixed order can never
     * misfire. Git first because it is an in-process CTS cancellation (no
     * network round trip), so it is the cheaper check to make first.
     */
    bool ownedByGit = await gitWorkerService.TryAbortJobAsync(jobId);
    if (!ownedByGit)
    {
        await rcloneService.AbortJobAsync(jobId, cancellationToken);
    }

    return Results.Ok();
});


app.MapPut("/config", async (
    HttpContext ctx,
    [FromBody] AgentConfigUpdate update,
    IOptionsMonitor<RCloneServiceOptions> options,
    ConfigHelper<RCloneServiceOptions> configHelper,
    AgentLogin agentLogin,
    CancellationToken cancellationToken
) =>
{
    if (string.IsNullOrWhiteSpace(update.UrlSignalR))
    {
        return Results.BadRequest("Cloud URL must be provided.");
    }

    if (string.IsNullOrWhiteSpace(update.BackerUsername))
    {
        return Results.BadRequest("Backer username must be provided.");
    }

    if (string.IsNullOrWhiteSpace(update.BackerPassword))
    {
        var stored = configHelper.Load();
        var current = options.CurrentValue;
        if (string.IsNullOrWhiteSpace(stored.BackerPassword ?? current.BackerPassword)
            || !string.Equals(stored.BackerUsername ?? current.BackerUsername, update.BackerUsername,
                StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest("The password of this account must be provided.");
        }
    }

    /*
     * The other settings of the agent in config.json stay as they are.
     */
    configHelper.Update(stored =>
    {
        stored.UrlSignalR = update.UrlSignalR;
        stored.BackerUsername = update.BackerUsername;
        stored.Autostart = update.Autostart;
        if (!string.IsNullOrWhiteSpace(update.BackerPassword))
        {
            stored.BackerPassword = update.BackerPassword;
        }
    });

    return agentLogin.NeedsRestartFor(update.BackerUsername)
        ? Results.Ok("Saved. Restart this computer or its BackerAgent service to use this account. "
                     + "Until then the agent goes on with the previous one.")
        : Results.Ok();
});


app.MapPut("/storages", async (
    HttpContext ctx,
    WorkerRClone.Services.RCloneService rcloneService,
    [FromBody] StorageOptions storageOptions,
    ConfigHelper<RCloneServiceOptions> configHelper,
    CancellationToken cancellationToken
) =>
{
    await rcloneService.SetStorageOptions(storageOptions, cancellationToken);
    
    return Results.Ok();
});


app.MapGet("/status", async (
    HttpContext ctx,
    WorkerRClone.Services.RCloneService rcloneService,
    CancellationToken cancellationToken
) =>
{
    return Results.Ok(rcloneService.GetState());
});


/*
 * For oauth2 path for rclone
 */
app.MapGet("/", async (
    HttpRequest httpRequest,
    IHannibalServiceClient hannibalServiceClient,
    AgentLogin agentLogin,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    /*
     * Carry the reason the authentication failed along to the frontend, so that it
     * is able to display it instead of silently keeping the old state.
     */
    string _withOAuthError(string uri, string error)
    {
        string separator = uri.Contains('?') ? "&" : "?";
        return $"{uri}{separator}oauthError={Uri.EscapeDataString(error)}";
    }

    string? afterAuthUri = null;

    try
    {
        Hannibal.Models.ProcessOAuth2Result? result;

        if (httpRequest.Query.ContainsKey("error"))
        {
            /*
             * This is an error response.
             */
            string? errorString = httpRequest.Query["error"];
            string? errorDescriptionString = httpRequest.Query["error_description"];

            result = await hannibalServiceClient.ProcessOAuth2ResultAsync(httpRequest,
                null, null,
                errorString, errorDescriptionString,
                cancellationToken);
        }
        else
        {
            /*
             * This was successful. Forward this to the server.
             */
            var code = httpRequest.Query["code"];
            var state = httpRequest.Query["state"];

            if (string.IsNullOrWhiteSpace(code))
            {
                throw new UnauthorizedAccessException("No temporary code returned.");
            }

            if (string.IsNullOrWhiteSpace(state))
            {
                throw new UnauthorizedAccessException("No state returned.");
            }

            /*
             * The server compares the user of this agent with the one who
             * started the login. Without a login it could not, so do not hand
             * the code over in that case.
             */
            if (string.IsNullOrEmpty(await agentLogin.LoginAsync(cancellationToken)))
            {
                throw new UnauthorizedAccessException(
                    "This agent is not logged in at the Backer server. Check its user name and password.");
            }

            result = await hannibalServiceClient.ProcessOAuth2ResultAsync(
                httpRequest, code, state, null, null, cancellationToken);
        }

        if (null == result)
        {
            throw new UnauthorizedAccessException(
                "The Backer server rejected the login. It may have expired, or belong to another Backer user than this agent.");
        }

        afterAuthUri = result.AfterAuthUri;

        /*
         * If the server was unable to process the result, report the reason back
         * to the page the authentication was triggered from.
         */
        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            logger.LogError("OAuth2 result reported error \"{Error}\": {ErrorDescription}",
                result.Error, result.ErrorDescription);

            if (string.IsNullOrWhiteSpace(afterAuthUri))
            {
                /*
                 * Without a return url there is nothing we could redirect to.
                 */
                return Results.BadRequest($"OAuth2 authentication failed: {result.Error}");
            }

            return Results.Redirect(_withOAuthError(afterAuthUri, result.Error), permanent: false);
        }

        /*
         * After return, we need to have a redirect to the original url.
         */
        return Results.Redirect(result.AfterAuthUri, permanent: false);
    }
    catch (Exception e)
    {
        logger.LogError(e, "Unable to process the OAuth2 callback: {Message}", e.Message);

        if (!string.IsNullOrWhiteSpace(afterAuthUri))
        {
            return Results.Redirect(_withOAuthError(afterAuthUri, e.Message), permanent: false);
        }

        return Results.BadRequest($"OAuth2 authentication failed: {e.Message}");
    }
})
.WithName("DropboxOAuthCallback")
.RequireHost($"*:{LocalRequestGuard.OAuth2ReturnPort}");
;




// Configure middleware pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
// app.UseAntiforgery();

// Health check endpoint
app.MapHealthChecks("/health");

// Map SignalR hub for BackerControl (local desktop control panel)
app.MapHub<BackerAgent.Hubs.BackerControlHub>("/backercontrolhub");

// Global error handler
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception ex)
    {
        var logger = context.RequestServices
            .GetRequiredService<ILogger<Program>>();
        
        logger.LogError(ex, "An unhandled exception occurred");

        context.Response.StatusCode = 500;
        await context.Response.WriteAsJsonAsync(new 
        {
            error = "An unexpected error occurred",
            requestId = context.TraceIdentifier
        });
    }
});


app.Run();


/// <summary>
/// Marker type so tests can host this agent with
/// <c>WebApplicationFactory&lt;BackerAgentHost&gt;</c>, which only needs some
/// public type from the entry assembly.
///
/// Deliberately not <c>public partial class Program</c>, the hook
/// <c>Api/Program.cs:821</c> uses: both assemblies would then export a
/// <c>Program</c> in the global namespace, and a test project referencing the
/// API and the agent together - which the full-loop suite does - could not name
/// either without an extern alias.
/// </summary>
public sealed class BackerAgentHost
{
}