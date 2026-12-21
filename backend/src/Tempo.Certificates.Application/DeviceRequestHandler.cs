using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Application;

/// <summary>
/// Port of service.py <c>DeviceService</c>: authenticates a device request,
/// then records at most one job per lane together with the request's nonce.
/// It holds no DNS or CA credentials; the worker does the provider work.
/// </summary>
public sealed class DeviceRequestHandler(IDeviceStateStore store, string suffix, TimeProvider time, ILogger logger)
{
    private const int Attempts = 4;
    private const int RequestWindowSeconds = 60;
    private const int RequestsPerWindow = 30;
    private const int NonceSweepLimit = 32;
    private const int NonceLifetimeSeconds = 600;
    private const int RetryAfterSeconds = 30;

    public async Task<DeviceReply> HandleAsync(ReadOnlyMemory<byte> body, string signature, CancellationToken cancellationToken)
    {
        var request = RequestDecoder.Decode(body.Span);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var lane = request.Action == DeviceAction.Address ? DeviceLane.Dns : DeviceLane.Device;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = await store.GetAsync(request.DeviceId, lane, cancellationToken).ConfigureAwait(false);
            if (row is null || !row.Enabled)
            {
                throw new RejectedRequestException("device_not_enrolled", 401);
            }

            RequestSignature.Authenticate(request, body.Span, signature, row.PublicKey, now);
            if (attempt == 0)
            {
                await SweepNoncesAsync(request.DeviceId, now, cancellationToken).ConfigureAwait(false);
            }

            var name = DeviceHostname.For(request.DeviceId, suffix);
            if (row.Hostname != name)
            {
                throw new RejectedRequestException("device_configuration_mismatch", 503);
            }

            if (now - (row.RequestWindow ?? 0) >= RequestWindowSeconds)
            {
                row.RequestWindow = now;
                row.RequestCount = 0;
            }

            if ((row.RequestCount ?? 0) >= RequestsPerWindow)
            {
                throw new RejectedRequestException("slow_down", 429);
            }

            var reply = await DecideAsync(request, row, name, now, cancellationToken).ConfigureAwait(false);
            row.LastRequest = now;
            row.RequestCount = (row.RequestCount ?? 0) + 1;
            // Authenticated, so issued_at is within the clock skew of now.
            if (await store.AcceptAsync(row, request.Nonce, (long)request.IssuedAt + NonceLifetimeSeconds, cancellationToken).ConfigureAwait(false))
            {
                return reply;
            }
        }

        throw new RejectedRequestException("busy", 409);
    }

    private async Task<DeviceReply> DecideAsync(DeviceRequest request, DeviceRow row, string name, long now, CancellationToken cancellationToken)
    {
        var action = request.Action;
        string? csr = null;
        string? address = null;
        if (action == DeviceAction.Certificate)
        {
            CsrPolicy.Validate(request.Csr, name);
            csr = ((JsonString)request.Csr!).Value;
        }
        else if (action == DeviceAction.Address)
        {
            address = LanAddress.Validate(request.Address);
        }

        // One mutation per lane at a time. Status never changes job data.
        if (action != DeviceAction.Status && row.State is "pending" or "running")
        {
            return Accepted(row.State);
        }

        if (action == DeviceAction.Certificate && now < (row.RenewAfter ?? 0))
        {
            // Serve the issued certificate, even if a device retries after a reboot.
            return Status(row, dns: null);
        }

        // An unfinished publish may have left other records: run the job to clean them up.
        if (action == DeviceAction.Address && address == row.Address && string.IsNullOrEmpty(row.PublishedAddresses))
        {
            var device = await store.GetAsync(request.DeviceId, DeviceLane.Device, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The device registration disappeared during the request.");
            return Status(device, row);
        }

        if (action == DeviceAction.Status)
        {
            return Status(row, await store.GetAsync(request.DeviceId, DeviceLane.Dns, cancellationToken).ConfigureAwait(false));
        }

        if (now < (row.RetryAfter ?? 0))
        {
            throw new RejectedRequestException("retry_later", 429);
        }

        row.State = "pending";
        row.Operation = action;
        row.Attempts = 0;
        row.NextAttempt = now;
        row.JobId = request.Nonce;
        row.Error = "";
        if (csr is not null)
        {
            row.Csr = csr;
        }
        else
        {
            row.DesiredAddress = address;
        }

        return Accepted("pending");
    }

    private async Task SweepNoncesAsync(string identifier, long now, CancellationToken cancellationToken)
    {
        // Independent of worker health. If cleanup storage is unavailable, fail
        // before admitting more nonces instead of accumulating unbounded state.
        try
        {
            await store.ExpireNoncesAsync(now, identifier, NonceSweepLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            CertificateEvents.NonceCleanupFailed(logger, "denied");
            throw;
        }
    }

    private static DeviceReply Accepted(string state) => new(202, new JobAccepted(state, RetryAfterSeconds));

    private static DeviceReply Status(DeviceRow row, DeviceRow? dns) =>
        new(200, new DeviceStatus(
            row.Hostname,
            row.State,
            row.Certificate ?? "",
            row.RenewAfter ?? 0,
            row.ExpiresAt ?? 0,
            dns?.Address ?? "",
            dns?.State ?? "idle",
            row.Error ?? "",
            RetryAfterSeconds));
}
