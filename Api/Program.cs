using System.Text;
using Api;
using Api.Configuration;
using Hannibal;
using Hannibal.Client;
using Hannibal.Configuration;
using Hannibal.Data;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Tools;


var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddUserSecrets<Program>();

builder.Logging.AddSimpleConsole(options =>
{
    options.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
});
builder.Logging.SetMinimumLevel(LogLevel.Debug);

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


// Configure HTTP logging
builder.Services.AddHttpLogging(logging =>
{
    logging.LoggingFields = HttpLoggingFields.All;
    logging.RequestHeaders.Add("Authorization");
    logging.ResponseHeaders.Add("Content-Type");
});

builder.Services.Configure<ApiOptions>(
    builder.Configuration.GetSection("Api"));

builder.Services.AddDataProtection();

// Add application services
builder.Services
        // Application 
    .AddHannibalService(builder.Configuration)
        // Server side backoffice to process and maintain jobs
    .AddHannibalBackofficeService(builder.Configuration)
    ;

builder.Services.AddScoped<ITokenService, TokenService>();

builder.Services.AddSingleton<HttpBaseUrlAccessor>();


builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!))
        };
        // 🔍 Hook into JWT events for debugging
        options.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = context =>
            {
                Console.WriteLine($"❌ Authentication failed: {context.Exception.Message}");
                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                /*
                 * A token outlives the account it was issued for, and its
                 * password. Failing here answers 401 on every route, before any
                 * of them looks for data.
                 */
                var userManager = context.HttpContext.RequestServices
                    .GetRequiredService<UserManager<IdentityUser>>();
                var user = await userManager.GetUserAsync(context.Principal!);
                if (null == user)
                {
                    context.Fail("The user of this token does not exist.");
                    return;
                }

                var tokenService = context.HttpContext.RequestServices.GetRequiredService<ITokenService>();
                if (!tokenService.IsCurrent(context.Principal!, user))
                {
                    context.Fail("The password was changed after this token was issued.");
                    return;
                }

                Console.WriteLine($"✅ Token validated for: {context.Principal.Identity?.Name}");
            },
            OnChallenge = context =>
            {
                Console.WriteLine($"⚠️ Challenge triggered: {context.Error}, {context.ErrorDescription}");
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITokenProvider, HttpContextTokenProvider>();

builder.Services.AddAuthorization();

// builder.Services.AddHostedService<HubConnectionService>();


// Build the application
var app = builder.Build();

// Checked on the final configuration rather than while registering services,
// because a test host adds its configuration only when the host is built.
JwtKeyValidator.Validate(app.Configuration["Jwt:Key"]);

//app.UsePathBase("/api/v1");
app.UseRouting();           // Enables endpoint routing
app.UseAuthentication();    // Parses and validates tokens
app.UseAuthorization();     // Applies authorization policies

/*
 * MapIdentityApi always maps the registration route, so closing it has to
 * happen in front of it. Looking at the matched endpoint instead of the request
 * path leaves no spelling of the path that slips through.
 */
app.Use(async (context, next) =>
{
    if (context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: "/api/auth/v1/register" }
        && !app.Configuration.GetValue<bool>("Registration:Enabled"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next(context);
});

app.MapGroup("/api/auth/v1/").MapIdentityApi<IdentityUser>();

// Configure middleware pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseHttpLogging();
// app.UseAntiforgery();


// Health check endpoint
app.MapHealthChecks("/health");

app.UseStaticFiles();

app.MapHub<HannibalHub>("/hannibal");

#region Users
/*
 * Users
 */

app.MapPost("/api/authb/v1/token", async (
    SignInManager<IdentityUser> signInManager,
    UserManager<IdentityUser> userManager,
    ITokenService tokenService,
    LoginRequest loginRequest,
    [FromQuery] long? lifetimeSeconds) =>
    {
        var user = await userManager.FindByEmailAsync(loginRequest.Email);
        if (user == null || !await userManager.CheckPasswordAsync(user, loginRequest.Password))
        {
            return TypedResults.Unauthorized();
        }

        var lifetime = TimeSpan.FromSeconds(Math.Clamp(
            lifetimeSeconds ?? (long)ITokenService.DefaultLifetime.TotalSeconds,
            1, (long)ITokenService.MaxLifetime.TotalSeconds));
        var token = tokenService.CreateToken(user, lifetime);
        Results<Ok<AccessTokenResponse>, EmptyHttpResult, ProblemHttpResult, UnauthorizedHttpResult>
            result = TypedResults.Ok(new AccessTokenResponse
        {
            AccessToken = token,
            ExpiresIn = (long)lifetime.TotalSeconds,
            RefreshToken = ""
        });
        
        return result;
    })
    .DisableAntiforgery()
    .WithName("Token");


app.MapGet("/api/hannibal/v1/version", () => Tools.VersionInfo.Current)
    .RequireAuthorization()
    .WithName("GetVersion");


app.MapGet("/api/hannibal/v1/users/{id}", async (
        IHannibalService higginsService,
        int id,
        CancellationToken cancellationToken) =>
    {
        if (-1 != id)
        {
            return Results.Unauthorized();
        }
        IdentityUser? result = await higginsService.GetUserAsync(id, cancellationToken);
        if (null != result)
        {
            // Never the whole user, it carries the password hash.
            return Results.Ok(new { result.Id, result.UserName, result.Email });
        }
        else
        {
            return Results.NotFound();
        }
    })
    .RequireAuthorization()
    .WithName("GetUser");


// Tells the web frontend whether to offer signing up.
app.MapGet("/api/authb/v1/registration", (IConfiguration configuration) =>
        TypedResults.Ok(new RegistrationStatus
        {
            Enabled = configuration.GetValue<bool>("Registration:Enabled")
        }))
    .WithName("GetRegistrationStatus");


app.MapDelete("/api/authb/v1/deleteUser", async (
        IHannibalService hannibalService,
        string userId,
        CancellationToken cancellationToken) =>
    {
        try
        {
            await hannibalService.DeleteUserAsync(userId, cancellationToken);
            return Results.Ok();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
    })
    .RequireAuthorization()
    .DisableAntiforgery()
    .WithName("DeleteUser");


#region OAuth2
app.MapPost("/api/hannibal/v1/users/triggerOAuth2", async (
    IHannibalService hannibalService,
    OAuth2Params oauth2Params,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await hannibalService.TriggerOAuth2Async(oauth2Params, cancellationToken);
        return Results.Ok(result);
    }
    catch (Exception e)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("TriggerOAuth2");


app.MapGet("/api/hannibal/v1/users/processOAuth2Result", async (
        HttpRequest request,
        IHannibalService higginsService,
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        [FromQuery] string? error_description,
        CancellationToken cancellationToken) =>
{
    try
    {
        var result = await higginsService.ProcessOAuth2ResultAsync(
            request, code, state, error, error_description, cancellationToken);
        
        /*
         * After return, we need to have a redirect to the original url.
         */
        return Results.Ok(result);
    }
    catch (Exception e)
    {
        return Results.InternalServerError();
    }
})
.WithName("DropboxOAuthCallback");

#endregion

#endregion

#region Rules
/*
 * Rules
 */

app.MapGet("/api/hannibal/v1/rules/{ruleId}", async (
    IHannibalService hannibalService,
    int ruleId,
    CancellationToken cancellationToken) =>
{
    try
    {
        var rule = await hannibalService.GetRuleAsync(ruleId, cancellationToken);
        return Results.Ok(rule);
    }
    catch (KeyNotFoundException e)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("GetRule");


app.MapPost("/api/hannibal/v1/rules", async (
    IHannibalService hannibalService,
    Hannibal.Models.Rule rule,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await hannibalService.CreateRuleAsync(rule, cancellationToken);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
    catch (ArgumentException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
})
.RequireAuthorization()
.WithName("CreateRule");


app.MapGet("/api/hannibal/v1/rules", async (
    IHannibalService hannibalService,
    [FromQuery] int? page,
    [FromQuery] int? minState,
    [FromQuery] int? maxState,
    CancellationToken cancellationToken) =>
{
    var rules = await hannibalService.GetRulesAsync(
        new ResultPage
        {
            Offset = 20*(page ?? 0),
            Length = 20
        },
        new RuleFilter
        {
        },
        cancellationToken);
    return rules is not null ? Results.Ok(rules) : Results.Ok(new List<Rule>());
})
.RequireAuthorization()
.WithName("GetRules");

app.MapGet("/api/hannibal/v1/rule-states", async (
    IHannibalService hannibalService,
    CancellationToken cancellationToken) =>
{
    var states = await hannibalService.GetRuleStatesAsync(cancellationToken);
    return Results.Ok(states);
})
.RequireAuthorization()
.WithName("GetRuleStates");


app.MapPut("/api/hannibal/v1/rules/{id}", async (
        IHannibalService hannibalService,
        int id,
        Hannibal.Models.Rule rule,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await hannibalService.UpdateRuleAsync(id, rule, cancellationToken);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException e)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    })
    .RequireAuthorization()
    .WithName("UpdateRule");


app.MapDelete("/api/hannibal/v1/rules/{id}", async (
        IHannibalService hannibalService,
        int id,
        CancellationToken cancellationToken) =>
    {
        try
        {
            await hannibalService.DeleteRuleAsync(id, cancellationToken);
            return Results.Ok();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
    })
    .RequireAuthorization()
    .WithName("DeleteRule");

app.MapPost("/api/hannibal/v1/rules/{id}/run", async (
    IHannibalService hannibalService,
    int id,
    CancellationToken cancellationToken) =>
{
    try
    {
        await hannibalService.RunRuleAsync(id, cancellationToken);
        return Results.Ok();
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
    catch (InvalidOperationException e)
    {
        return Results.Conflict(new { error = e.Message });
    }
})
.RequireAuthorization()
.WithName("RunRule");
    
    

#endregion


#region Jobs
/*
 * Jobs
 */

app.MapGet("/api/hannibal/v1/jobs/{jobId}", async (
    IHannibalService hannibalService,
    int jobId,
    CancellationToken cancellationToken) =>
{
    try
    {
        var job = await hannibalService.GetJobAsync(jobId, cancellationToken);
        return Results.Ok(job);
    }
    catch (KeyNotFoundException e)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("GetJob");


app.MapGet("/api/hannibal/v1/jobs", async (
    IHannibalService hannibalService,
    [FromQuery] int? page,
    [FromQuery] int? minState,
    [FromQuery] int? maxState,
    CancellationToken cancellationToken) =>
{
    var jobs = await hannibalService.GetJobsAsync(
        new ResultPage
        {
            Offset = 20*(page ?? 0), 
            Length = 20
        }, 
        new JobFilter
        {
            MinState = (Job.JobState) (minState ?? (int)Job.JobState.Preparing),
            MaxState = (Job.JobState) (maxState ?? (int)Job.JobState.DoneWithErrors)
        }, 
        cancellationToken);
    return jobs is not null ? Results.Ok(jobs) : Results.Ok(new List<Job>());
})
.RequireAuthorization()
.WithName("GetJobs");


app.MapDelete("/api/hannibal/v1/jobs", async (
    IHannibalService hannibalService,
    CancellationToken cancellationToken) =>
{
    await hannibalService.DeleteFinishedJobsAsync(cancellationToken);
})
.RequireAuthorization();


app.MapPut("/api/hannibal/v1/jobs/operation", async (
    IHannibalService hannibalService,
    [FromQuery] Rule.RuleOperation operation,
    CancellationToken cancellationToken) =>
{
    await hannibalService.UpdateJobsOperationAsync(operation, cancellationToken);
    return Results.Ok();
})
.RequireAuthorization()
.WithName("UpdateJobsOperation");


app.MapPost("/api/hannibal/v1/acquireNextJob", async (
    IHannibalService hannibalService,
    AcquireParams acquireParams,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await hannibalService.AcquireNextJobAsync(acquireParams, cancellationToken);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException e)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("AcquireNextJob");


app.MapPost("/api/hannibal/v1/reportJob", async (
    IHannibalService hannibalService,
    JobStatus jobStatus,
    CancellationToken cancellationToken) =>
{
    var result = await hannibalService.ReportJobAsync(jobStatus, cancellationToken);
    return Results.Ok(result);
})
.RequireAuthorization()
.WithName("ReportJob");

#endregion


#region Lifecycle
/*
 * Lifecycle
 */

app.MapPost("/api/hannibal/v1/shutdown", async (
    IHannibalService hannibalService, CancellationToken cancellationToken) =>
{
    var shutdownResult = await hannibalService.ShutdownAsync(cancellationToken);
    return Results.Ok(shutdownResult);
})
.RequireAuthorization()
.WithName("Shutdown");

#endregion


#region Storages
/*
 * Storages
 */

app.MapGet("/api/hannibal/v1/storages", async (
        IHannibalService higginsService,
        CancellationToken cancellationToken) =>
    {
        var result = await higginsService.GetStoragesAsync(cancellationToken);
        return Results.Ok(result);
    })
    .RequireAuthorization()
    .WithName("GetStorages");

    
app.MapGet("/api/hannibal/v1/computers", async (
        IHannibalService higginsService,
        CancellationToken cancellationToken) =>
    {
        var result = await higginsService.GetComputersAsync(cancellationToken);
        return Results.Ok(result);
    })
    .RequireAuthorization()
    .WithName("GetComputers");


app.MapGet("/api/hannibal/v1/storages/{id}", async (
        IHannibalService higginsService,
        int id,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await higginsService.GetStorageAsync(id, cancellationToken);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
    })
    .RequireAuthorization()
    .WithName("GetStorage");

    
app.MapPut("/api/hannibal/v1/storages/{id}", async (
        IHannibalService higginsService,
        int id,
        Hannibal.Models.Storage storage,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await higginsService.UpdateStorageAsync(id, storage, cancellationToken);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException e)
        {
            return Results.BadRequest(new { error = e.Message });
        }
        catch (InvalidOperationException e)
        {
            return Results.Conflict(new { error = e.Message });
        }
    })
    .RequireAuthorization()
    .WithName("UpdateStorage");


app.MapPost("/api/hannibal/v1/storages", async (
        IHannibalService higginsService,
        Hannibal.Models.Storage storage,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await higginsService.CreateStorageAsync(storage, cancellationToken);
            return Results.Ok(result);
        }
        catch (ArgumentException e)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    })
    .RequireAuthorization()
    .WithName("CreateStorage");


app.MapDelete("/api/hannibal/v1/storages/{id}", async (
        IHannibalService higginsService,
        int id,
        CancellationToken cancellationToken) =>
    {
        try
        {
            await higginsService.DeleteStorageAsync(id, cancellationToken);
            return Results.Ok();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
    })
    .RequireAuthorization()
    .WithName("DeleteStorage");

#endregion


#region Endpoints
/*
 * Endpoints
 */

app.MapGet("/api/hannibal/v1/endpoints", async (
    IHannibalService higginsService,
    CancellationToken cancellationToken) =>
{
    var result = await higginsService.GetEndpointsAsync(cancellationToken);
    return Results.Ok(result);
})
.RequireAuthorization()
.WithName("GetEndpoints");

    
app.MapGet("/api/hannibal/v1/endpoints/{name}", async (
    IHannibalService higginsService,
    string name,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await higginsService.GetEndpointAsync(name, cancellationToken);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("GetEndpoint");

    
app.MapPut("/api/hannibal/v1/endpoints/{id}", async (
    IHannibalService higginsService,
    int id,
    Hannibal.Models.Endpoint endpoint,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await higginsService.UpdateEndpointAsync(id, endpoint, cancellationToken);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
    catch (ArgumentException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
    catch (InvalidOperationException e)
    {
        return Results.Conflict(new { error = e.Message });
    }
})
.RequireAuthorization()
.WithName("UpdateEndpoint");


app.MapPost("/api/hannibal/v1/endpoints", async (
    IHannibalService higginsService,
    Hannibal.Models.Endpoint endpoint,
    CancellationToken cancellationToken) =>
{
    try
    {
        var result = await higginsService.CreateEndpointAsync(endpoint, cancellationToken);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
    catch (ArgumentException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
})
.RequireAuthorization()
.WithName("CreateEndpoint");


app.MapDelete("/api/hannibal/v1/endpoints/{id}", async (
    IHannibalService higginsService,
    int id,
    CancellationToken cancellationToken) =>
{
    try
    {
        await higginsService.DeleteEndpointAsync(id, cancellationToken);
        return Results.Ok();
    }
    catch (KeyNotFoundException)
    {
        return Results.NotFound();
    }
})
.RequireAuthorization()
.WithName("DeleteEndpoint");

#endregion


#region Config
/*
 * Config
 */

app.MapGet("/api/hannibal/v1/config/export", async (
        IHannibalService hannibalService,
        [FromQuery] bool includePasswords,
        [FromQuery] bool includeInactive,
        CancellationToken cancellationToken) =>
    {
        var result = await hannibalService.ExportConfigAsync(includePasswords, includeInactive, cancellationToken);
        return Results.Ok(result);
    })
    .RequireAuthorization()
    .WithName("ExportConfig");

    
app.MapPost("/api/hannibal/v1/config/import", async (
        IHannibalService hannibalService,
        [FromBody] ConfigImportRequest request,
        CancellationToken cancellationToken) =>
    {
        var result = await hannibalService.ImportConfigAsync(request.ConfigJson, request.MergeStrategy, cancellationToken);
        return Results.Ok(result);
    })
    .RequireAuthorization()
    .WithName("ImportConfig");

#endregion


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


// Bring the database schema up to date right after building the application.
// A test host (or any deployment that manages migrations out of band) can opt
// out via the Hannibal:SkipStartupMigration configuration flag.
if (!app.Configuration.GetValue<bool>("Hannibal:SkipStartupMigration"))
{
    using (var scope = app.Services.CreateScope())
    {
        var hannibalContext = scope.ServiceProvider.GetRequiredService<HannibalContext>();
        await StartupMigrator.MigrateAsync(hannibalContext, app.Logger);
    }
}

using (var scope = app.Services.CreateScope())
{
    await OAuthClientSecrets.ApplyAsync(
        scope.ServiceProvider.GetRequiredService<HannibalContext>(),
        scope.ServiceProvider.GetRequiredService<IOptions<OAuthOptions>>().Value,
        app.Logger);
}


app.Logger.LogInformation("Api {Version} starts.", Tools.VersionInfo.Current);
app.Run();


/// <summary>
/// Required so that Microsoft.AspNetCore.Mvc.Testing's WebApplicationFactory&lt;Program&gt;
/// can reference the implicitly generated Program class of these top-level statements.
/// </summary>
public partial class Program
{
}