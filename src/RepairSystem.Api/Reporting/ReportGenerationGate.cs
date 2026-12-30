namespace RepairSystem.Api.Reporting;

/// <summary>
/// Process-local admission control for memory-intensive report generation.
/// A multi-instance deployment needs a distributed limiter; that is outside this application's scope.
/// </summary>
public sealed class ReportGenerationGate : IDisposable
{
    public const int DefaultMaximumConcurrentRenders = 3;
    public const int DefaultQueueWaitSeconds = 15;
    public const int RetryAfterSeconds = 5;

    private readonly SemaphoreSlim _semaphore;
    private readonly TimeSpan _queueWaitTimeout;

    public ReportGenerationGate()
        : this(DefaultMaximumConcurrentRenders, TimeSpan.FromSeconds(DefaultQueueWaitSeconds))
    {
    }

    public ReportGenerationGate(int maximumConcurrentRenders, TimeSpan queueWaitTimeout)
    {
        if (maximumConcurrentRenders < 2)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentRenders),
                "Report generation must allow at least two simultaneous renders.");
        if (queueWaitTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(queueWaitTimeout));

        MaximumConcurrentRenders = maximumConcurrentRenders;
        _queueWaitTimeout = queueWaitTimeout;
        _semaphore = new SemaphoreSlim(maximumConcurrentRenders, maximumConcurrentRenders);
    }

    public int MaximumConcurrentRenders { get; }
    public TimeSpan QueueWaitTimeout => _queueWaitTimeout;

    /// <summary>Returns a caller-owned lease, or null when the bounded queue wait expires.</summary>
    public async ValueTask<Lease?> TryEnterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entered = await _semaphore.WaitAsync(_queueWaitTimeout, cancellationToken).ConfigureAwait(false);
        return entered ? new Lease(_semaphore) : null;
    }

    public void Dispose() => _semaphore.Dispose();

    public sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _owner;

        internal Lease(SemaphoreSlim owner) => _owner = owner;

        // Idempotence ensures a caller cannot release another request's permit.
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            try { owner.Release(); }
            catch (ObjectDisposedException) { /* Host shutdown disposed the gate before this request unwound. */ }
        }
    }
}