namespace Dotto.MediaWorker;

/// <summary>
/// The files of one download job. <see cref="OpenFileAsync"/> opens the file's
/// HTTP stream immediately; the worker serves any number of them concurrently.
/// The job deletes itself on the worker after every opened stream is disposed;
/// call <see cref="ReleaseAsync"/> to delete it sooner (e.g. when giving up on
/// the remaining files). Jobs nobody releases are deleted by the worker's TTL.
/// </summary>
public sealed class WorkerDownloadJob
{
    private readonly MediaWorkerClient _client;
    private readonly object _sync = new();
    private int _opened;
    private int _openStreams;
    private bool _released;

    internal WorkerDownloadJob(MediaWorkerClient client, string jobId, IReadOnlyList<WorkerFileInfo> files)
    {
        _client = client;
        JobId = jobId;
        Files = files;
    }

    internal string JobId { get; }

    public IReadOnlyList<WorkerFileInfo> Files { get; }

    public async Task<Stream> OpenFileAsync(WorkerFileInfo file, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_released)
                throw new ObjectDisposedException(nameof(WorkerDownloadJob));
            _opened++;
            _openStreams++;
        }

        try
        {
            return await _client.OpenJobFileAsync(JobId, file, OnFileDisposed, cancellationToken);
        }
        catch
        {
            OnFileDisposed();
            throw;
        }
    }

    /// <summary>Deletes the job on the worker now. Safe to call more than once.</summary>
    public Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
            _released = true;
        return _client.ReleaseJobAsync(JobId, cancellationToken);
    }

    private void OnFileDisposed()
    {
        var release = false;
        lock (_sync)
        {
            _openStreams--;
            // Delete the job only after every file has been opened and all
            // streams are closed. Files we never opened wait for the TTL.
            release = !_released && _openStreams == 0 && _opened >= Files.Count;
            if (release)
                _released = true;
        }

        if (release)
            _client.ReleaseJobInBackground(JobId);
    }
}
