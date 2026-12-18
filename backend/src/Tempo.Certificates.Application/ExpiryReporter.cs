using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application;

/// <summary>
/// The hourly expiry check (#54): once per clock hour, logs how many enabled
/// devices hold a certificate expiring within 14 days. The completion time is
/// recorded only after the check succeeds, so a missed or failed hour is caught
/// up on the next run; only the worker that records it logs the count.
/// </summary>
public sealed class ExpiryReporter(IDeviceStateStore store, TimeProvider time, ILogger logger)
{
    private const long Hour = 3600;
    private const long Horizon = 14 * 86400;

    public async Task RunIfDueAsync(CancellationToken cancellationToken)
    {
        try
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var check = await store.GetExpiryCheckAsync(cancellationToken).ConfigureAwait(false);
            if (check.LastCompleted >= now - (now % Hour))
            {
                return;
            }

            var count = await store.CountCertificatesExpiringBeforeAsync(now + Horizon, cancellationToken).ConfigureAwait(false);
            if (await store.ReplaceExpiryCheckAsync(check with { LastCompleted = now }, cancellationToken).ConfigureAwait(false) && count > 0)
            {
                CertificateEvents.CertificatesExpiringSoon(logger, count);
            }
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            CertificateEvents.ExpiryCheckFailed(logger);
        }
    }
}
