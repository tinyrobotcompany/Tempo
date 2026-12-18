namespace Tempo.Certificates.Application;

/// <summary>Which exceptions a catch-all handles.</summary>
public static class Failures
{
    /// <summary>
    /// True for every failure, including HttpClient and Azure SDK timeouts (which throw
    /// <see cref="TaskCanceledException"/> while the run continues). False only for a
    /// cancellation while the caller's own run is cancelled, which must propagate. A provider
    /// timeout racing that cancellation propagates with it by design: the host is stopping the
    /// run, the job keeps its lease and is retried after it expires.
    /// </summary>
    public static bool Caught(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
}
