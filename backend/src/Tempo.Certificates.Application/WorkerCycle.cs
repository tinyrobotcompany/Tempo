using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application;

/// <summary>One cycle of a worker lane.</summary>
public interface ILaneCycle
{
    Task RunAsync(string lane, CancellationToken cancellationToken);
}

/// <summary>
/// Port of runtime.py <c>run_cycle</c>: one timer invocation of a lane. Nonce
/// housekeeping runs first, before any secret or provider access. The device
/// lane then runs the hourly expiry check. Each cycle reads the DNS credentials
/// through the cache and runs the lane's due jobs; CA secrets are read only
/// when a certificate job reaches the CA. A failing cycle is logged as
/// <c>worker_cycle_failed lane=…</c> and never throws, so the next timer runs.
/// </summary>
public sealed class WorkerCycle(
    IDeviceStateStore store,
    SecretCache secrets,
    IDnsProviderFactory dnsFactory,
    IAcmeIssuerFactory acmeFactory,
    IssuanceBudget budget,
    ExpiryReporter expiry,
    string acmeEnvironment,
    TimeProvider time,
    ILogger logger) : ILaneCycle
{
    public const string DnsCredentialsSecret = "spaceship-credentials";

    private const int NonceSweepLimit = 1000;

    public async Task RunAsync(string lane, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        try
        {
            await SweepNoncesAsync(cancellationToken).ConfigureAwait(false);
            if (lane == DeviceLane.Device)
            {
                await expiry.RunIfDueAsync(cancellationToken).ConfigureAwait(false);
            }

            var credentials = ParseCredentials(await secrets.GetSecretAsync(DnsCredentialsSecret, cancellationToken).ConfigureAwait(false));
            var dns = dnsFactory.Create(credentials, () => secrets.Invalidate(DnsCredentialsSecret));
            var issuer = new CloudIssuer(secrets, acmeFactory, acmeEnvironment, dns, logger);
            await new JobProcessor(store, issuer, dns, budget, time, logger).RunJobsAsync(lane, started, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            CertificateEvents.WorkerCycleFailed(logger, lane);
        }
    }

    private async Task SweepNoncesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.ExpireNoncesAsync(time.GetUtcNow().ToUnixTimeSeconds(), null, NonceSweepLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            CertificateEvents.NonceCleanupFailed(logger, "worker");
        }
    }

    private static DnsCredentials ParseCredentials(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("key", out var key) && key.GetString() is { Length: > 0 } keyValue
                && root.TryGetProperty("secret", out var secret) && secret.GetString() is { Length: > 0 } secretValue)
            {
                return new DnsCredentials(keyValue, secretValue);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Never include the parser's message: it can quote the secret.
        }

        throw new InvalidDataException("The DNS credentials secret is not {\"key\", \"secret\"} with non-empty strings.");
    }
}
