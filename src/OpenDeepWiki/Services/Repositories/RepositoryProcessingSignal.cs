namespace OpenDeepWiki.Services.Repositories;

/// <summary>
/// Thread-safe wake-up signal used to notify <see cref="RepositoryProcessingWorker"/>
/// immediately when a repository is submitted or queued for regeneration, eliminating
/// the 30-second idle polling delay.
/// </summary>
public sealed class RepositoryProcessingSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>
    /// Wakes the background worker if it is waiting on the polling interval.
    /// Coalesces multiple concurrent notifications into a single wake-up.
    /// </summary>
    public void Notify()
    {
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled
            }
        }
    }

    /// <summary>
    /// Waits until <see cref="Notify"/> is called or <paramref name="timeout"/> elapses.
    /// Returns true if woken by a signal, false if timed out.
    /// </summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => _signal.WaitAsync(timeout, cancellationToken);
}
