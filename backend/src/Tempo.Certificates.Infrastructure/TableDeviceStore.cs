using System.Runtime.CompilerServices;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>
/// Port of store.py <c>TableStore</c>: <c>DeviceState</c> rows joined with the
/// read-only <c>DeviceRegistry</c>. A device request's nonce and its row change
/// are one entity-group transaction, so Azure commits both or neither and a
/// failed ETag never consumes the nonce. The registry is only ever read.
/// </summary>
public sealed class TableDeviceStore(TableClient state, TableClient registry, ILogger logger) : IDeviceStateStore
{
    private const string Identity = "identity";
    private const string Fleet = "fleet";
    private const string Issuance = "issuance";
    private const string Expiry = "expiry";
    private const string NoncePrefix = "nonce-";

    public async Task<DeviceRow?> GetAsync(string identifier, string lane, CancellationToken cancellationToken)
    {
        var registration = await registry.GetEntityIfExistsAsync<TableEntity>(identifier, Identity, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!registration.HasValue)
        {
            return null;
        }

        var stored = await state.GetEntityIfExistsAsync<TableEntity>(identifier, lane, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TableValueCodec.Read(identifier, lane, stored.HasValue ? stored.Value : null, registration.Value!);
    }

    public async Task<bool> AcceptAsync(DeviceRow row, string nonce, long expires, CancellationToken cancellationToken)
    {
        var entity = TableValueCodec.Write(row);
        TableTransactionAction[] actions =
        [
            new(TableTransactionActionType.Add, new TableEntity(row.Identifier, NoncePrefix + nonce) { ["expires"] = TableValueCodec.Value(expires) }),
            row.ETag is null
                ? new(TableTransactionActionType.Add, entity)
                : new(TableTransactionActionType.UpdateReplace, entity, new ETag(row.ETag)),
        ];
        try
        {
            // One change set, one table and partition: both writes commit or neither does.
            // https://learn.microsoft.com/rest/api/storageservices/performing-entity-group-transactions
            await state.SubmitTransactionAsync(actions, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TableTransactionFailedException failure) when (failure.Status == 409 && failure.FailedTransactionActionIndex == 0)
        {
            throw new RejectedRequestException("replayed_request", 409);
        }
        catch (TableTransactionFailedException failure) when (failure.Status is 409 or 412)
        {
            return false;
        }
    }

    public Task<bool> ReplaceAsync(DeviceRow row, CancellationToken cancellationToken) =>
        WriteAsync(TableValueCodec.Write(row), row.ETag, cancellationToken);

    public async Task<int> ExpireNoncesAsync(long now, string? identifier, int limit, CancellationToken cancellationToken)
    {
        var filter = "RowKey ge 'nonce-' and RowKey lt 'nonce.' and expires lt " + TableValueCodec.Literal(now);
        if (identifier is not null)
        {
            filter = "PartitionKey eq " + TableValueCodec.Literal(identifier) + " and " + filter;
        }

        var deleted = 0;
        await foreach (var entity in state.QueryAsync<TableEntity>(filter, Math.Min(limit, 100), ["PartitionKey", "RowKey"], cancellationToken).ConfigureAwait(false))
        {
            if (deleted == limit)
            {
                break;
            }

            try
            {
                await state.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All, cancellationToken).ConfigureAwait(false);
            }
            catch (RequestFailedException failure) when (failure.Status == 404)
            {
                // Another request or the worker removed it first.
            }

            deleted++;
        }

        if (deleted == limit)
        {
            CertificateEvents.NonceCleanupBudgetReached(logger, limit);
        }

        return deleted;
    }

    public async IAsyncEnumerable<DeviceRow> CandidatesAsync(long now, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Due work is durable; a crashed worker's job becomes due again when its lease expires.
        var filter = "(RowKey eq 'device' or RowKey eq 'dns') and next_attempt le " + TableValueCodec.Literal(now)
            + " and (state eq 'pending' or state eq 'running')";
        await foreach (var entity in state.QueryAsync<TableEntity>(filter, 100, ["PartitionKey", "RowKey"], cancellationToken).ConfigureAwait(false))
        {
            var row = await GetAsync(entity.PartitionKey, entity.RowKey, cancellationToken).ConfigureAwait(false);
            if (row is { Enabled: true, State: "pending" or "running" } && (row.NextAttempt ?? now + 1) <= now)
            {
                yield return row;
            }
        }
    }

    public async Task<FleetIssuance> GetFleetIssuanceAsync(CancellationToken cancellationToken)
    {
        var stored = await FleetRowAsync(Issuance, cancellationToken).ConfigureAwait(false);
        return new FleetIssuance(stored is null ? "" : TableValueCodec.Text(stored, "history") ?? "", stored?.ETag.ToString());
    }

    public Task<bool> ReplaceFleetIssuanceAsync(FleetIssuance issuance, CancellationToken cancellationToken) =>
        WriteAsync(new TableEntity(Fleet, Issuance) { ["history"] = issuance.History }, issuance.ETag, cancellationToken);

    public async Task<ExpiryCheck> GetExpiryCheckAsync(CancellationToken cancellationToken)
    {
        var stored = await FleetRowAsync(Expiry, cancellationToken).ConfigureAwait(false);
        return new ExpiryCheck(stored is null ? 0 : TableValueCodec.Number(stored, "last_expiry_check") ?? 0, stored?.ETag.ToString());
    }

    public Task<bool> ReplaceExpiryCheckAsync(ExpiryCheck check, CancellationToken cancellationToken) =>
        WriteAsync(new TableEntity(Fleet, Expiry) { ["last_expiry_check"] = TableValueCodec.Value(check.LastCompleted) }, check.ETag, cancellationToken);

    public async Task<int> CountCertificatesExpiringBeforeAsync(long time, CancellationToken cancellationToken)
    {
        var count = 0;
        var filter = "RowKey eq 'device' and expires_at lt " + TableValueCodec.Literal(time);
        await foreach (var entity in state.QueryAsync<TableEntity>(filter, 100, ["PartitionKey"], cancellationToken).ConfigureAwait(false))
        {
            var registration = await registry.GetEntityIfExistsAsync<TableEntity>(entity.PartitionKey, Identity, ["enabled"], cancellationToken).ConfigureAwait(false);
            if (registration.HasValue && registration.Value!.TryGetValue("enabled", out var enabled) && enabled is true)
            {
                count++;
            }
        }

        return count;
    }

    private async Task<TableEntity?> FleetRowAsync(string rowKey, CancellationToken cancellationToken)
    {
        var stored = await state.GetEntityIfExistsAsync<TableEntity>(Fleet, rowKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return stored.HasValue ? stored.Value : null;
    }

    /// <summary>Creates the entity when <paramref name="etag"/> is null, else replaces it if the ETag is current.</summary>
    private async Task<bool> WriteAsync(TableEntity entity, string? etag, CancellationToken cancellationToken)
    {
        try
        {
            if (etag is null)
            {
                await state.AddEntityAsync(entity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await state.UpdateEntityAsync(entity, new ETag(etag), TableUpdateMode.Replace, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (RequestFailedException failure) when (failure.Status is 404 or 409 or 412)
        {
            return false;
        }
    }
}
