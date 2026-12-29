namespace WorkerRClone.Services;

/**
 * A folder of a job is not there now, or a Sync would find no file in its source. Most
 * likely a drive is not mounted. An immediate repetition would fail again.
 */
public class FolderNotReadyException(string message) : Exception(message);
