using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application;

/// <summary>
/// Port of worker.py <c>Worker</c>: restart-safe certificate and DNS jobs. A
/// job runs under a lease; every write re-reads the row and stops if the lease
/// was lost, the lease expired or the device was revoked. No device key
/// material is accepted or stored. Provider exceptions are never logged, so
/// URLs, headers and CSRs cannot leak into telemetry.
/// </summary>
public sealed class JobProcessor(
    IDeviceStateStore store,
    ICertificateIssuer issuer,
    IDnsProvider dns,
    IssuanceBudget budget,
    TimeProvider time,
    ILogger logger)
{
    private readonly IDeviceStateStore store = store;
    private readonly IssuanceBudget budget = budget;

    public const int LeaseSeconds = 900;

    /// <summary>After its first job, a worker invocation starts no further job once this has passed
    /// since its start; the worker's functionTimeout (30 minutes) leaves a worst-case job room.</summary>
    public static readonly TimeSpan StartBudget = TimeSpan.FromMinutes(2);

    private const int MaxAttempts = 4;
    private const int CheckpointAttempts = 8;
    private const long Day = 86400;

    /// <summary>Processes the due jobs of one lane. The first always starts, so slow pre-work cannot
    /// stall the lane; no further job starts once <see cref="StartBudget"/> has passed since
    /// <paramref name="started"/> (a <see cref="TimeProvider"/> timestamp).</summary>
    public async Task RunJobsAsync(string lane, long started, CancellationToken cancellationToken)
    {
        var first = true;
        await foreach (var candidate in store.CandidatesAsync(Now(), cancellationToken).ConfigureAwait(false))
        {
            if (candidate.Lane != lane)
            {
                continue;
            }

            if (!first && time.GetElapsedTime(started) >= StartBudget)
            {
                return;
            }

            first = false;
            await ProcessAsync(candidate, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ProcessAsync(DeviceRow candidate, CancellationToken cancellationToken)
    {
        var now = Now();
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        candidate.State = "running";
        candidate.Lease = token;
        candidate.NextAttempt = now + LeaseSeconds;
        candidate.Attempts = (candidate.Attempts ?? 0) + 1;
        if (!await store.ReplaceAsync(candidate, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var job = new Lease(this, candidate.Identifier, candidate.Lane, token);
        try
        {
            await RunAsync(job, now, cancellationToken).ConfigureAwait(false);
        }
        catch (LeaseLostException)
        {
            CertificateEvents.JobLeaseLost(logger);
        }
        catch (IssuanceBudgetReachedException refusal)
        {
            CertificateEvents.IssuanceBudgetReached(logger, refusal.Scope);
            await StopAsync(job, "issuance_quota", refusal.RetryAfter, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            CertificateEvents.JobFailed(logger, exception);
            await ScheduleRetryAsync(job, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(Lease job, long now, CancellationToken cancellationToken)
    {
        var row = await job.CheckpointAsync(null, cancellationToken).ConfigureAwait(false);

        // Validate durable input, the recorded challenge included, before any provider work or quota.
        if (!IsValid(row))
        {
            await job.CheckpointAsync(
                current =>
                {
                    current.State = "error";
                    current.Error = "invalid_job";
                    current.Lease = "";
                    current.RetryAfter = now + Day;
                },
                cancellationToken).ConfigureAwait(false);
            CertificateEvents.JobInvalid(logger);
            return;
        }

        if (!string.IsNullOrEmpty(row.Challenge))
        {
            await dns.RemoveChallengeAsync(row.Hostname, row.Challenge, cancellationToken).ConfigureAwait(false);
            row = await job.CheckpointAsync(current => current.Challenge = "", cancellationToken).ConfigureAwait(false);
        }

        if (row.Attempts > MaxAttempts)
        {
            await StopAsync(job, "retry_limit_reached", now + Day, cancellationToken).ConfigureAwait(false);
            return;
        }

        var operation = row.Operation!;
        if (operation == DeviceAction.Certificate)
        {
            await IssueAsync(job, row, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Record the address before publishing it, so a later job deletes it even if this one never completes.
            var published = Addresses(row.PublishedAddresses).Append(row.Address ?? "").Where(address => address.Length > 0).Distinct().ToList();
            var desired = row.DesiredAddress!;
            var recorded = string.Join(' ', published.Append(desired).Distinct());
            if (row.PublishedAddresses != recorded)
            {
                await job.CheckpointAsync(current => current.PublishedAddresses = recorded, cancellationToken).ConfigureAwait(false);
            }

            await dns.SetAddressAsync(row.Hostname, desired, published, cancellationToken).ConfigureAwait(false);
        }

        await job.CheckpointAsync(
            current =>
            {
                if (operation == DeviceAction.Certificate)
                {
                    current.Challenge = "";
                    current.Csr = "";
                }
                else
                {
                    current.Address = row.DesiredAddress;
                    current.PublishedAddresses = "";
                }

                current.State = "ready";
                current.Error = "";
                current.Lease = "";
                current.RetryAfter = now + 60;
            },
            cancellationToken).ConfigureAwait(false);
        CertificateEvents.JobSucceeded(logger, operation);
    }

    private async Task IssueAsync(Lease job, DeviceRow row, long now, CancellationToken cancellationToken)
    {
        // Persist success before cleanup, so a DNS provider outage cannot cause a duplicate order.
        if (row.CompletedJob != row.JobId)
        {
            IssuanceBudget.EnsureDeviceAllows(row, now);
            await budget.EnsureFleetAllowsAsync(now, cancellationToken).ConfigureAwait(false);
            var issued = await issuer.IssueAsync(row.Hostname, row.Csr!, new Progress(this, job), cancellationToken).ConfigureAwait(false);
            await job.CheckpointAsync(
                current =>
                {
                    current.Certificate = issued.Certificate;
                    current.RenewAfter = issued.RenewAfter;
                    current.ExpiresAt = issued.ExpiresAt;
                    current.CompletedJob = row.JobId;
                },
                cancellationToken).ConfigureAwait(false);
        }

        var latest = await job.CheckpointAsync(null, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(latest.Challenge))
        {
            await dns.RemoveChallengeAsync(latest.Hostname, latest.Challenge, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsValid(DeviceRow row)
    {
        if (!string.IsNullOrEmpty(row.Challenge) && !IsChallengeValue(row.Challenge))
        {
            return false;
        }

        try
        {
            switch (row.Operation)
            {
                case DeviceAction.Certificate:
                    if (string.IsNullOrEmpty(row.JobId))
                    {
                        return false;
                    }

                    if (row.CompletedJob != row.JobId)
                    {
                        CsrPolicy.Validate(row.Csr, row.Hostname);
                    }

                    return true;
                case DeviceAction.Address:
                    LanAddress.Validate(row.DesiredAddress);
                    foreach (var address in Addresses(row.PublishedAddresses).Append(row.Address ?? "").Where(address => address.Length > 0))
                    {
                        LanAddress.Validate(address);
                    }

                    return true;
                default:
                    return false;
            }
        }
        catch (RejectedRequestException)
        {
            return false;
        }
    }

    private static string[] Addresses(string? list) => (list ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A DNS-01 value: the base64url SHA-256 key authorization, 43 characters (RFC 8555 section 8.4).</summary>
    private static bool IsChallengeValue(string value) =>
        value.Length == 43 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static Task StopAsync(Lease job, string error, long retryAfter, CancellationToken cancellationToken) =>
        job.CheckpointAsync(
            current =>
            {
                current.State = "error";
                current.Error = error;
                current.RetryAfter = retryAfter;
            },
            cancellationToken);

    private async Task ScheduleRetryAsync(Lease job, CancellationToken cancellationToken)
    {
        try
        {
            var row = await job.CheckpointAsync(null, cancellationToken).ConfigureAwait(false);
            var attempts = row.Attempts ?? 0;
            var retryAt = Now() + Math.Min(21600, 300L << (int)Math.Min(attempts, 6));
            await job.CheckpointAsync(
                current =>
                {
                    current.State = attempts < MaxAttempts ? "pending" : "error";
                    current.NextAttempt = retryAt;
                    current.RetryAfter = retryAt;
                    current.Error = "certificate_or_dns_unavailable";
                    current.Lease = "";
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (LeaseLostException)
        {
            // Another worker owns the job now; it schedules its own retry.
        }
    }

    private long Now() => time.GetUtcNow().ToUnixTimeSeconds();

    private sealed class LeaseLostException : Exception;

    /// <summary>A job's lease: writes succeed only while the lease is held, unexpired and the device enabled.</summary>
    private sealed class Lease(JobProcessor processor, string identifier, string lane, string token)
    {
        public async Task<DeviceRow> CheckpointAsync(Action<DeviceRow>? change, CancellationToken cancellationToken)
        {
            // Status polling moves the ETag; retry without overwriting those writes.
            for (var attempt = 0; attempt < CheckpointAttempts; attempt++)
            {
                var row = await processor.store.GetAsync(identifier, lane, cancellationToken).ConfigureAwait(false);
                if (row is null || !row.Enabled || row.Lease != token || (row.NextAttempt ?? 0) <= processor.Now())
                {
                    throw new LeaseLostException();
                }

                // Each checkpoint renews the lease, so a long provider step never leaves its result unsavable.
                row.NextAttempt = processor.Now() + LeaseSeconds;
                change?.Invoke(row);
                if (await processor.store.ReplaceAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    return row;
                }
            }

            throw new LeaseLostException();
        }
    }

    /// <summary>The issuer's durable steps, bound to this job's lease.</summary>
    private sealed class Progress(JobProcessor processor, Lease job) : IIssuanceProgress
    {
        public Task RecordChallengeAsync(string value, CancellationToken cancellationToken) =>
            job.CheckpointAsync(current => current.Challenge = value, cancellationToken);

        public async Task ChargeAsync(CancellationToken cancellationToken)
        {
            // Renew and verify the lease first, so finalize starts with a full lease to save the result.
            // Then the fleet: a crash between the two charges over-counts, never under-counts.
            await job.CheckpointAsync(null, cancellationToken).ConfigureAwait(false);
            var now = processor.Now();
            await processor.budget.ChargeFleetAsync(now, cancellationToken).ConfigureAwait(false);
            await job.CheckpointAsync(current => IssuanceBudget.ChargeDevice(current, now), cancellationToken).ConfigureAwait(false);
        }
    }
}
