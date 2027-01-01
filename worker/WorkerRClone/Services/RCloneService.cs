using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Hannibal;
using Hannibal.Client;
using Hannibal.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OAuth2.Client;
using Tools;
using WorkerRClone.Client;
using WorkerRClone.Client.Models;
using WorkerRClone.Configuration;
using WorkerRClone.Models;
using WorkerRClone.Services.Utils;

namespace WorkerRClone.Services;

public class RCloneService : BackgroundService
{
    internal RCloneServiceState _state = new();
    internal RCloneStateMachine? _stateMachine;
    
    /**
     * What "Start" and "Stop" said last, or true after an automatic start. It outlives the
     * restart of rclone for new tokens. As long as it is null, Autostart decides.
     */
    internal bool? _shouldRun;
    
    private object _lo = new();
    
    private string _ownerId;
    internal readonly JobSlots _jobSlots = new();
    
    internal ILogger<RCloneService> _logger;
    private ProcessManager _processManager;
    private HubConnection _hannibalConnection;  // CLIENT role: connects to Hannibal
    private bool _isConnectionSubscribed = false;

    private RCloneServiceOptions? _options = null;
    internal bool _areOptionsValid = true;

    // internal so a test can prove no process was launched.
    internal Process? _processRClone;
    internal HttpClient? _rcloneHttpClient;

    // Whoever removes a job from here before it has finished stops it and reports its end.
    private SortedDictionary<int, RunningJobInfo> _runningJobs = new();

    // internal so a test does not have to wait that long.
    internal TimeSpan _maxSilence = JobReporting.AgentGivesUpAfter;
    internal TimeSpan _checkInterval = TimeSpan.FromSeconds(5);

    internal readonly LocalFolders _localFolders;

    /**
     * Only one job at a time logs in to its storages. Two for the same cloud would refresh the
     * same token, which some clouds accept only once. Never wait for a drive with this in hand.
     */
    private readonly SemaphoreSlim _storageLogin = new(1, 1);

    private readonly SilenceWatch _silenceWatch = new();

    // How long to wait until rclone has really ended a transfer.
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(5);

    // Stderr error lines parsed from rclone output (includes file paths)
    private readonly object _stderrErrorsLock = new();
    // internal so a test can observe what _handleStderrLine collected.
    internal readonly List<string> _stderrErrors = new();

    // Count of consecutive token-related errors detected on rclone stderr.
    // Set by _readPrintLog, read and reset by the polling loop.
    // internal so a test can observe what _handleStderrLine classified.
    internal volatile int _stderrTokenErrorCount = 0;
    private const int _stderrTokenErrorThreshold = 3;

    // Safety-net polling: re-fetch jobs periodically in case SignalR events were missed.
    private DateTime _lastJobPollUtc = DateTime.MinValue;
    private static readonly TimeSpan _jobPollInterval = TimeSpan.FromSeconds(120);

    // How often SkipJobAcquisition declined a fetch. internal so a test can
    // await "the fetch path fired and was refused" instead of sleeping.
    internal int _skippedJobFetchCount = 0;

    // Timeout for stalled OAuth2 jobs with no activity (5 minutes)
    private static readonly TimeSpan _oauth2InactivityTimeout = TimeSpan.FromMinutes(5);

    // Rate limiting for mid-job token refresh restarts
    private DateTime _lastTokenRefreshRestart = DateTime.MinValue;
    private int _tokenRefreshRestartCount = 0;
    private const int _maxTokenRefreshRestarts = 3;
    private static readonly TimeSpan _tokenRefreshRestartCooldown = TimeSpan.FromMinutes(5);
    
    private readonly Channel<RCloneServiceParams> _taskChannel = Channel.CreateUnbounded<RCloneServiceParams>();
    
    private bool _isStarted = false;
    
    private readonly IServiceScopeFactory _serviceScopeFactory;

    /**
     * Address and login of the rclone we started, see _startRCloneProcess.
     */
    private string? _startedRCloneUrl = null;
    private readonly INetworkIdentifier _networkIdentifier;
    private readonly IComputerIdentifier _computerIdentifier;
    private readonly StoragesWithoutComputer _storagesWithoutComputer;
    
    private RCloneConfigManager? _configManager = null;
    internal IReadOnlyList<Storage> _listStorages;
    internal RCloneStorages _rcloneStorages;
    
    // Callbacks for external notification (used by BackerControlHub)
    public Action<RCloneServiceState>? OnStateChanged { get; set; }
    public Action<JobTransferStatsResult>? OnTransferStatsChanged { get; set; }

    public RCloneService(
        ILogger<RCloneService> logger,
        ProcessManager processManager,
        RCloneStorages rcloneStorages,
        IOptionsMonitor<RCloneServiceOptions> optionsMonitor,
        Dictionary<string, HubConnection> connections,
        IServiceScopeFactory serviceScopeFactory,
        ConfigHelper<RCloneServiceOptions> configHelper,
        INetworkIdentifier networkIdentifier,
        IComputerIdentifier computerIdentifier,
        StoragesWithoutComputer storagesWithoutComputer)
    {
        // Unique among all computers: by this name the server knows whose job it is.
        _ownerId = $"worker-rclone-{Guid.NewGuid():N}";
        
        _logger = logger;
        _logger.LogInformation($"RCloneService: Starting {_ownerId}.");
        
        _localFolders = new LocalFolders(logger);
        _processManager = processManager;
        _options = optionsMonitor.CurrentValue;
        _rcloneStorages = rcloneStorages;
        
        optionsMonitor.OnChange(async updated =>
        {
            _logger.LogInformation($"RCloneService: options changed to {updated}.");

            if (_state.State == RCloneServiceState.ServiceState.Starting
                || _state.State == RCloneServiceState.ServiceState.WaitConfig
                || _state.State == RCloneServiceState.ServiceState.WaitStart)
            {
                _logger.LogInformation("Using options.");
                _options = updated;
                _areOptionsValid = true;

                /*
                 * Not started yet: StartAsync is still to check the configuration, and then
                 * finds this one. The agent itself changes it that early, see ComputerIdentifier.
                 */
                if (_stateMachine == null)
                {
                    return;
                }
                
                /*
                 * Note: CheckConfig will also start the operation if autostart
                 * has been set by the update.
                 */
                await _checkConfig();
            }
            else
            {
                // AgentLogin reads the password by itself.
                _logger.LogWarning(
                    "RCloneService: Options changed in state {state}. A new password applies from now on, everything else after a restart.",
                    _state.State);
            }
        });
        
        _hannibalConnection = connections["hannibal"];
        _serviceScopeFactory = serviceScopeFactory;
        
        _networkIdentifier = networkIdentifier;
        _networkIdentifier.NetworkChanged += _onNetworkChanged;

        _computerIdentifier = computerIdentifier;
        _storagesWithoutComputer = storagesWithoutComputer;
        _storagesWithoutComputer.Changed += () => OnStateChanged?.Invoke(GetState());
        
        _logger.LogInformation($"RCloneService: Network initially is {_networkIdentifier.GetCurrentNetwork()}.");
    }


    /**
     * The address to talk to rclone on, login included: the configured
     * RCloneUrl, which is how a test points us at a stub, or that of the rclone
     * we started. Null while there is none. One that somebody else started is
     * never used: whoever listens there would get our users' credentials.
     */
    private string? _rcloneUrl()
        => !string.IsNullOrWhiteSpace(_options?.RCloneUrl) ? _options.RCloneUrl
            : _processRClone is { HasExited: false } ? _startedRCloneUrl
            : null;


    private string _rcloneConfigFile()
    {
        return Path.Combine(_rcloneConfigDir(), "backer-rclone.conf");
    }


    /**
     * Where backer-rclone.conf lives: the configured directory when one is
     * given, otherwise the machine's Backer config directory.
     *
     * The override exists because this file is rewritten on every startup and
     * on every backend login. A hosted agent without it would edit the real
     * rclone configuration of the machine running the tests.
     */
    private string _rcloneConfigDir()
    {
        var configured = _options?.ConfigDirectory;
        return !string.IsNullOrWhiteSpace(configured)
            ? configured!
            : Tools.EnvironmentDetector.GetConfigDir("Backer");
    }
    

    private void _onNetworkChanged(object sender, EventArgs e)
    {
        _logger.LogInformation($"RCloneService: Network changed to {(e as NetworkChangedEventArgs)!.NetworkName}.");
    }
    
    
    public override void Dispose()
    {
        _stopRCloneProcess();
        base.Dispose();
    }


    /**
     * Stop our rclone, if it runs. Nobody else can use it, as only we know its
     * login, but it would go on working with the credentials it has.
     */
    private void _stopRCloneProcess()
    {
        var processRClone = _processRClone;
        _processRClone = null;
        processRClone?.Kill();
        processRClone?.Dispose();
    }


    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("RCloneService: Starting ExecuteAsync.");
        bool wasStart = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            /*
             * Before asking for work: after a pause, such as a sleeping computer, the
             * server may have given up on a job that still runs here. The report
             * claims it back, otherwise we would be handed its repetition.
             */
            try
            {
                await _checkFinishedJobs(cancellationToken);
            }
            catch (Exception e)
            {
                _logger.LogError($"Exception while checking for finished jobs in Execute Async: {e}");
            }

