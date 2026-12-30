using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using WorkerRClone.Configuration;
using WorkerRClone.Models;

namespace YourBacker;

public partial class ConfigWindow : Window
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri("http://localhost:5931") };
    private bool _isSaving = false;

    /// <summary>
    /// The account whose password the agent has. For this one the password can
    /// be left empty to keep it; the agent never sends it here.
    /// </summary>
    private string? _accountWithPassword;

    public ConfigWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;

        // This window may belong to a YourBacker without a connection to the agent's hub.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (s, e) => await ShowComputerNoticeAsync();
        Loaded += (s, e) => timer.Start();
        Closed += (s, e) => timer.Stop();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        try
        {
            var config = await _http.GetFromJsonAsync<AgentConfig>("/config");
            
            CloudUrlTextBox.Text = config?.UrlSignalR ?? "";
            EmailTextBox.Text = config?.BackerUsername ?? "";
            PasswordBox.Text = "";
            AutostartCheckBox.IsChecked = config?.Autostart ?? false;
            SetAccountWithPassword(config is { HasPassword: true } ? config.BackerUsername : null);
        }
        catch (HttpRequestException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading config: {ex.Message}");
            
            // Set defaults on error
            CloudUrlTextBox.Text = "";
            EmailTextBox.Text = "";
            PasswordBox.Text = "";
            AutostartCheckBox.IsChecked = false;
        }

        await ShowVersionsAsync();
        await ShowComputerNoticeAsync();
    }

    /// <summary>Until somebody has chosen the computer, which the agent hears from the server.</summary>
    private async Task ShowComputerNoticeAsync()
    {
        try
        {
            var state = await _http.GetFromJsonAsync<RCloneServiceState>("/status");
            var names = state?.StoragesWithoutComputer ?? [];
            ComputerText.Text =
                $"Backups of {string.Join(", ", names.Select(name => $"“{name}”"))} wait. "
                + "Please choose the computer on the Storages page of the website. "
                + $"This one is called {Environment.MachineName}.";
            ComputerText.IsVisible = names.Count > 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading the agent's state: {ex.Message}");
        }
    }

    private async Task ShowVersionsAsync()
    {
        // Also what an agent before 1.3.0 leads to: it answers in another form.
        var agent = "version unknown";
        try
        {
            if (await _http.GetFromJsonAsync<Tools.VersionInfo>("/version") is { Version: not null } version)
            {
                agent = version.ToString();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading the agent's version: {ex.Message}");
        }

        VersionText.Text = $"YourBacker {Tools.VersionInfo.Current}\nAgent {agent}";
    }

    private void SetAccountWithPassword(string? account)
    {
        _accountWithPassword = account;
        PasswordBox.Watermark = account != null ? "Leave empty to keep" : null;
    }

    private void ClearAllErrors()
    {
        CloudUrlErrorText.Text = "";
        CloudUrlErrorText.IsVisible = false;
        EmailErrorText.Text = "";
        EmailErrorText.IsVisible = false;
        PasswordErrorText.Text = "";
        PasswordErrorText.IsVisible = false;
        StatusText.IsVisible = false;
    }

    private void SetError(TextBlock errorTextBlock, string message)
    {
        errorTextBlock.Text = message;
        errorTextBlock.IsVisible = true;
    }

    private void SetStatus(string message, bool isSuccess)
    {
        StatusText.Text = message;
        StatusText.Foreground = isSuccess ? Brushes.Green : Brushes.Orange;
        StatusText.IsVisible = true;
    }

    /// <summary>
    /// Validates input fields on the client side.
    /// Returns true if all validations pass.
    /// </summary>
    private bool ValidateInputs()
    {
        ClearAllErrors();
        bool isValid = true;

        // Validate Cloud URL
        var cloudUrl = CloudUrlTextBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(cloudUrl))
        {
            SetError(CloudUrlErrorText, "Cloud Service URL is required.");
            isValid = false;
        }
        else if (!Uri.TryCreate(cloudUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            SetError(CloudUrlErrorText, "Please enter a valid URL (http:// or https://).");
            isValid = false;
        }

        // Validate Email
        var email = EmailTextBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(email))
        {
            SetError(EmailErrorText, "Email is required.");
            isValid = false;
        }
        else if (!email.Contains('@') || !email.Contains('.'))
        {
            SetError(EmailErrorText, "Please enter a valid email address.");
            isValid = false;
        }

        // Validate Password
        var password = PasswordBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(password)
            && !string.Equals(email, _accountWithPassword, StringComparison.OrdinalIgnoreCase))
        {
            SetError(PasswordErrorText, "The password of this account is required.");
            isValid = false;
        }

        return isValid;
    }

    private AgentConfigUpdate BuildOptionsFromForm()
    {
        return new AgentConfigUpdate(
            UrlSignalR: CloudUrlTextBox.Text?.Trim() ?? "",
            BackerUsername: EmailTextBox.Text?.Trim() ?? "",
            BackerPassword: PasswordBox.Text ?? "",
            Autostart: AutostartCheckBox.IsChecked ?? false);
    }

    /// <summary>
    /// Result of attempting to save configuration to the local BackerAgent service.
    /// </summary>
    private enum SaveResult
    {
        Success,
        RestartRequired,
        ServerError,
        Timeout,
        ServiceNotRunning
    }

    /// <summary>
    /// Attempts to save the configuration to the local BackerAgent service.
    /// Returns the result and handles displaying appropriate error messages.
    /// </summary>
    private async Task<SaveResult> TrySaveConfigAsync(AgentConfigUpdate options)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
            var response = await _http.PutAsJsonAsync("/config", options, cts.Token);
            
            if (response.IsSuccessStatusCode)
            {
                SetAccountWithPassword(options.BackerUsername);

                // Saved, but the agent keeps its previous account until a restart.
                var notice = (await response.Content.ReadAsStringAsync()).Trim('"');
                if (notice.Length > 0)
                {
                    SetError(EmailErrorText, notice);
                    return SaveResult.RestartRequired;
                }

                return SaveResult.Success;
            }
            
            // Server returned an error - parse and display it
            var errorMessage = await response.Content.ReadAsStringAsync();
            
            // Try to map server errors to specific fields
            if (errorMessage.Contains("Cloud URL", StringComparison.OrdinalIgnoreCase))
            {
                SetError(CloudUrlErrorText, errorMessage);
            }
            else if (errorMessage.Contains("username", StringComparison.OrdinalIgnoreCase))
            {
                SetError(EmailErrorText, errorMessage);
            }
            else if (errorMessage.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                SetError(PasswordErrorText, errorMessage);
            }
            else
            {
                // Generic server error - show on the Cloud URL field as it's the "connection" field
                SetError(CloudUrlErrorText, $"Server error: {errorMessage}");
            }
            return SaveResult.ServerError;
        }
        catch (OperationCanceledException)
        {
            return SaveResult.Timeout;
        }
        catch (HttpRequestException ex)
        {
            // Local BackerAgent service is not running - this is a valid scenario
            System.Diagnostics.Debug.WriteLine($"BackerAgent not reachable: {ex.Message}");
            return SaveResult.ServiceNotRunning;
        }
    }

    private async void OnApplyClicked(object? sender, RoutedEventArgs e)
    {
        // Prevent re-triggering while a request is in flight
        if (_isSaving)
        {
            return;
        }

        // First, perform client-side validation
        if (!ValidateInputs())
        {
            return;
        }

        var options = BuildOptionsFromForm();
        _isSaving = true;

        try
        {
            var result = await TrySaveConfigAsync(options);
            
            switch (result)
            {
                case SaveResult.Success:
                    SetStatus("Configuration applied successfully.", isSuccess: true);
                    break;
                case SaveResult.Timeout:
                case SaveResult.ServiceNotRunning:
                    SetError(CloudUrlErrorText, "Internal error: BackerAgent service not reachable.");
                    break;
                // ServerError and RestartRequired already set their own message
            }
        }
        finally
        {
            _isSaving = false;
        }
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        // Prevent re-triggering while a request is in flight
        if (_isSaving)
        {
            return;
        }

        // First, perform client-side validation
        if (!ValidateInputs())
        {
            return;
        }

        var options = BuildOptionsFromForm();
        _isSaving = true;

        try
        {
            var result = await TrySaveConfigAsync(options);
            
            switch (result)
            {
                case SaveResult.Success:
                    Close();
                    break;
                case SaveResult.Timeout:
                case SaveResult.ServiceNotRunning:
                    SetError(CloudUrlErrorText, "Internal error: BackerAgent service not reachable.");
                    break;
                // ServerError and RestartRequired already set their own message
            }
        }
        finally
        {
            _isSaving = false;
        }
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
