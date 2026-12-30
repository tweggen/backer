using Microsoft.Extensions.Configuration;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace Tools;

public class ConfigHelper<TOptions> : IDisposable where TOptions : class, new()
{

    private readonly string _configFilePath;
    private readonly PhysicalFileProvider _files;
    public IConfigurationRoot Configuration { get; }

    private ILogger<ConfigHelper<TOptions>> _logger;
    private readonly object _updateLock = new();
    
    /// <param name="configDirectory">
    /// Where to look for appsettings/config.json. Leave null for the usual
    /// resolution (the working directory in interactive development, the
    /// config directory of the machine when running as a service, on Linux
    /// that of the user). Tests pass a
    /// throwaway directory so a host under test cannot pick up the real
    /// service configuration of the machine it runs on.
    /// </param>
    public ConfigHelper(
        ILogger<ConfigHelper<TOptions>> logger,
        Func<IConfigurationBuilder, IConfigurationBuilder> conf,
        string appName = "Backer",
        string? configDirectory = null)
    {
        _logger = logger;

        if (configDirectory is null)
        {
            if (EnvironmentDetector.IsInteractiveDev())
            {
                configDirectory = Directory.GetCurrentDirectory();
            }
            else
            {
                configDirectory = EnvironmentDetector.GetConfigDir(appName);
                EnvironmentDetector.EnsureDirectory(configDirectory);
            }
        }

        _logger.LogInformation($"Using configDirectory {configDirectory},");

        _configFilePath = Path.Combine(configDirectory, "config.json");
        
        var envName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                      ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") 
                      ?? "Production"; 
        
        var machine = GetMachineName();

        _logger.LogInformation($"envName = {envName}, machine = {machine}");
        
        _files = new PhysicalFileProvider(configDirectory);
        var builder = new ConfigurationBuilder()
            .SetFileProvider(_files)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
            .AddJsonFile($"appsettings.{envName}.json", optional: true, reloadOnChange: true) 
            .AddJsonFile($"appsettings.{envName}.{machine}.json", optional: true, reloadOnChange: true)            
            .AddJsonFile("config.json", optional: true, reloadOnChange: true);
        builder = conf(builder);
        builder = builder
            .AddEnvironmentVariables()
            .AddCommandLine(Environment.GetCommandLineArgs());

        Configuration = builder.Build();
    }

    /// <summary>
    /// Stop watching the files.
    /// </summary>
    public void Dispose()
    {
        (Configuration as IDisposable)?.Dispose();
        _files.Dispose();
    }

    /// <summary>
    /// Load what <see cref="Save"/> wrote.
    /// </summary>
    public TOptions Load()
    {
        if (!File.Exists(_configFilePath))
            return new TOptions();

        return new ConfigurationBuilder()
            .AddJsonFile(_configFilePath)
            .Build()
            .GetSection(_sectionName())
            .Get<TOptions>() ?? new TOptions();
    }

    /// <summary>
    /// Changes what is stored and keeps the rest, also if somebody else does the same just now.
    /// </summary>
    public void Update(Action<TOptions> change)
    {
        lock (_updateLock)
        {
            var stored = Load();
            change(stored);
            Save(stored);
        }
    }

    /// <summary>
    /// Save the full options object atomically. Other sections of the file stay.
    /// </summary>
    public void Save(TOptions options)
    {
        // Read as the configuration reads it: people may have written it by hand.
        var file = File.Exists(_configFilePath)
            ? JsonNode.Parse(File.ReadAllText(_configFilePath),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : new JsonObject();

        file[_sectionName()] = JsonSerializer.SerializeToNode(options,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

        PrivateFile.Write(_configFilePath, file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string _sectionName()
    {
        var sectionName = typeof(TOptions).Name;
        return sectionName.EndsWith("Options", StringComparison.OrdinalIgnoreCase)
            ? sectionName.Substring(0, sectionName.Length - "Options".Length)
            : sectionName;
    }

    /// <summary>
    /// Get the machine name, preferring LocalHostName on macOS since
    /// Environment.MachineName can return unexpected values (e.g., Android emulator IDs).
    /// </summary>
    private static string GetMachineName()
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("scutil", "--get LocalHostName")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                if (process != null)
                {
                    var output = process.StandardOutput.ReadToEnd().Trim();
                    process.WaitForExit();
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        return output;
                    }
                }
            }
            catch
            {
                // Fall through to default
            }
        }
        
        return Environment.MachineName;
    }
}