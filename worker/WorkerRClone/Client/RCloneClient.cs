using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using WorkerRClone.Client.Models;

namespace WorkerRClone.Client;

public class RCloneClient
{
    private HttpClient _httpClient;
    private string _storagesConfigString = "";

    public RCloneClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }


    /**
     * Set the string defining the storages for the job to execute.
     * Caution, the list of storages is global and shall not be modified.
     */
    public void SetStoragesConfigString(string configString)
    {
        _storagesConfigString = configString;
    }
    
        
    public async Task Quit(CancellationToken cancellationToken, int exitCode = 0)
    {
        JobQuitParams jobQuitParamsParams = new()
        {
            exitCode = exitCode 
        };
        
        JsonContent content = JsonContent.Create(jobQuitParamsParams, typeof(JobQuitParams), new MediaTypeHeaderValue("application/json"));

        var response = await _httpClient.PostAsync("/core/quit", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    public async Task<JobPathsResult> GetPathsAsync(CancellationToken cancellationToken)
    {
        JobPathsParams jobPathsParams = new();
        
        JsonContent content = JsonContent.Create(jobPathsParams, typeof(JobPathsParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/config/paths", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<JobPathsResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    public async Task StopJobAsync(int jobId, CancellationToken cancellationToken)
    {
        StopJobParams stopJobParams = new()
        {
            jobid = jobId
        };

        JsonContent content = JsonContent.Create(stopJobParams, typeof(StopJobParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/job/stop", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }
    

    public async Task<JobStatsResult> GetJobStatsAsync(CancellationToken cancellationToken)
    {
        JobStatsParams jobStatsParams = new()
        {
            isShort = false,
            group = ""
        };

        JsonContent content = JsonContent.Create(jobStatsParams, typeof(JobStatsParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/core/stats", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<JobStatsResult>(
                responseString,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    public async Task<JobStatsResult> GetJobStatsAsync(string group, CancellationToken cancellationToken)
    {
        JobStatsParams jobStatsParams = new()
        {
            isShort = false,
            group = group
        };

        JsonContent content = JsonContent.Create(jobStatsParams, typeof(JobStatsParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/core/stats", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<JobStatsResult>(
                responseString,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    /**
     * Send a configuration of remote to the rclone server.
     */
    public async Task<CreateConfigResult> CreateConfigAsync(
        string remoteType,
        string remoteName,
        SortedDictionary<string, string> remoteParameters,
        RemoteOptions remoteOptions,
        CancellationToken cancellationToken)
    {
        JobCreateConfigParams jobCreateConfigParams = new()
        {
            Name = remoteName,
            Parameters = remoteParameters,
            Type = remoteType,
            
            /*
             * Leave default options as they are.
             */
        };

        JsonContent content = JsonContent.Create(jobCreateConfigParams, 
            typeof(JobCreateConfigParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/config/create", 
            content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return new CreateConfigResult();
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    public async Task<ListRemotesResult> ListRemotesAsync(CancellationToken cancellationToken)
    {
        ListRemotesParams listRemotesParams = new();
        
        JsonContent content = JsonContent.Create(listRemotesParams, typeof(ListRemotesParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/config/listremotes", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<ListRemotesResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }
    

    public async Task<JobStatusResult> GetJobStatusAsync(int jobId, CancellationToken cancellationToken)
    {
        JobStatusParams jobStatusParamsParams = new()
        {
            jobid = jobId
        };
        
        JsonContent content = JsonContent.Create(jobStatusParamsParams, typeof(JobStatusParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/job/status", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<JobStatusResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }


    public async Task<AsyncResult> NoopAsync(CancellationToken cancellationToken)
    {
        NoopParams noopParams = new()
        {
            _async = true,
        };

        JsonContent content = JsonContent.Create(noopParams, typeof(NoopParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/rc/noop", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<AsyncResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }
    
    
    public async Task<AsyncResult> SyncAsync(string uriFrom, string uriDest, CancellationToken cancellationToken)
    {
        /*
         * https://rclone.org/commands/rclone_sync/
         * srcFs - a remote name string e.g. "drive:src" for the source
         * dstFs - a remote name string e.g. "drive:dst" for the destination
         * createEmptySrcDirs - create empty src directories on destination if set
         */
        SyncParams syncParams = new()
        {
            _async = true,
            srcFs = uriFrom,
            dstFs = uriDest,
            _config = new Config()
            {
                TPSLimit = 2
            },
            _filter = Filter.ForTransfers
        };

        JsonContent content = JsonContent.Create(syncParams, typeof(SyncParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/sync/sync", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<AsyncResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }
    
    
    /// <summary>
    /// Lists one folder, without those below it. The answer is in the status of the job.
    /// </summary>
    /// <param name="folder">Relative to the uri. The filter counts from there, like that of a transfer.</param>
    public async Task<AsyncResult> ListAsync(string uri, string folder, CancellationToken cancellationToken)
    {
        /*
         * https://rclone.org/rc/#operations-list
         */
        ListParams listParams = new()
        {
            _async = true,
            fs = uri,
            remote = folder,
            _filter = Filter.ForTransfers
        };

        JsonContent content = JsonContent.Create(listParams, typeof(ListParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/operations/list", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<AsyncResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }
    
    
    public async Task<AsyncResult> CopyAsync(string uriFrom, string uriDest, CancellationToken cancellationToken)
    {
        /*
         * https://rclone.org/commands/rclone_copy/
         * srcFs - a remote name string e.g. "drive:src" for the source
         * dstFs - a remote name string e.g. "drive:dst" for the destination
         * createEmptySrcDirs - create empty src directories on destination if set
         */
        CopyParams copyParams = new()
        {
            _async = true,
            srcFs = uriFrom,
            dstFs = uriDest,
            createEmptySrcDirs = true,
            _config = new Config()
            {
                TPSLimit = 2
            },
            _filter = Filter.ForTransfers
        };
        
        JsonContent content = JsonContent.Create(copyParams, typeof(CopyParams), new MediaTypeHeaderValue("application/json"));
        var response = await _httpClient.PostAsync("/sync/copy", content, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            string responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonSerializer.Deserialize<AsyncResult>(
                responseString, 
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        else
        {
            throw new Exception(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }

}