            switch (_state.State)
            {
                case RCloneServiceState.ServiceState.Starting:
                case RCloneServiceState.ServiceState.CheckOnline:
                case RCloneServiceState.ServiceState.BackendsLoggingIn:
                case RCloneServiceState.ServiceState.CheckRCloneProcess:
                case RCloneServiceState.ServiceState.WaitConfig:
                case RCloneServiceState.ServiceState.StartRCloneProcess:
                case RCloneServiceState.ServiceState.RestartingForReauth:
                case RCloneServiceState.ServiceState.Exiting:
                    /*
                     * No action required,
                     */
                    break;
                
                case RCloneServiceState.ServiceState.Running:
                    /*
                     * If we transitioned to start and haven't started before, do now.
                     */
                    if (!wasStart)
                    {
                        wasStart = true;
                        try
                        {
                            /*
                             * Initially, we trigger reading all matching todos from hannibal.
                             * Whatever we got we execute.
                             * If we have nothing, we sleep until receiving an signalr update.
                             */
                            _triggerFetchJobAsync(cancellationToken);
                            _lastJobPollUtc = DateTime.UtcNow;
                        }
                        catch (Exception e)
                        {
                            wasStart = false;
                            _logger.LogError($"Exception while Startup in Execute Async: {e}");
                        }
                    }
                    else if (DateTime.UtcNow - _lastJobPollUtc >= _jobPollInterval
                             || _jobSlots.ShallAskAgain(_options?.MaxSmbConnections))
                    {
                        /*
                         * Safety-net: periodically poll for jobs in case SignalR
                         * events were missed (e.g. during a brief disconnection).
                         */
                        _lastJobPollUtc = DateTime.UtcNow;
                        _triggerFetchJobAsync(cancellationToken);
                    }

                    break;
            }
            await Task.Delay(_checkInterval, cancellationToken);
        }
        _logger.LogInformation("RCloneService: Exiting ExecuteAsync.");
    }


    private async Task _checkFinishedJobs(CancellationToken cancellationToken)
    {
        if (_rcloneHttpClient == null)
        {
            return;  // Silent return - called frequently, would be noisy
        }

        // Fast path: if rclone stderr shows repeated token errors, trigger
        // reauth immediately instead of waiting for the inactivity timeout.
        if (_stderrTokenErrorCount >= _stderrTokenErrorThreshold)
        {
            _logger.LogWarning(
                "Detected {count} token-related errors on rclone stderr, triggering early token refresh.",
                _stderrTokenErrorCount);
            _stderrTokenErrorCount = 0;

            // Find the first running job with an OAuth2 endpoint to drive the refresh.
            RunningJobInfo? oauthJob = null;
            lock (_lo)
            {
                oauthJob = _runningJobs.Values.FirstOrDefault(r => r.HasOAuth2Endpoint);
            }

            if (oauthJob != null)
            {
                bool didRestart = await _tryMidJobTokenRefreshAsync(oauthJob, cancellationToken);
                if (didRestart) return;
            }
        }

        SortedDictionary<int, RunningJobInfo> mapJobs;
        lock (_lo)
        {
            mapJobs = new SortedDictionary<int, RunningJobInfo>(_runningJobs);
        }

        var rcloneClient = new RCloneClient(_rcloneHttpClient);

        // Get current transfer stats to check for activity
        JobStatsResult? currentStats = null;
        try
        {
            currentStats = await rcloneClient.GetJobStatsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug($"RCloneService: Unable to get job stats: {ex.Message}");
        }

        // First all results, as rclone soon forgets them. The server may not answer below.
        var known = new List<RunningJobInfo>();
        foreach (var runningJobInfo in mapJobs.Values)
        {
            try
            {
                if (runningJobInfo is { FinalStatus: null, IsListing: false })
                {
                    var jobStatus = await rcloneClient.GetJobStatusAsync(runningJobInfo.RCloneJobId, cancellationToken);
                    if (jobStatus.finished)
                    {
                        await _setFinalStatusAsync(rcloneClient, runningJobInfo, jobStatus, cancellationToken);
                    }
                    else
                    {
                        _logger.LogInformation($"Job Status for {runningJobInfo.Job.Id} is {jobStatus}.");
                    }
                }

                known.Add(runningJobInfo);
            }
            catch (HttpRequestException)
            {
                _logger.LogDebug("RCloneService: Unable to check jobs - rclone not available");
                break;
            }
            catch (TaskCanceledException ex) when (ex.CancellationToken != cancellationToken)
            {
                _logger.LogDebug("RCloneService: Unable to check jobs - rclone does not answer");
                break;
            }
            catch (Exception)
            {
                // Job-specific error (e.g., job ceased to exist) - continue to next job
            }
        }

        foreach (var runningJobInfo in known)
        {
            // Each report may take a while.
            await _endSilentJobsAsync(cancellationToken);
            lock (_lo)
            {
                if (!_isKnown(runningJobInfo))
                {
                    // Ended by us in the meantime.
                    continue;
                }
            }

            int jobId = runningJobInfo.Job.Id;
            try
            {
                if (runningJobInfo.FinalStatus != null)
                {
                    await _reportAsync(runningJobInfo.FinalStatus, cancellationToken);
                    lock (_lo)
                    {
                        if (_isKnown(runningJobInfo))
                        {
                            _runningJobs.Remove(runningJobInfo.RCloneJobId);
                        }
                    }

                    runningJobInfo.Slot.Dispose();

                    if (runningJobInfo.FinalStatus.State == Job.JobState.DoneSuccess)
                    {
                        // Reset token refresh restart count after successful job completion
                        _tokenRefreshRestartCount = 0;
                    }
                }
                else
                {
                    // Check for stalled OAuth2 job timeout
                    bool shouldTimeout = await _checkOAuth2InactivityTimeoutAsync(
                        runningJobInfo, currentStats, cancellationToken);

                    if (shouldTimeout)
                    {
                        // Attempt mid-job token refresh before giving up
                        bool didRestart = await _tryMidJobTokenRefreshAsync(runningJobInfo, cancellationToken);
                        if (didRestart)
                        {
                            // State machine is transitioning to RestartingForReauth,
                            // all jobs have been reported — stop checking
                            return;
                        }

                        // Token refresh not possible or failed — fall through to existing timeout behavior
                        _logger.LogWarning(
                            "Job {jobId} timed out: OAuth2 endpoint with expired token and no activity for {timeout}.",
                            jobId, _oauth2InactivityTimeout);

                        await _endJobsAsync(j => j == runningJobInfo, Job.JobState.DoneFailure, cancellationToken);
                    }
                    else
                    {
                        // TXWTODO: Throttle the amount of reportjobasync calls.
                        var reportedAt = DateTime.UtcNow;
                        var reportRes = await _reportAsync(
                            new() { JobId = jobId, State = Job.JobState.Executing, Owner = _ownerId },
                            cancellationToken);
                        if (reportRes.Status == -1)
                        {
                            _logger.LogWarning(
                                "Job {jobId} is no longer ours, stopping it. Its repetition may already run.",
                                jobId);
                            await _endJobsAsync(j => j == runningJobInfo, null, cancellationToken);
                        }
                        else
                        {
                            runningJobInfo.LastAcceptedAt = reportedAt;
                        }
                    }
                }
            }
            catch (HttpRequestException e) when (e.StatusCode is null or HttpStatusCode.Unauthorized)
            {
                _logger.LogDebug("RCloneService: Unable to report jobs - server not available");
                break;
            }
            catch (TaskCanceledException ex) when (ex.CancellationToken != cancellationToken)
            {
                _logger.LogDebug("RCloneService: Unable to report jobs - server does not answer");
                break;
            }
            catch (Exception)
            {
                // The server may accept the reports of the other jobs.
            }
        }

        await _endSilentJobsAsync(cancellationToken);
    }

    /// <summary>
    /// Ends the transfers that the server has not heard of for too long. It cannot be reached or
    /// refuses our password, and is about to give these jobs to somebody else, who would then write
    /// to the same folder. A finished transfer does no harm any more, so its result is kept.
    /// </summary>
    private Task _endSilentJobsAsync(CancellationToken cancellationToken)
    {
        _silenceWatch.Tick(DateTime.UtcNow);
        return _endJobsAsync(
            j => j.FinalStatus == null && _silenceWatch.IsTooLong(j.LastAcceptedAt, _maxSilence),
            Job.JobState.DoneFailure, cancellationToken);
    }

    /// <summary>
    /// Whether we have not ended the job in the meantime. Its id alone does not tell: rclone
    /// counts from 1 again after a restart. To be called with the lock held.
    /// </summary>
    private bool _isKnown(RunningJobInfo job)
        => _runningJobs.TryGetValue(job.RCloneJobId, out var known) && known == job;

    /// <summary>
    /// Finds out how a job has ended that rclone calls finished.
    /// </summary>
    private async Task _setFinalStatusAsync(
        RCloneClient rcloneClient, RunningJobInfo runningJobInfo, JobStatusResult jobStatus,
        CancellationToken cancellationToken)
    {
        var job = runningJobInfo.Job;
        var stats = await _tryGetStatsOfJobAsync(rcloneClient, runningJobInfo.RCloneJobId, cancellationToken);
        var status = new JobStatus
        {
            JobId = job.Id, Owner = _ownerId, State = Job.JobState.DoneSuccess,
            // Better one run too many of the rules that build on this one than one too few.
            Changed = stats?.HasChanges ?? true
        };

        if (jobStatus.success)
        {
            _logger.LogInformation(
                "job success {jobId} from {sourceEndpoint} to {destEndpoint} : {jobStatus}.",
                job.Id, job.SourceEndpoint, job.DestinationEndpoint, jobStatus);
        }
        else
        {
            _logger.LogWarning(
                "Unable to perform job {jobId} from {sourceEndpoint} to {destEndpoint} : {error}.",
                job.Id, job.SourceEndpoint.Path, job.DestinationEndpoint.Path, jobStatus.error);

            /*
             * A job that got as far as comparing files is done, with errors.
             * Otherwise a single file that cannot be read would keep the rule
             * failing. The others failed as a whole, for example because the
             * source does not exist. Terminal, because an immediate repetition
             * would fail again: the rule waits for its MinRetryTime.
             */
            status.Terminal = stats is not { HasChanges: true } and not { checks: > 0 };
            status.State = status.Terminal ? Job.JobState.DoneFailure : Job.JobState.DoneWithErrors;
        }

        lock (_lo)
        {
            if (_isKnown(runningJobInfo))
            {
                runningJobInfo.FinalStatus = status;
            }
            // Otherwise it was ended by us, which has nothing to do with how far it got.
        }
    }

    /// <summary>
    /// Ends jobs before they are finished: first the transfer, then the report, because
    /// with that the server may give the folders to somebody else. If one has finished
    /// already, its result is reported.
    /// </summary>
    /// <param name="state">What to report. Null if the job is not ours any more.</param>
    private async Task _endJobsAsync(
        Func<RunningJobInfo, bool> which, Job.JobState? state, CancellationToken cancellationToken)
    {
        List<RunningJobInfo> jobs;
        lock (_lo)
        {
            jobs = _runningJobs.Values.Where(which).ToList();
            jobs.ForEach(j => _runningJobs.Remove(j.RCloneJobId));
        }

        await Task.WhenAll(jobs.Select(j => _endJobAsync(j, state, cancellationToken)));
    }

    private async Task _endJobAsync(
        RunningJobInfo runningJob, Job.JobState? state, CancellationToken cancellationToken)
    {
        int jobId = runningJob.Job.Id;
        var status = runningJob.FinalStatus
                     ?? new JobStatus { JobId = jobId, State = state ?? default, Owner = _ownerId };
        _logger.LogInformation("RCloneService: Ending job {jobId}, to be reported as {state}.",
            jobId, state == null ? null : status.State);

        try
        {
            if (_rcloneHttpClient != null && runningJob.FinalStatus == null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_stopTimeout);
                var rcloneClient = new RCloneClient(_rcloneHttpClient);
                await rcloneClient.StopJobAsync(runningJob.RCloneJobId, timeout.Token);
                while (!(await rcloneClient.GetJobStatusAsync(runningJob.RCloneJobId, timeout.Token)).finished)
                {
                    await Task.Delay(100, timeout.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // It may still be writing. The server frees the folders after some time without a report.
            // We free our slot after a minute: better some connections too many than no more backups.
            _logger.LogWarning("rclone did not end the transfer of job {jobId} in time.", jobId);
            runningJob.Slot.Dispose(TimeSpan.FromMinutes(1));
            return;
        }
        catch (Exception e)
        {
            // Without rclone, or if it does not know the job, there is no transfer.
            _logger.LogWarning("Unable to stop the transfer of job {jobId}: {message}", jobId, e.Message);
        }

        runningJob.Slot.Dispose();

        if (state == null)
        {
            return;
        }

        try
        {
            await _reportAsync(status, cancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Unable to report job {jobId} as {state}: {message}", jobId, status.State, e.Message);
        }
    }

    private async Task<Hannibal.Models.Result> _reportAsync(JobStatus status, CancellationToken cancellationToken)
    {
        // While one report hangs, no other transfer is looked after.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(JobReporting.ReportTimeout);
        using var scope = _serviceScopeFactory.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>()
            .ReportJobAsync(status, timeout.Token);
    }

    /// <summary>
    /// What this one job did. The statistics without a group add up all jobs since
    /// rclone was started. Null if rclone does not answer with any.
    /// </summary>
    private async Task<JobStatsResult?> _tryGetStatsOfJobAsync(
        RCloneClient rcloneClient, int rcloneJobId, CancellationToken cancellationToken)
    {
        try
        {
            return await rcloneClient.GetJobStatsAsync($"job/{rcloneJobId}", cancellationToken);
        }
        catch (Exception e) when (e is not HttpRequestException and not OperationCanceledException)
        {
            _logger.LogWarning("Unable to read the statistics of rclone job {rcloneJobId}: {message}",
                rcloneJobId, e.Message);
            return null;
        }
    }

    /// <summary>
    /// Check if a job should be timed out due to OAuth2 inactivity.
    /// Timeout conditions (all must be true):
    /// a) At least one endpoint uses OAuth2 and its token is expired
    /// b) No active transmission (no bytes being transferred)
    /// c) No activity for 5 minutes
    /// </summary>
    private async Task<bool> _checkOAuth2InactivityTimeoutAsync(
        RunningJobInfo runningJobInfo,
        JobStatsResult? currentStats,
        CancellationToken cancellationToken)
    {
        var job = runningJobInfo.Job;

        // Condition a) Check if job has OAuth2 endpoint with expired token
        if (!runningJobInfo.HasOAuth2Endpoint)
        {
            return false;  // No OAuth2 endpoints, no timeout needed
        }

        bool hasExpiredToken = false;
        if (runningJobInfo.SourceIsOAuth2 && _isOAuth2TokenExpired(job.SourceEndpoint.Storage))
        {
            hasExpiredToken = true;
            _logger.LogDebug($"Job {job.Id}: Source OAuth2 token is expired");
        }
        if (runningJobInfo.DestinationIsOAuth2 && _isOAuth2TokenExpired(job.DestinationEndpoint.Storage))
        {
            hasExpiredToken = true;
            _logger.LogDebug($"Job {job.Id}: Destination OAuth2 token is expired");
        }

        if (!hasExpiredToken)
        {
            // Tokens are still valid, reset activity timer
            runningJobInfo.LastActivityAt = DateTime.UtcNow;
            return false;
        }

        // Condition b) Check for active transmission
        long currentBytes = 0;
        if (currentStats != null)
        {
            currentBytes = currentStats.bytes;
        }

        if (currentBytes > runningJobInfo.LastBytesTransferred)
        {
            // Bytes are being transferred, update activity
            _logger.LogDebug($"Job {job.Id}: Activity detected, bytes transferred: {runningJobInfo.LastBytesTransferred} -> {currentBytes}");
            runningJobInfo.LastBytesTransferred = currentBytes;
            runningJobInfo.LastActivityAt = DateTime.UtcNow;
            return false;
        }

        // Condition c) Check if inactive for 5 minutes
        var inactiveDuration = DateTime.UtcNow - runningJobInfo.LastActivityAt;
        if (inactiveDuration < _oauth2InactivityTimeout)
        {
            _logger.LogDebug($"Job {job.Id}: Inactive for {inactiveDuration.TotalSeconds:F0}s (timeout at {_oauth2InactivityTimeout.TotalSeconds}s)");
            return false;
        }

        // All conditions met - job should be timed out
        _logger.LogInformation(
            $"Job {job.Id}: OAuth2 inactivity timeout triggered. " +
            $"Expired token: true, No activity for: {inactiveDuration.TotalMinutes:F1} minutes");
        return true;
    }


    /// <summary>
    /// Attempt to refresh expired OAuth2 tokens mid-job and trigger a restart.
    /// Rate-limited to prevent restart loops.
    /// Returns true if a restart was triggered (caller should return immediately).
    /// </summary>
    private async Task<bool> _tryMidJobTokenRefreshAsync(
        RunningJobInfo runningJobInfo,
        CancellationToken cancellationToken)
    {
        var job = runningJobInfo.Job;

        // Rate limiting: not within cooldown of last restart
        var timeSinceLastRestart = DateTime.UtcNow - _lastTokenRefreshRestart;
        if (timeSinceLastRestart < _tokenRefreshRestartCooldown)
        {
            _logger.LogDebug(
                "Job {jobId}: Token refresh restart rate-limited (last restart {seconds}s ago, cooldown {cooldown}s)",
                job.Id, timeSinceLastRestart.TotalSeconds, _tokenRefreshRestartCooldown.TotalSeconds);
            return false;
        }

        // Rate limiting: consecutive restart count
        if (_tokenRefreshRestartCount >= _maxTokenRefreshRestarts)
        {
            _logger.LogWarning(
                "Job {jobId}: Token refresh restart limit reached ({count}/{max} consecutive restarts)",
                job.Id, _tokenRefreshRestartCount, _maxTokenRefreshRestarts);
            return false;
        }

        // Identify expired endpoint(s) and try to refresh tokens
        bool anyRefreshed = false;

        if (runningJobInfo.SourceIsOAuth2 && _isOAuth2TokenExpired(job.SourceEndpoint.Storage))
        {
            try
            {
                var result = await _rcloneStorages.EnsureTokensValidAsync(
                    job.SourceEndpoint.Storage, cancellationToken: cancellationToken);
                if (result.IsNowValid)
                {
                    _logger.LogInformation("Job {jobId}: Source OAuth2 token refreshed for {storage}",
                        job.Id, job.SourceEndpoint.Storage.UriSchema);
                    anyRefreshed = true;
                }
                else
                {
                    _logger.LogWarning("Job {jobId}: Source token refresh failed: {error}",
                        job.Id, result.ErrorMessage);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Job {jobId}: Source token refresh threw: {error}", job.Id, ex.Message);
            }
        }

        if (runningJobInfo.DestinationIsOAuth2 && _isOAuth2TokenExpired(job.DestinationEndpoint.Storage))
        {
            try
            {
                var result = await _rcloneStorages.EnsureTokensValidAsync(
                    job.DestinationEndpoint.Storage, cancellationToken: cancellationToken);
                if (result.IsNowValid)
                {
                    _logger.LogInformation("Job {jobId}: Destination OAuth2 token refreshed for {storage}",
                        job.Id, job.DestinationEndpoint.Storage.UriSchema);
                    anyRefreshed = true;
                }
                else
                {
                    _logger.LogWarning("Job {jobId}: Destination token refresh failed: {error}",
                        job.Id, result.ErrorMessage);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Job {jobId}: Destination token refresh threw: {error}", job.Id, ex.Message);
            }
        }

        if (!anyRefreshed)
        {
            _logger.LogInformation("Job {jobId}: No tokens could be refreshed, falling through to timeout", job.Id);
            return false;
        }

        _logger.LogInformation("Token refresh succeeded, ending all running jobs and triggering restart");
        await _endJobsAsync(_ => true, Job.JobState.DoneFailure, cancellationToken);

        // Update rate-limit fields
        _lastTokenRefreshRestart = DateTime.UtcNow;
        _tokenRefreshRestartCount++;

        // Trigger state machine transition to restart rclone with new tokens
        if (_stateMachine!.CanHandle(ServiceEvent.StorageReauthenticationRequired))
        {
            await _stateMachine.TransitionAsync(ServiceEvent.StorageReauthenticationRequired);
        }
        else
        {
            _logger.LogInformation("Queueing StorageReauthenticationRequired (current state: {state})", _state.State);
            _stateMachine.QueueEvent(ServiceEvent.StorageReauthenticationRequired);
        }

        return true;
    }

    /**
     * Take care we have all remotes that we need for this endpoint in the configuration.
     * If necessary, create them, restart rclone.
     * Also ensures tokens are valid before starting the job.
     */
    private async Task _ensureConfiguredEndpoint(
        EndpointState es, 
        CancellationToken cancellationToken)
    {
        _logger.LogDebug($"RCloneService: _configureRCloneStorage called for storage {es.Endpoint.Storage.UriSchema}.");

        if (!_isStarted)
        {
            _logger.LogWarning($"Asked to configure parameter although service is not started yet.");
            return;
        }

        if (null == _configManager)
        {
            _logger.LogWarning($"Called although config manager does not exuist.");
            return;
        }

        Storage storage = es.Endpoint.Storage;
        
        // Ensure tokens are valid before starting the job
        var tokenResult = await _rcloneStorages.EnsureTokensValidAsync(storage, cancellationToken: cancellationToken);
        if (!tokenResult.IsNowValid)
        {
            _logger.LogError($"Token validation failed for storage {storage.UriSchema}: {tokenResult.ErrorMessage}");
            throw new UnauthorizedAccessException($"Token validation failed for storage {storage.UriSchema}: {tokenResult.ErrorMessage}");
        }
        
        if (tokenResult.WasRefreshed)
        {
            _logger.LogInformation($"Tokens were refreshed for storage {storage.UriSchema}");
        }
        
        StorageState ss = await _rcloneStorages.FindStorageState(storage, cancellationToken);
        
        _configManager.AddOrUpdateRemote(storage.UriSchema, ss.RCloneParameters);
        _configManager.SaveToFile(_rcloneConfigFile());
    }


    public async Task<EndpointState> _createEndpointStateAsync(JobState js, 
        Hannibal.Models.Endpoint endpoint,
        CancellationToken cancellationToken)
    {
        Storage storage = endpoint.Storage;
        string uri = LocalStorage.RCloneUri(storage, endpoint.Path);

        if (LocalStorage.HasBasePath(storage)
            && LocalStorage.IsWindowsBasePath(storage.Host) != OperatingSystem.IsWindows())
        {
            throw new UnusableStorageException($"The base path '{storage.Host}' of the storage '{storage.UriSchema}' is not one of this computer.");
        }

        EndpointState es = new()
        {
            Endpoint = endpoint,
            Uri = uri
        };

        /*
         * Ensure we have a valid configuration.
         */
        await _storageLogin.WaitAsync(cancellationToken);
        try
        {
            await _ensureConfiguredEndpoint(es, cancellationToken);
        }
        finally
        {
            _storageLogin.Release();
        }
        
        return es;
    }
    
    
    /// <summary>
    /// From now on the job is the one with this id in rclone: it is reported to the server
    /// and ended with all others. False if it was ended since its last id.
    /// </summary>
    private bool _track(RunningJobInfo job, int rcloneJobId, bool isListing)
    {
        lock (_lo)
        {
            if (job.RCloneJobId != 0)
            {
                if (!_isKnown(job))
                {
                    return false;
                }

                _runningJobs.Remove(job.RCloneJobId);
            }

            job.RCloneJobId = rcloneJobId;
            job.IsListing = isListing;
            _runningJobs[rcloneJobId] = job;
            return true;
        }
    }


    /// <summary>
    /// Whether a transfer would find any file in the source. If not, a Sync deletes everything at
    /// the destination and succeeds, also if there are folders. Null if the job was ended meanwhile.
    ///
    /// Folder by folder up to the first file, because a cloud can take very long to list everything.
    /// </summary>
    private async Task<bool?> _hasFileAsync(
        JobState js, RunningJobInfo runningJob, CancellationToken cancellationToken)
    {
        var folders = new Stack<string>([""]);
        while (folders.TryPop(out var folder))
        {
            var listing = await js.RCloneClient.ListAsync(js.SourceEndpointState!.Uri, folder, cancellationToken);
            if (!_track(runningJob, listing.jobid, isListing: true))
            {
                await js.RCloneClient.StopJobAsync(listing.jobid, cancellationToken);
                return null;
            }

            JobStatusResult status;
            while (!(status = await js.RCloneClient.GetJobStatusAsync(listing.jobid, cancellationToken)).finished)
            {
                await Task.Delay(100, cancellationToken);
            }

            // If somebody ended the job meanwhile, that is noticed before anything else starts.
            if (!status.success)
            {
                throw new FolderNotReadyException(
                    $"The source '{js.SourceEndpointState.Uri}' cannot be read: {status.error}.");
            }

            var items = status.output?.list ?? [];
            if (items.Any(i => !i.IsDir))
            {
                return true;
            }

            items.ForEach(i => folders.Push(i.Path));
        }

        return false;
    }


    private async Task _startJobAsync(JobState js, CancellationToken cancellationToken)
    {
        Job job = js.Job;
        RunningJobInfo? runningJob = null;
        
        try
        {
            _logger.LogInformation($"Starting job {job.Id}");

            js.SourceEndpointState = await _createEndpointStateAsync(js, job.SourceEndpoint, cancellationToken);
            js.DestinationEndpointState = await _createEndpointStateAsync(js, job.DestinationEndpoint, cancellationToken);
            
            _logger.LogInformation($"sourceUri is {js.SourceEndpointState.Uri}");
            _logger.LogInformation($"destinationUri is {js.DestinationEndpointState.Uri}");
            
            if (job.Operation != Rule.RuleOperation.Nop)
            {
                await _localFolders.CheckAsync(job.SourceEndpoint, true, cancellationToken);
                await _localFolders.CheckAsync(job.DestinationEndpoint, false, cancellationToken);
            }

            runningJob = new RunningJobInfo
            {
                Job = job,
                Slot = js.Slot,
                LastAcceptedAt = js.AcquiredAt,
                SourceIsOAuth2 = await _isOAuth2StorageAsync(job.SourceEndpoint.Storage),
                DestinationIsOAuth2 = await _isOAuth2StorageAsync(job.DestinationEndpoint.Storage)
            };

            if (job.Operation == Rule.RuleOperation.Sync)
            {
                switch (await _hasFileAsync(js, runningJob, cancellationToken))
                {
                    case null:
                        return;
                    case false:
                        throw new FolderNotReadyException(
                            $"No file was found in the source '{js.SourceEndpointState.Uri}', and the Sync would delete everything in "
                            + $"'{js.DestinationEndpointState.Uri}'. Is a drive not mounted, or a folder not readable? If the source "
                            + "is empty on purpose, please empty the destination yourself.");
                }
            }

            // All this may have taken a while.
            lock (_lo)
            {
                if (runningJob.RCloneJobId != 0 && !_isKnown(runningJob))
                {
                    return;
                }
            }

            if (_state.State != RCloneServiceState.ServiceState.Running)
            {
                throw new OperationCanceledException("Somebody pressed \"Stop\", or rclone is being restarted.");
            }

            var config = new Config { TPSLimit = 2 };
            SmbLimit.Apply(job, config);
            AsyncResult? asyncResult;
            switch (job.Operation /* Rule.RuleOperation.Nop */)
            {
                case Rule.RuleOperation.Copy:
                    asyncResult = await js.RCloneClient.CopyAsync(
                        js.SourceEndpointState.Uri, js.DestinationEndpointState.Uri, config,
                        cancellationToken);
                    break;
                default:
                    asyncResult = new() { jobid = 0 };
                    break;
                case Rule.RuleOperation.Nop:
                    asyncResult = await js.RCloneClient.NoopAsync(cancellationToken);
                    break;
                case Rule.RuleOperation.Sync:
                    asyncResult = await js.RCloneClient.SyncAsync(
                        js.SourceEndpointState.Uri, js.DestinationEndpointState.Uri, config,
                        cancellationToken);
                    break;

            }

            if (!_track(runningJob, asyncResult.jobid, isListing: false))
            {
                await js.RCloneClient.StopJobAsync(asyncResult.jobid, cancellationToken);
                return;
            }

            if (_state.State != RCloneServiceState.ServiceState.Running)
            {
                // Too late for the check above.
                await _endJobsAsync(j => j.Job == job, Job.JobState.DoneFailure, cancellationToken);
            }

            _logger.LogInformation($"Started executing job {job.Id}");
        }
        catch (Exception)
        {
            lock (_lo)
            {
                if (runningJob is { RCloneJobId: not 0 })
                {
                    if (!_isKnown(runningJob))
                    {
                        // Whoever ended it has reported it, and it may be on its way to us again.
                        return;
                    }

                    _runningJobs.Remove(runningJob.RCloneJobId);
                }
            }

            throw;
        }
    }


    private JobState _createJobState(Job job, JobSlots.Slot slot, DateTime acquiredAt)
    {
        if (null == _rcloneHttpClient)
        {
            throw new InvalidOperationException("RCloneService: No http client available.");
        }
        
        var httpClient = _rcloneHttpClient;
        var rCloneClient = new RCloneClient(httpClient);

        JobState js = new()
        {
            Job = job,
            Slot = slot,
            AcquiredAt = acquiredAt,
            HttpClient = httpClient,
            RCloneClient = rCloneClient 
        };

        return js;
    }
    

    internal async Task _triggerFetchJobAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("RCloneService: _triggerFetchJob called.");
        if (_state.State != RCloneServiceState.ServiceState.Running)
        {
            _logger.LogDebug($"RCloneService: Spurious call of _triggerFetchJob in state {_state.State}, ignoring.");
            return;
        }

        if (_options is { SkipJobAcquisition: true })
        {
            /*
             * This agent observes without working; the user's other agents
             * are meant to pick the jobs up instead.
             */
            Interlocked.Increment(ref _skippedJobFetchCount);
            _logger.LogInformation("RCloneService: SkipJobAcquisition is set, leaving jobs to other agents.");
            return;
        }

        // Whoever ends the job gives it back, as soon as the job is one of _runningJobs.
        var slot = _jobSlots.TryTake(_options?.MaxSmbConnections);
        if (slot == null)
        {
            _logger.LogDebug("RCloneService: Enough parallel jobs, asking for more when one has ended.");
            return;
        }

        try
        {
            /*
             * Then get the next job.
             */
            Job? job;
            var acquiredAt = DateTime.UtcNow;
            {
                var computer = await _computerIdentifier.GetAsync(cancellationToken);
                using var scope = _serviceScopeFactory.CreateScope();
                var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
                job = await hannibalService.AcquireNextJobAsync(
                    new()
                    {
                        Capabilities = $"rclone,{AgentCapabilities.LocalBasePath}",
                        Owner = _ownerId,
                        Networks = _networkIdentifier?.GetCurrentNetwork() ?? "Unknown",
                        ComputerId = computer?.Id,
                        ComputerName = computer?.Name
                    },
                    cancellationToken);
            }

            _ = _storagesWithoutComputer.CheckAsync();
            if (null == job)
            {
                /*
                 * There is not any job available, go asleep.
                 */
                slot.Dispose();
                return;
            }

            slot.Use(job);
            if (_jobSlots.ShallAskAgain(_options?.MaxSmbConnections))
            {
                // There is room left beside this job, so those who found none meanwhile need not wait for it to end.
                _ = _triggerFetchJobAsync(cancellationToken);
            }

            JobState jobState = _createJobState(job, slot, acquiredAt);

            /*
             * Execute the job, remember the result.
             */
            try
            {
                /*
                 * Execute the job.
                 */
                await _startJobAsync(jobState, cancellationToken);
                
                /*
                 * Job is running, we will poll the result-
                 */
            }
            catch (Exception e)
            {
                if (e is FolderNotReadyException)
                {
                    _logger.LogWarning(
                        "Job {jobId} is not started, the rule tries again later. {message}", job.Id, e.Message);
                }
                else if (e is OperationCanceledException { InnerException: not TimeoutException })
                {
                    // Somebody wanted that. If rclone does not answer, HttpClient cancels with a timeout inside.
                    _logger.LogInformation("Job {jobId} is not started. {message}", job.Id, e.Message);
                }
                else
                {
                    _logger.LogError($"Exception executing job: {e}");
                }

                slot.Dispose();

                /*
                 * Report back the error.
                 */
                using var scope = _serviceScopeFactory.CreateScope();
                var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
                var reportRes = await hannibalService.ReportJobAsync(new()
                    {
                        JobId = job.Id, State = Job.JobState.DoneFailure, Owner = _ownerId,
                        Terminal = e is UnusableStorageException or FolderNotReadyException
                    },
                    cancellationToken);
            }

        }
        catch (Exception e)
        {
            slot.Dispose();
            _logger.LogError($"Exception getting job: {e}");
        }
    }
    

    private string _decodePath(string orgPath)
    {
        if (orgPath.Length > 2)
        {
            if (orgPath.StartsWith("~/") || orgPath.StartsWith("~\\"))
            {
                return _decodePath(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        orgPath.Substring(2)
                    ));
            }
            else
            {
                return orgPath;
            }
        }
        else
        {
            return orgPath;
        }
    }


    private async void _readPrintLog(StreamReader readerStdErr, string password, CancellationToken cancellationToken)
    {
        while (await readerStdErr.ReadLineAsync(cancellationToken) is { } line)
        {
            var message = _withoutPassword(line, password);
            _logger.LogInformation($"rclone: {message}");

            _handleStderrLine(message);
        }
        _logger.LogInformation("rclone terminates.");
    }


    /**
     * At the log level DEBUG, rclone prints the settings it takes from its
     * environment, its login included.
     */
    private static string _withoutPassword(string line, string password)
        => line.Replace(password, "XXXX");


    /**
     * Classify one line of rclone's stderr.
     *
     * Split out of _readPrintLog so it can be tested: the loop there is bound
     * to a live child process, but this - which decides when a reauth is
     * triggered - is pure.
     */
    internal void _handleStderrLine(string message)
    {
        // Parse ERROR lines to capture file paths for error reporting.
        // rclone stderr format: "ERROR : <filepath>: <error message>"
        // The API's lastError only contains the error message without the filepath,
        // so we capture the full line here to enrich error reports.
        const string errorPrefix = "ERROR : ";
        int errorIdx = message.IndexOf(errorPrefix);
        if (errorIdx < 0)
        {
            return;
        }

        string errorDetail = message[(errorIdx + errorPrefix.Length)..];
        lock (_stderrErrorsLock)
        {
            _stderrErrors.Add(errorDetail);
            while (_stderrErrors.Count > 200)
            {
                _stderrErrors.RemoveAt(0);
            }
        }

        // Detect token expiry errors early so the polling loop can trigger
        // a reauth restart without waiting for the full inactivity timeout.
        if (errorDetail.Contains("couldn't fetch token")
            || errorDetail.Contains("maybe token expired"))
        {
            Interlocked.Increment(ref _stderrTokenErrorCount);
        }
    }


    private async Task _fetchStorageOptions(CancellationToken cancellationToken)
    {
        /*
         * Update storage options. Not supported during runtime, we do it for each job
         * anyway.
         */
    }
    

    private async Task _startRCloneProcess(CancellationToken cancellationToken)
    {
        if (null == _options)
        {
            throw new InvalidOperationException("RCloneService: No options available.");
        }

        _stopRCloneProcess();

        _logger.LogInformation($"Trying to start rclone from {_options.RClonePath}...");
        var startInfo = new ProcessStartInfo()
        {
            FileName =  _decodePath(_options.RClonePath),
            Arguments = $" --config=\"{_rcloneConfigFile()}\" " + _withoutRemoteControlFlags(_options.RCloneOptions),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        /*
         * A new login each time and a free port that only this computer can
         * reach. Through the environment, because everybody on the computer can
         * read the command line.
         */
        const string username = "backer";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        startInfo.Environment["RCLONE_RC_ADDR"] = "127.0.0.1:0";
        startInfo.Environment["RCLONE_RC_USER"] = username;
        startInfo.Environment["RCLONE_RC_PASS"] = password;

        _processRClone = CrossPlatformProcessManager.StartManagedProcess(startInfo);

        StreamReader reader = _processRClone.StandardError;
        string strErrorOutput = "";
        Regex reUrl = new("http://(?<url>[1-9][0-9]*\\.[0-9][1-9]*\\.[0-9][1-9]*\\.[0-9][1-9]*:[1-9][0-9]*)/");
        while (true)
        {
            string? output = await reader.ReadLineAsync(cancellationToken);
            if (null == output)
            {
                throw new InvalidOperationException($"rclone did not start with the expected output but {strErrorOutput}");
            }

            strErrorOutput += _withoutPassword(output, password) + "\n";
            Match match = reUrl.Match(output);
            if (match.Success)
            {
                var address = match.Groups["url"].Value;
                _startedRCloneUrl = $"http://{username}:{password}@{address}/";
                _logger.LogInformation($"rclone: {strErrorOutput}");
                _logger.LogInformation($"RCloneService: rclone remote control is at {address}.");
                break;
            }
        }

        _ = Task.Run(() => _readPrintLog(reader, password, cancellationToken));
    }


    /**
     * The configured rclone options without those that say where the remote
     * control listens and who may use it. Installed configurations still have
     * the login of earlier versions, and to rclone the command line counts more
     * than the environment.
     */
    internal static string _withoutRemoteControlFlags(string? rcloneOptions)
        => Regex.Replace(
            rcloneOptions ?? "",
            "--rc-(?:no-auth(?:=\\S*)?|(?:addr|user|pass|htpasswd)(?:=|\\s+)(?:\"[^\"]*\"|\\S)*)(?=\\s|$)",
            "");


    /**
     * Test if our rclone process is running and accepts our login.
     * This creates an http service, leaving it in useful condition if the test was
     * successful.
     * Also download the list of remotes supported by rsync.
     */
    private async Task<bool> _haveRCloneProcess()
    {
        if (_rcloneUrl() is not { } urlRClone)
        {
            return false;
        }

        var uri = new UriBuilder(urlRClone);
        var byteArray = new UTF8Encoding().GetBytes($"{uri.UserName}:{uri.Password}");
        // The login goes into the header only, not into messages that name the address.
        uri.UserName = uri.Password = "";
        _rcloneHttpClient = new HttpClient() { BaseAddress = uri.Uri };
        _rcloneHttpClient.DefaultRequestHeaders.Authorization = 
            new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(byteArray));
        var rcloneClient = new RCloneClient(_rcloneHttpClient);

        bool haveRClone = false;
        try
        {
            var listRemotesResult = await rcloneClient.ListRemotesAsync(CancellationToken.None);
            _logger.LogInformation($"RCloneService: found working rclone instance with remotes: {listRemotesResult}");
            haveRClone = true;
        }
        catch (Exception e)
        {
            _logger.LogInformation($"RCloneService: Unable to connect to rclone service.");
        }

        if (!haveRClone)

        {
            _rcloneHttpClient.Dispose();
            _rcloneHttpClient = null;
        }

        return haveRClone;
    }


    // ============================================================================
    // State Machine Implementation Methods
    // These methods contain the business logic for each state
    // ============================================================================

    // Retry state for _checkOnlineImpl
    private int _onlineCheckRetryCount = 0;
    private const int _maxOnlineCheckRetries = 10;
    private const int _baseRetryDelayMs = 1000;  // 1 second base
    private const int _retryDelayIncrementMs = 1000;  // +1 second per retry
    private const int _retryDelayJitterMs = 500;  // ±500ms randomization
    private static readonly Random _retryRandom = new();

    /**
     * Every load of the user's storages must pass through here before
     * assignment or iteration - it is the one place that keeps "git" (and any
     * future non-rclone technology) out of rclone.conf. See
     * Technologies.IsRCloneTechnology for why unknown technologies are
     * excluded too.
     */
    private static IReadOnlyList<Storage> _toRCloneStorageList(IEnumerable<Storage> storages)
        => storages.Where(s => Technologies.IsRCloneTechnology(s.Technology)).ToList().AsReadOnly();

    internal async Task _checkOnlineImpl()
    {
        _logger.LogInformation("RCloneService: Checking online.");
        
        try {
            using var scope = _serviceScopeFactory.CreateScope();
            var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
            var user = await hannibalService.GetUserAsync(-1, CancellationToken.None);

            if (null == user)
            {
                /*
                 * This means we cannot authenticate using username and password.
                 * This is an authentication error, not a transient network error.
                 */
                throw new UnauthorizedAccessException("No or invalid user login information.");
            }

            /*
             * We also need to read the list of storages to preload them before
             * we start rsync.
             */
            var storages = await hannibalService.GetStoragesAsync(CancellationToken.None);
            _listStorages = _toRCloneStorageList(storages);

            /*
             * OK, no exception, online connection works. So progress.
             * Reset retry counter for next time.
             */
            _onlineCheckRetryCount = 0;
            await _stateMachine!.TransitionAsync(ServiceEvent.OnlineCheckPassed);

        }
        catch (UnauthorizedAccessException e)
        {
            /*
             * Authentication failed (401) - this won't fix itself by retrying.
             * Need new credentials, so go to WaitConfig.
             */
            _logger.LogError($"Authentication failed: {e.Message}");
            _areOptionsValid = false;
            _onlineCheckRetryCount = 0;
            await _stateMachine!.TransitionAsync(ServiceEvent.OnlineCheckFailed);
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            /*
             * HTTP 401 Unauthorized - credentials are wrong, don't retry.
             */
            _logger.LogError($"HTTP 401 Unauthorized: {e.Message}");
            _areOptionsValid = false;
            _onlineCheckRetryCount = 0;
            await _stateMachine!.TransitionAsync(ServiceEvent.OnlineCheckFailed);
        }
        catch (Exception e)
        {
            /*
             * Other errors (network issues, server down, etc.) - may be transient.
             * Retry with linear backoff + jitter, up to max retries.
             */
            _onlineCheckRetryCount++;
            
            if (_onlineCheckRetryCount >= _maxOnlineCheckRetries)
            {
                /*
                 * Exceeded max retries, give up and wait for config change.
                 */
                _logger.LogError($"Failed to connect after {_maxOnlineCheckRetries} attempts: {e.Message}");
                _areOptionsValid = false;
                _onlineCheckRetryCount = 0;
                await _stateMachine!.TransitionAsync(ServiceEvent.OnlineCheckFailed);
                return;
            }
            
            /*
             * Calculate delay: linear backoff with randomization
             * Delay = base + (retryCount * increment) + random jitter
             */
            int jitter = _retryRandom.Next(-_retryDelayJitterMs, _retryDelayJitterMs + 1);
            int delayMs = _baseRetryDelayMs + (_onlineCheckRetryCount * _retryDelayIncrementMs) + jitter;
            delayMs = Math.Max(delayMs, 500);  // Minimum 500ms
            
            _logger.LogWarning(
                $"Could not connect to server (attempt {_onlineCheckRetryCount}/{_maxOnlineCheckRetries}): {e.Message}. " +
                $"Retrying in {delayMs}ms...");
            
            await Task.Delay(delayMs);
            await _checkOnlineImpl();
        }
    }

    internal async Task _backendsLoginImpl()
    {
        _logger.LogInformation("RCloneService: Backends logging in.");

        /*
         * Only what belongs to the storages of this login may be in there.
         */
        _configManager = new();

        /*
         * We request backend login from our storages system, which in
         * turn will write the rclone config.
         */
        foreach (var storage in _listStorages)
        {
            _logger.LogInformation($"Creating storage state for ${storage.UriSchema}");
            
            /*
             * Ensure all storage states are created and initialized.
             */
            var ss = await _rcloneStorages.FindStorageState(storage, CancellationToken.None);
            _configManager.AddOrUpdateRemote(storage.UriSchema, ss.RCloneParameters);
        }

        _logger.LogInformation($"Saving rclone config to {_rcloneConfigFile()}");
        _configManager.SaveToFile(_rcloneConfigFile());
        
        await _stateMachine!.TransitionAsync(ServiceEvent.BackendsLoggedIn);
    }

    internal async Task _checkRCloneProcessImpl()
    {
        _logger.LogInformation("RCloneService: Checking rclone process.");
        bool haveRCloneProcess = await _haveRCloneProcess();
        
        if (haveRCloneProcess)
        {
            await _stateMachine!.TransitionAsync(ServiceEvent.RCloneProcessFound);
        }
        else
        {
            await _stateMachine!.TransitionAsync(ServiceEvent.RCloneProcessNotFound);
        }
    }

    internal async Task _startRCloneProcessImpl()
    {
        _logger.LogInformation("RCloneService: Starting rclone process.");
        try
        {
            /*
             * Start rclone process, wait until we can access the rest interface.
             * With SkipProcessStart we only ever talk to RCloneUrl, a test's stub.
             */
            if (_options is { SkipProcessStart: true })
            {
                _logger.LogInformation(
                    "RCloneService: SkipProcessStart is set, not starting rclone.");
            }
            else
            {
                await _startRCloneProcess(CancellationToken.None);
            }

            bool haveRCloneProcess = false;

            int nTries = 10;
            while (--nTries > 0)
            {
                haveRCloneProcess = await _haveRCloneProcess();
                if (haveRCloneProcess) break;
                _logger.LogWarning("RCloneService: waiting for rest interface to become available.");
                await Task.Delay(1000);
            }

            if (!haveRCloneProcess)
            {
                _areOptionsValid = false;
                _logger.LogError("RCloneService: rclone process did not start.");
                await _stateMachine!.TransitionAsync(ServiceEvent.RCloneProcessStartFailed);
                return;
            }   
        
            _logger.LogInformation("RCloneService: rclone process started.");
            await _stateMachine!.TransitionAsync(ServiceEvent.RCloneProcessStarted);
        }
        catch (Exception e)
        {
            _areOptionsValid = false;
            _logger.LogError($"Exception while starting rclone: {e}");
            await _stateMachine!.TransitionAsync(ServiceEvent.RCloneProcessStartFailed);
        }
    }

    internal async Task _handleWaitStartImpl()
    {
        _logger.LogInformation("RCloneService: WaitStart - checking for autostart.");
        
        /*
         * Must not happen, checked in previous state.
         */
        if (_options == null)
        {
            _logger.LogError("RCloneService: No options in WaitStart state!");
            return;
        }
        
        /*
         * Check if we should immediately transition to running
         */
        if (_stateMachine!.HasPendingEvents())
        {
            // There are queued events, let them be processed
            return;
        }
        
        _shouldRun ??= _options.Autostart ? true : null;
        if (_shouldRun == true)
        {
            _logger.LogInformation("RCloneService: Autostart, or running before, transitioning to Running.");
            await _stateMachine.TransitionAsync(ServiceEvent.StartRequested);
        }
        else
        {
            _logger.LogInformation("RCloneService: Waiting for explicit start request.");
        }
    }

    internal async Task _startRunningImpl()
    {
        _logger.LogInformation("RCloneService: Running.");

        // After a "Stop", ask for the interrupted jobs at once.
        _lastJobPollUtc = DateTime.MinValue;

        /*
         * Start the actual operation.
         * Unfortunately we cannot unsubscribe from this subscription, so we
         * need to check, if the connection is desired.
         */
        if (!_isConnectionSubscribed)
        {
            _hannibalConnection.On("NewJobAvailable", () =>
            {
                if (_state.State == RCloneServiceState.ServiceState.Running)
                {
                    // Not awaited: until the job runs, the connection would handle no other event.
                    _ = _triggerFetchJobAsync(CancellationToken.None);
                }
            });
            
            _hannibalConnection.On("NewStorageOptionsAvailable", async () =>
            {
                if (_state.State == RCloneServiceState.ServiceState.Running)
                {
                    await _fetchStorageOptions(CancellationToken.None);
                }
            });
            
            // Listen for storage reauthentication events
            _hannibalConnection.On<string>("StorageReauthenticated", async (storageUriSchema) =>
            {
                _logger.LogInformation($"RCloneService: Received storage reauthentication event for {storageUriSchema}");
                
                try
                {
                    // Check if restart is actually needed
                    bool restartRequired = await _doesStorageChangeRequireRestart(storageUriSchema);
                    
                    if (!restartRequired)
                    {
                        _logger.LogInformation($"RCloneService: Storage {storageUriSchema} reauthenticated but no changes detected, continuing normally");
                        return;
                    }
                    
                    // Only trigger restart if actually needed
                    if (_stateMachine!.CanHandle(ServiceEvent.StorageReauthenticationRequired))
                    {
                        await _stateMachine.TransitionAsync(ServiceEvent.StorageReauthenticationRequired);
                    }
                    else
                    {
                        _logger.LogInformation($"RCloneService: Queueing reauth event (current state: {_state.State})");
                        _stateMachine.QueueEvent(ServiceEvent.StorageReauthenticationRequired);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogError($"Error checking storage reauth impact: {e}");
                    // On error, safer to restart
                    if (_stateMachine!.CanHandle(ServiceEvent.StorageReauthenticationRequired))
                    {
                        await _stateMachine.TransitionAsync(ServiceEvent.StorageReauthenticationRequired);
                    }
                }
            });
            
            _isConnectionSubscribed = true;
        }

        // "Stop" does nothing in WaitStart, and may have come just before we left it.
        if (_shouldRun == false)
        {
            await _stateMachine!.TransitionAsync(ServiceEvent.StopRequested);
        }
    }

    internal async Task _stopJobsImpl()
    {
        _logger.LogInformation("RCloneService: Stopping jobs.");

        await _endJobsAsync(_ => true, Job.JobState.DoneFailure, CancellationToken.None);
        await _stateMachine!.TransitionAsync(ServiceEvent.JobsCompleted);
    }

    /// <summary>
    /// Handle storage reauthentication by cleaning up and preparing for restart
    /// </summary>
    internal async Task _handleStorageReauthImpl()
    {
        _logger.LogInformation("RCloneService: Handling storage reauthentication - cleaning up...");

        _stderrTokenErrorCount = 0;

        try
        {
            // 1. Stop all running jobs
            await _endJobsAsync(_ => true, Job.JobState.DoneFailure, CancellationToken.None);

            // 2. Kill rclone process
            _logger.LogInformation("RCloneService: Killing rclone process for reauth");
            _stopRCloneProcess();
            
            // 3. Dispose HTTP client
            if (_rcloneHttpClient != null)
            {
                _rcloneHttpClient.Dispose();
                _rcloneHttpClient = null;
            }
            
            // 4. Clear/reset config manager (will be regenerated with new tokens)
            if (_configManager != null)
            {
                _logger.LogInformation("RCloneService: Clearing rclone configuration");
                // Clear the config in memory and on disk
                _configManager = new RCloneConfigManager();
                _configManager.SaveToFile(_rcloneConfigFile());
            }
            
            // 5. Clear storage states in RCloneStorages so they reload with new tokens
            _rcloneStorages.ClearStorageStates();
            
            // 6. Reload the storage list from Hannibal to get updated tokens
            try
            {
                using var scope = _serviceScopeFactory.CreateScope();
                var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
                var storages = await hannibalService.GetStoragesAsync(CancellationToken.None);
                _listStorages = _toRCloneStorageList(storages);
                _logger.LogInformation("RCloneService: Reloaded storage list with updated tokens");
            }
            catch (Exception e)
            {
                _logger.LogError($"Failed to reload storage list: {e}");
            }
            
            _logger.LogInformation("RCloneService: Cleanup complete, proceeding to backends login");
            
            // Transition to BackendsLoggingIn
            await _stateMachine!.TransitionAsync(ServiceEvent.ReauthCleanupComplete);
        }
        catch (Exception e)
        {
            _logger.LogError($"Error during reauth cleanup: {e}");
            // Still try to continue - transition to BackendsLoggingIn anyway
            await _stateMachine!.TransitionAsync(ServiceEvent.ReauthCleanupComplete);
        }
    }

    /// <summary>
    /// Check if storage change requires restart by comparing configurations
    /// </summary>
    private async Task<bool> _doesStorageChangeRequireRestart(string storageUriSchema)
    {
        _logger.LogInformation($"RCloneService: Checking if storage {storageUriSchema} requires restart");

        // 1. Get current parameters from config manager (what rclone is using now)
        var currentParams = _configManager?.GetRemote(storageUriSchema);
        if (currentParams == null)
        {
            _logger.LogInformation($"Storage {storageUriSchema} not in current config, restart needed");
            return true;
        }

        // 2. Fetch the updated storage from the database (with new tokens from the server)
        // This is important: we fetch from DB, NOT refresh OAuth tokens again
        Storage? updatedStorage;
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var hannibalService = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
            var storages = await hannibalService.GetStoragesAsync(CancellationToken.None);
            updatedStorage = _toRCloneStorageList(storages).FirstOrDefault(s => s.UriSchema == storageUriSchema);
        }
        catch (Exception e)
        {
            _logger.LogWarning($"Failed to fetch updated storage {storageUriSchema}: {e.Message}");
            // Can't check, safer to restart
            return true;
        }

        if (updatedStorage == null)
        {
            _logger.LogWarning($"Storage {storageUriSchema} not found in database");
            return true;
        }

        // 3. Get storage state WITHOUT refreshing OAuth tokens (forceRefresh: false)
        // This builds the rclone parameters from the storage's current tokens in the database
        // Using forceRefresh: true would trigger another OAuth refresh cycle causing an infinite loop
        StorageState newState = await _rcloneStorages.FindStorageState(
            updatedStorage, CancellationToken.None, forceRefresh: false);

        // 4. Compare the parameters
        if (_areRCloneParametersEqual(currentParams, newState.RCloneParameters))
        {
            _logger.LogInformation($"Storage {storageUriSchema} parameters unchanged, no restart needed");
            return false;
        }

        _logger.LogInformation($"Storage {storageUriSchema} parameters changed, restart required");
        return true;
    }

    /// <summary>
    /// Compare two sets of rclone parameters for equality
    /// </summary>
    private bool _areRCloneParametersEqual(
        IDictionary<string, string> current,
        IDictionary<string, string> updated)
    {
        // Check if all keys and values match
        if (current.Count != updated.Count)
            return false;

        foreach (var kvp in current)
        {
            if (!updated.TryGetValue(kvp.Key, out var updatedValue))
                return false;

            // Special handling for tokens - compare as case-sensitive
            if (kvp.Value != updatedValue)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Check if a storage uses OAuth2 authentication
    /// </summary>
    private async Task<bool> _isOAuth2StorageAsync(Storage storage)
    {
        try
        {
            if (!_rcloneStorages.IsSupported(storage.Technology))
            {
                return false;
            }

            var state = await _rcloneStorages.FindStorageState(storage, CancellationToken.None);
            // A storage uses OAuth2 if it has an OAuthClient set up
            return state.OAuthClient != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Check if OAuth2 tokens are expired for a storage
    /// </summary>
    private bool _isOAuth2TokenExpired(Storage storage)
    {
        // If no expiry set or no refresh token, can't determine expiry
        if (string.IsNullOrEmpty(storage.RefreshToken))
        {
            return false;
        }

        // Check if token has expired (no buffer - we want to know if it's actually expired)
        var now = DateTime.UtcNow;
        var expiresAt = storage.ExpiresAt.ToUniversalTime();
        return now >= expiresAt;
    }


    private async Task _checkConfig()
    {
        _logger.LogInformation("RCloneService: Checking configuration.");
        if (null == _options)
        {
            _logger.LogWarning("RCloneService: No configuration at all.");
            await _stateMachine!.TransitionAsync(ServiceEvent.ConfigInvalid);
            return;
        }

        if (!_areOptionsValid)
        {
            _logger.LogWarning("RCloneService: Invalidated configuration found.");
            await _stateMachine!.TransitionAsync(ServiceEvent.ConfigInvalid);
            return;
        }
        
        if (String.IsNullOrWhiteSpace(_options.BackerUsername)
            || String.IsNullOrWhiteSpace(_options.BackerPassword)
            || String.IsNullOrWhiteSpace(_options.RClonePath)
            || String.IsNullOrWhiteSpace(_options.RCloneOptions)
            || String.IsNullOrWhiteSpace(_options.UrlSignalR))
        {
            _logger.LogWarning("RCloneService: Configuration incomplete.");
            await _stateMachine!.TransitionAsync(ServiceEvent.ConfigInvalid);
            return;
        }
        
        /*
         * Configuration appears to be valid. Progress to the next step.
         */
        await _stateMachine!.TransitionAsync(ServiceEvent.ConfigReceived);
    }


    /**
     * If not running yet, start rclone job processing.
     */
    public async Task StartJobsAsync(CancellationToken cancellationToken)
    {
        if (_stateMachine == null)
        {
            _logger.LogWarning("StartJobsAsync called before service started.");
            return;
        }
        
        _logger.LogInformation("RCloneService: Start requested in state {state}.", _state.State);
        _shouldRun = true;

        // Unless it is running, it is on its way to WaitStart, which looks at _shouldRun.
        if (_state.State == RCloneServiceState.ServiceState.WaitStart)
        {
            await _stateMachine.TransitionAsync(ServiceEvent.StartRequested);
        }
    }


    /**
     * If running, stop rclone job processing.
     */
    public async Task StopJobsAsync(CancellationToken cancellationToken)
    {
        if (_stateMachine == null)
        {
            _logger.LogWarning("StopJobsAsync called before service started.");
            return;
        }
        
        _logger.LogInformation("RCloneService: Stop requested in state {state}.", _state.State);
        _shouldRun = false;

        if (_state.State == RCloneServiceState.ServiceState.Running)
        {
            await _stateMachine.TransitionAsync(ServiceEvent.StopRequested);
        }
    }
    
    
    public async Task<JobTransferStatsResult> GetJobTransferStatsAsync(CancellationToken cancellationToken)
    {
        if (_rcloneHttpClient == null)
        {
            return new JobTransferStatsResult
            {
                Jobs = new(),
                OverallStats = new OverallTransferStats()
            };
        }

        var rcloneClient = new RCloneClient(_rcloneHttpClient);

        // 1. Get global stats for overall progress
        JobStatsResult globalStats;
        try
        {
            globalStats = await rcloneClient.GetJobStatsAsync(cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("RCloneService: Unable to get transfer stats - rclone not available: {Message}", ex.Message);
            return new JobTransferStatsResult
            {
                Jobs = new(),
                OverallStats = new OverallTransferStats()
            };
        }
        catch (TaskCanceledException ex) when (ex.CancellationToken != cancellationToken)
        {
            _logger.LogWarning("RCloneService: Unable to get transfer stats - request timed out or connection failed");
            return new JobTransferStatsResult
            {
                Jobs = new(),
                OverallStats = new OverallTransferStats()
            };
        }

        var result = new JobTransferStatsResult();

        // 2. Build overall stats
        result.OverallStats = new OverallTransferStats
        {
            BytesTransferred = globalStats.bytes,
            TotalBytes = globalStats.totalBytes,
            Speed = globalStats.speed,
            EtaSeconds = globalStats.eta,
            ElapsedSeconds = globalStats.elapsedTime,
            FilesCompleted = globalStats.transfers,
            TotalFiles = globalStats.totalTransfers,
            Errors = globalStats.errors
        };

        // 3. Snapshot running jobs
        SortedDictionary<int, RunningJobInfo> snapshot;
        lock (_lo)
        {
            snapshot = new SortedDictionary<int, RunningJobInfo>(_runningJobs);
        }

        // 4. For each running job, get per-job stats
        foreach (var (rcloneJobId, runningJob) in snapshot)
        {
            var jobInfo = new JobTransferInfo
            {
                HannibalJobId = runningJob.Job.Id,
                RCloneJobId = rcloneJobId,
                Tag = runningJob.Job.Tag ?? "",
                SourcePath = runningJob.Job.SourceEndpoint?.Path ?? "",
                DestinationPath = runningJob.Job.DestinationEndpoint?.Path ?? "",
                StartedAt = runningJob.StartedAt,
                LastTransferActivity = runningJob.LastTransferActivity
            };

            try
            {
                var perJobStats = await rcloneClient.GetJobStatsAsync($"job/{rcloneJobId}", cancellationToken);

                // Error tracking: enrich with file path from stderr if available
                if (!string.IsNullOrEmpty(perJobStats.lastError) && perJobStats.lastError != runningJob.LastSeenError)
                {
                    runningJob.LastSeenError = perJobStats.lastError;
                    if (runningJob.Errors.Count < 10)
                    {
                        // Try to find a matching stderr error that includes the file path.
                        // The API's lastError lacks the filepath, but stderr has it.
                        string errorToAdd = perJobStats.lastError;
                        lock (_stderrErrorsLock)
                        {
                            var match = _stderrErrors.FirstOrDefault(e => e.Contains(perJobStats.lastError));
                            if (match != null)
                            {
                                errorToAdd = match;
                                _stderrErrors.Remove(match);
                            }
                        }
                        runningJob.Errors.Add(errorToAdd);
                    }
                }

                // Transfer activity tracking
                if (perJobStats.transferring != null && perJobStats.transferring.Count > 0)
                {
                    runningJob.LastTransferActivity = DateTime.UtcNow;
                    jobInfo.LastTransferActivity = runningJob.LastTransferActivity;
                }

                // Map transferring items
                if (perJobStats.transferring != null)
                {
                    foreach (var t in perJobStats.transferring)
                    {
                        jobInfo.Transfers.Add(new ItemTransferStatus
                        {
                            Speed = (float)t.speed,
                            AverageSpeed = (float)t.speedAvg,
                            BytesTransferred = t.bytes,
                            ETA = t.eta ?? 0,
                            Name = t.name ?? "",
                            PercentDone = (float)t.percentage,
                            TotalSize = t.size
                        });
                    }
                }

                // Per-job stats
                jobInfo.Stats = new OverallTransferStats
                {
                    BytesTransferred = perJobStats.bytes,
                    TotalBytes = perJobStats.totalBytes,
                    Speed = perJobStats.speed,
                    EtaSeconds = perJobStats.eta,
                    ElapsedSeconds = perJobStats.elapsedTime,
                    FilesCompleted = perJobStats.transfers,
                    TotalFiles = perJobStats.totalTransfers,
                    Errors = perJobStats.errors
                };

                jobInfo.ErrorCount = perJobStats.errors;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Failed to get per-job stats for rclone job {JobId}: {Message}", rcloneJobId, ex.Message);
            }

            jobInfo.Errors = runningJob.Errors.ToList();
            result.Jobs.Add(jobInfo);
        }

        return result;
    }


    public async Task AbortJobAsync(int hannibalJobId, CancellationToken cancellationToken)
    {
        // To the end, also if whoever asked for it goes away.
        await _endJobsAsync(j => j.Job.Id == hannibalJobId, Job.JobState.Cancelled, CancellationToken.None);
    }


    public async Task<SetStorageOptionsResult> SetStorageOptions(StorageOptions storageOptions, CancellationToken cancellationToken)
    {
        if (null == storageOptions)
        {
            throw new ArgumentNullException(nameof(storageOptions));
        }

        return new();
    }
    
    
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("StopAsync called");

        bool wasStarted = _isStarted;
        if (!wasStarted)
        {
            return;
        }

        _isStarted = false;

        /*
         * Report all acquired jobs as failed so they can be retried. Killing rclone alone
         * would leave its half-written *.partial files at the destination.
         */
        await _endJobsAsync(_ => true, Job.JobState.DoneFailure, cancellationToken);

        _stopRCloneProcess();

        if (wasStarted)
        {
            await base.StopAsync(cancellationToken);
        }
    }


    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation($"StartAsync: Starting RCloneService with options {_options}");

        if (_isStarted)
        {
            throw new InvalidOperationException("Already started.");
        }
        _isStarted = true;

        await base.StartAsync(cancellationToken);

        _configManager = new();
        EnvironmentDetector.DirectoryExistsOrCreatable(_rcloneConfigDir());
        _configManager.SaveToFile(_rcloneConfigFile());
        
        /*
         * Initialize the state machine
         */
        _stateMachine = new RCloneStateMachine(this);
        
        /*
         * Initially, we wait for the configuration to arrive.
         */
        _state.SetState(RCloneServiceState.ServiceState.WaitConfig);

        /*
         * Not awaited: it tries to reach the server for up to a minute, or longer if that does
         * not answer. The agent opens its port, and tells systemd that it is ready, only after
         * this method.
         */
        _ = _firstCheckConfig();
    }


    private async Task _firstCheckConfig()
    {
        try
        {
            await _checkConfig();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "RCloneService: Exception while starting.");
        }
    }


    public RCloneServiceState GetState()
    {
        return new RCloneServiceState(_state) { StoragesWithoutComputer = _storagesWithoutComputer.Names };
    }
}
