using Hannibal.Models;

namespace WorkerRClone.Services;

/// <summary>
/// How many jobs this agent runs at once, and how many of them with an SMB server.
///
/// The server decides which job we get, so whoever asks for one needs room for a job with SMB.
/// </summary>
public class JobSlots
{
    public const int MaxJobs = 10;

    // rclone closes unused connections after SmbProvider.IdleTimeout, one by one.
    internal TimeSpan _smbTimeToClose = TimeSpan.FromSeconds(5);

    private readonly object _lo = new();
    private int _nJobs;
    private int _nSmbJobs;
    private bool _mayMoreWait;

    /// <summary>Null if there is no room. See <see cref="ShallAskAgain"/> for when there is.</summary>
    public Slot? TryTake(int? maxSmbConnections)
    {
        lock (_lo)
        {
            if (!_hasRoom(maxSmbConnections))
            {
                _mayMoreWait = true;
                return null;
            }

            var slot = new Slot(this, _mayMoreWait);
            _mayMoreWait = false;
            _nJobs++;
            _nSmbJobs++;
            return slot;
        }
    }

    /// <summary>Somebody did not ask for a job because there was no room, and now there is.</summary>
    public bool ShallAskAgain(int? maxSmbConnections)
    {
        lock (_lo)
        {
            return _mayMoreWait && _hasRoom(maxSmbConnections);
        }
    }

    private bool _hasRoom(int? maxSmbConnections)
        => _nJobs < MaxJobs && _nSmbJobs < SmbLimit.ParallelJobs(maxSmbConnections);


    /// <summary>To be disposed of when the job has ended, or if there was none. Twice does no harm.</summary>
    public sealed class Slot(JobSlots slots, bool mayMoreWait) : IDisposable
    {
        private bool _isSmbTaken = true;
        private bool _isSmbUsed;
        private bool _isDisposed;

        public void Use(Job job)
        {
            lock (slots._lo)
            {
                // Each event of the server brings one job only, and some found no room.
                slots._mayMoreWait |= mayMoreWait;
                _isSmbUsed = SmbLimit.Concerns(job);
                if (!_isSmbUsed)
                {
                    _giveSmbBack();
                }
            }
        }

        public void Dispose() => Dispose(slots._smbTimeToClose);

        /// <param name="smbTimeToClose">How long the job may still have connections.</param>
        public void Dispose(TimeSpan smbTimeToClose)
        {
            lock (slots._lo)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                slots._nJobs--;
                if (!_isSmbUsed)
                {
                    _giveSmbBack();
                    return;
                }
            }

            _ = Task.Delay(smbTimeToClose).ContinueWith(_ =>
            {
                lock (slots._lo)
                {
                    _giveSmbBack();
                }
            }, TaskScheduler.Default);
        }

        private void _giveSmbBack()
        {
            if (_isSmbTaken)
            {
                _isSmbTaken = false;
                slots._nSmbJobs--;
            }
        }
    }
}
