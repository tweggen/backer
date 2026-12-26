using System.Text.RegularExpressions;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.Services;

public partial class HannibalService
{
    private static readonly Regex _gitOwnerRepoPathPattern = new(@"^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$", RegexOptions.Compiled);

    /**
     * Only git endpoints and those below the base path of a local storage are
     * validated - all others keep their historical free-text behaviour
     * (plan-git-repo-storage.md Gate A). The Path of a git endpoint becomes
     * part of a filesystem cache path and, for URL hosts, an "owner/repo" pair
     * sent to a forge, so both need policing here rather than left to the git
     * worker to discover at run time.
     */
    private static void _validateEndpoint(Storage storage, string path)
    {
        if (storage.Technology == LocalStorage.Technology)
        {
            _throwOnError(LocalStorage.EndpointPathError(storage.Host, path));
            return;
        }

        if (storage.Technology != "git")
        {
            return;
        }

        /*
         * Split on both separators: a filesystem-root host skips the
         * owner/repo shape check below, so a backslash traversal segment
         * would otherwise slip through on Windows.
         */
        if (path.Split('/', '\\').Any(segment => segment == ".."))
        {
            throw new ArgumentException($"Path '{path}' must not contain '..' segments.");
        }

        bool hostIsUrl = Uri.TryCreate(storage.Host, UriKind.Absolute, out var hostUri)
                          && (hostUri.Scheme == Uri.UriSchemeHttp || hostUri.Scheme == Uri.UriSchemeHttps);
        if (hostIsUrl && !_gitOwnerRepoPathPattern.IsMatch(path))
        {
            throw new ArgumentException($"Path '{path}' must be exactly 'owner/repo' for a git storage with a URL host.");
        }
    }

    public async Task<CreateEndpointResult> CreateEndpointAsync(
        Endpoint endpoint,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        endpoint.Id = 0;
        endpoint.UserId = _currentUser!.Id;

        var storage = await _storagesOf(_currentUser.Id)
            .FirstOrDefaultAsync(s => s.Id == endpoint.StorageId, cancellationToken);
        if (null == storage)
        {
            throw new KeyNotFoundException($"No storage found for storageid {endpoint.StorageId}");
        }
        endpoint.Storage = storage;

        _validateEndpoint(storage, endpoint.Path);

        await _context.Endpoints.AddAsync(endpoint, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        return new CreateEndpointResult() { Id = endpoint.Id };
    }


    public async Task<Endpoint> GetEndpointAsync(
        string name,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        Endpoint? endpoint = await _endpointsOf(_currentUser!.Id)
            .FirstOrDefaultAsync(e => e.Name == name, cancellationToken);
        if (null == endpoint)
        {
            throw new KeyNotFoundException($"No endpoint found for name {name}");
        }

        return endpoint;
    }
    

    public async Task<IEnumerable<Endpoint>> GetEndpointsAsync(
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        var listEndpoints = await _endpointsOf(_currentUser!.Id)
            .OrderBy(e => e.Name)
            .ToListAsync(cancellationToken);

        return listEndpoints;
    }


    public async Task DeleteEndpointAsync(
        int id,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        var endpoint = await _endpointsOf(_currentUser!.Id)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (endpoint == null)
        {
            throw new KeyNotFoundException($"No endpoint found for id {id}");
        }

        _context.Endpoints.Remove(endpoint);
        await _context.SaveChangesAsync(cancellationToken);
    }

    
    public async Task<Endpoint> UpdateEndpointAsync(
        int id,
        Endpoint updatedEndpoint,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _lockFoldersInUseAsync(cancellationToken);

        var endpoint = await _endpointsOf(_currentUser!.Id)
            .Include(e => e.Storage)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
            
        if (endpoint == null)
        {
            throw new KeyNotFoundException($"No endpoint found for id {id}");
        }

        // Verify the new user exists if it's being changed
        if (updatedEndpoint.UserId != endpoint.UserId)
        {
            throw new InvalidDataException($"Unable to change user id");
        }

        /*
         * The running transfer would continue in the old folder, while the server
         * takes the new one for the one in use.
         */
        if ((updatedEndpoint.StorageId != endpoint.StorageId || updatedEndpoint.Path != endpoint.Path)
            && await _isEndpointInUseAsync(id, cancellationToken))
        {
            throw new InvalidOperationException(
                "A job is using this endpoint. Its path and storage can be changed when the job has ended.");
        }

        // Verify the new storage exists if it's being changed
        if (updatedEndpoint.StorageId != endpoint.StorageId)
        {
            var storage = await _storagesOf(_currentUser.Id)
                .FirstOrDefaultAsync(s => s.Id == updatedEndpoint.StorageId, cancellationToken);
            if (storage == null)
            {
                throw new KeyNotFoundException($"No storage found for storageid {updatedEndpoint.StorageId}");
            }
            endpoint.Storage = storage;
            endpoint.StorageId = updatedEndpoint.StorageId;
        }

        _validateEndpoint(endpoint.Storage, updatedEndpoint.Path);

        // Update other properties
        endpoint.Name = updatedEndpoint.Name;
        endpoint.Path = updatedEndpoint.Path;
        endpoint.Comment = updatedEndpoint.Comment;

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return endpoint;
    }


    private Task<bool> _isEndpointInUseAsync(int id, CancellationToken cancellationToken)
        => _jobsOf(_currentUser!.Id).AnyAsync(
            j => j.State == Job.JobState.Executing
                 && (j.SourceEndpointId == id || j.DestinationEndpointId == id), cancellationToken);
}