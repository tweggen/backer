using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hannibal.Services;

public partial class HannibalService
{
    /**
     * The codebase's first storage validation (plan-git-repo-storage.md Gate
     * A). Technology must be one of the known technologies; a git storage
     * additionally needs a real Host.
     * Throws ArgumentException naming the offending field - Api/Program.cs
     * maps that to a 400 with the message.
     */
    private static void _validateStorage(string technology, string? host)
    {
        if (!Technologies.GetTechnologies().Contains(technology))
        {
            throw new ArgumentException($"Technology '{technology}' is not a known storage technology.");
        }

        if (technology != "git")
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Host must not be empty for a git storage.");
        }

        // A server on Linux does not take "D:/x" for a complete path, but the agent may run on Windows.
        bool isFsRoot = Path.IsPathFullyQualified(host) || LocalStorage.IsWindowsBasePath(host);
        if (!GitRemoteUrl.IsHttpUrl(host) && !isFsRoot)
        {
            throw new ArgumentException(
                $"Host '{host}' must be an absolute http/https URL or an absolute filesystem root for a git storage.");
        }
    }

    /**
     * A storage that keeps its name is not checked: the web page used to ask
     * for a path where the name belongs, or for nothing at all, and such a
     * storage must stay editable and get its new tokens.
     *
     * The name has to be unique because it is that of the rclone remote, and
     * because an exported configuration refers to a storage by its name. With
     * two of the same name, files would go to the wrong one.
     */
    private async Task _validateNameAsync(
        Storage storage, Storage? existing, string userId, CancellationToken cancellationToken)
    {
        if (existing?.Technology == storage.Technology && existing.UriSchema == storage.UriSchema)
        {
            return;
        }

        _throwOnError(StorageName.Error(storage.Technology, storage.UriSchema));

        var excludeId = existing?.Id;
        var uriSchema = storage.UriSchema;
        var collision = await _storagesOf(userId).AnyAsync(
            s => (!excludeId.HasValue || s.Id != excludeId.Value)
                 && s.UriSchema.ToLower() == uriSchema.ToLower(),
            cancellationToken);
        if (collision)
        {
            throw new ArgumentException(
                $"The storage name '{uriSchema}' is already used by another storage of this user.");
        }
    }

    private static void _validateBasePath(Storage storage, Storage? existing)
    {
        if (storage.Technology != LocalStorage.Technology)
        {
            return;
        }

        if (existing?.Technology == LocalStorage.Technology && existing.Host == storage.Host)
        {
            return;
        }

        if (existing != null && LocalStorage.HasBasePath(existing) && storage.Host == "")
        {
            // The endpoints would suddenly start at the root, where a Sync could empty a whole drive.
            throw new ArgumentException(
                "The base path cannot be removed. If the paths shall start at the root, enter / on Linux or C:/ on Windows.");
        }

        // An old name that is a path works without a base path only, see LocalStorage.RCloneUri.
        _throwOnError(StorageName.Error(storage.Technology, storage.UriSchema));
        _throwOnError(LocalStorage.BasePathError(storage.Host));
    }

    /**
     * Which computer a storage has after a change. A request without one leaves it as it
     * is: an old agent writes back whole storages and does not know the field.
     */
    private async Task<string?> _computerOfAsync(
        Storage storage, Storage? existing, string userId, CancellationToken cancellationToken)
    {
        if (!StorageComputer.IsInFolder(storage))
        {
            return null;
        }

        if (string.IsNullOrEmpty(storage.ComputerId) || storage.ComputerId == existing?.ComputerId)
        {
            return existing?.ComputerId;
        }

        if (!await _computersOf(userId).AnyAsync(c => c.Id == storage.ComputerId, cancellationToken))
        {
            throw new ArgumentException("The computer of the storage is not known.");
        }

        return storage.ComputerId;
    }


    /**
     * To be called before a storage gets another computer, or turns into a folder or
     * back, with the lock of the folders in use. That is like moving the folder: a
     * transfer would go on in the old one.
     *
     * @return False if a job uses the storage, which must then stay where it is.
     */
    private async Task<bool> _mayMoveStorageAsync(string userId, int storageId, CancellationToken cancellationToken)
    {
        var jobs = _jobsOf(userId).Where(
            j => j.SourceEndpoint.StorageId == storageId || j.DestinationEndpoint.StorageId == storageId);
        if (await jobs.AnyAsync(j => j.State == Job.JobState.Executing, cancellationToken))
        {
            return false;
        }

        // A silent agent would otherwise get its job back, see ReportJobAsync.
        await jobs.Where(j => j.State == Job.JobState.DoneFailure && j.Owner != "")
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.Owner, ""), cancellationToken);
        return true;
    }

    private static void _throwOnError(string? error)
    {
        if (error != null)
        {
            throw new ArgumentException(error);
        }
    }

    public async Task<Storage> GetStorageAsync(
        int id,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        Storage? storage = await _storagesOf(_currentUser!.Id)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (null == storage)
        {
            throw new KeyNotFoundException($"No storage found for name {id}");
        }

        return storage;
    }
    
    
    public async Task<IEnumerable<Storage>> GetStoragesAsync(
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        var listStorages = await _storagesOf(_currentUser!.Id).ToListAsync(cancellationToken);

        return listStorages;
    }


    public async Task<IEnumerable<Computer>> GetComputersAsync(CancellationToken cancellationToken)
    {
        await _obtainUser();

        return await _computersOf(_currentUser!.Id).OrderBy(c => c.Name).ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);
    }


    public async Task<CreateStorageResult> CreateStorageAsync(
        Storage storage,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        storage.Id = 0;
        storage.UserId = _currentUser!.Id;

        // Written by the OAuth2 callback only, from the server's configuration.
        storage.ClientId = "";
        storage.ClientSecret = "";

        _validateStorage(storage.Technology, storage.Host);
        _validateBasePath(storage, null);
        await _validateNameAsync(storage, null, storage.UserId, cancellationToken);
        storage.ComputerId = await _computerOfAsync(storage, null, storage.UserId, cancellationToken);

        await _context.Storages.AddAsync(storage, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        return new CreateStorageResult() { Id = storage.Id };
    }

    public async Task DeleteStorageAsync(
        int id,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        var storage = await _storagesOf(_currentUser!.Id)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (storage == null)
        {
            throw new KeyNotFoundException($"No storage found for id {id}");
        }

        _context.Storages.Remove(storage);
        await _context.SaveChangesAsync(cancellationToken);
    }

    
    /**
     * Compare an old and a new token value, treating null and empty as
     * equivalent. Setting, replacing and clearing a token all count as a
     * change, having no token before and after does not.
     */
    private static bool _isTokenChanged(string? oldToken, string? newToken)
    {
        if (string.IsNullOrEmpty(oldToken) && string.IsNullOrEmpty(newToken))
        {
            return false;
        }

        return oldToken != newToken;
    }


    public async Task<Storage> UpdateStorageAsync(
        int id,
        Storage updatedStorage,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        return await _updateStorageAsync(_currentUser!.Id, id, updatedStorage, cancellationToken);
    }


    private async Task<Storage> _updateStorageAsync(
        string userId,
        int id,
        Storage updatedStorage,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        // Not _lockFoldersInUseAsync: the OAuth2 callback has no current user.
        await RuleChain.LockAsync(_context, userId, cancellationToken);

        var storage = await _storagesOf(userId)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
            
        if (storage == null)
        {
            throw new KeyNotFoundException($"No storage found for id {id}");
        }

        /*
         * Callers inside this service may hand us the very entity instance that
         * already is tracked by our context, after having modified it in place
         * (that is what the OAuth2 result handler does). In that case the query
         * above returns that same instance, so every old-vs-new comparison below
         * would compare the object with itself and could never detect anything.
         */
        bool isSelfUpdate = ReferenceEquals(storage, updatedStorage);

        // Verify the new user exists if it's being changed
        if (updatedStorage.UserId != storage.UserId)
        {
            throw new InvalidDataException($"Unable to change user id");
        }

        _validateStorage(updatedStorage.Technology, updatedStorage.Host);
        _validateBasePath(updatedStorage, storage);
        await _validateNameAsync(updatedStorage, storage, storage.UserId, cancellationToken);

        var computerId = await _computerOfAsync(updatedStorage, storage, userId, cancellationToken);
        bool computerChanged = computerId != storage.ComputerId;
        if ((computerChanged || StorageComputer.IsInFolder(updatedStorage) != StorageComputer.IsInFolder(storage))
            && !await _mayMoveStorageAsync(userId, id, cancellationToken))
        {
            throw new InvalidOperationException(
                "A job is using this storage. Its folder and its computer can be changed when the job has ended.");
        }

        // Track if tokens changed for reauthentication notification.
        // Note that clearing a previously set token (OAuth2 disconnect) counts
        // as a change as well.
        bool tokensChanged = false;
        if (_isTokenChanged(storage.AccessToken, updatedStorage.AccessToken))
        {
            tokensChanged = true;
        }
        if (_isTokenChanged(storage.RefreshToken, updatedStorage.RefreshToken))
        {
            tokensChanged = true;
        }

        // Track if credentials changed for notification
        bool credentialsChanged = tokensChanged;

        // Check credential-based fields for changes
        if (storage.Host != updatedStorage.Host ||
            storage.Username != updatedStorage.Username ||
            storage.Password != updatedStorage.Password ||
            storage.Domain != updatedStorage.Domain ||
            storage.Port != updatedStorage.Port)
        {
            credentialsChanged = true;
        }

        if (isSelfUpdate)
        {
            /*
             * We cannot tell what has been modified in place, so we have to
             * assume the credentials did change - this code path exists for
             * writing freshly obtained OAuth2 tokens.
             */
            credentialsChanged = true;
        }

        // The agents start rclone with the names. One that does not know a name reads all storages again.
        bool nameChanged = storage.UriSchema != updatedStorage.UriSchema;

        // Update common fields
        storage.Technology = updatedStorage.Technology;
        storage.UriSchema = updatedStorage.UriSchema;
        storage.Networks = updatedStorage.Networks;
        
        /*
         * Update OAuth fields. ClientId and ClientSecret are the server's
         * business (see OAuthClientSecrets): an agent writes the whole storage
         * back after refreshing a token, and would undo a new secret with the
         * one it read before.
         */
        storage.OAuth2Email = updatedStorage.OAuth2Email;
        storage.AccessToken = updatedStorage.AccessToken;
        storage.RefreshToken = updatedStorage.RefreshToken;
        storage.ExpiresAt = updatedStorage.ExpiresAt.ToUniversalTime();
        
        // Update credential-based fields (SMB, FTP, etc.)
        storage.Host = updatedStorage.Host;
        storage.Username = updatedStorage.Username;
        storage.Password = updatedStorage.Password;
        storage.Domain = updatedStorage.Domain;
        storage.Port = updatedStorage.Port;
        storage.ComputerId = computerId;

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        
        /*
         * At this point we must inform the local instances that the storage
         * config has changed - if tokens, credentials or the name actually changed
         */
        if (credentialsChanged || nameChanged)
        {
            _logger.LogInformation($"Storage {storage.Id} ({storage.Technology}) credentials or name updated, notifying agents");
            await _hannibalHub.NotifyUserAsync(
                userId, "StorageReauthenticated", storage.UriSchema);
        }

        if (computerChanged)
        {
            // Its jobs may have waited for that.
            await _hannibalHub.NotifyUserAsync(userId, "NewJobAvailable");
        }
        
        return storage;
    }

}