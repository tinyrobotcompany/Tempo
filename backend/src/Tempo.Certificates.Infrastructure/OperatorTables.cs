using Azure;
using Azure.Data.Tables;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>
/// Single use for approval tokens: the token's <c>jti</c> becomes a
/// <c>DeviceState</c> row (<c>operator-approval</c>, expiring with the token),
/// claimed only after Azure has accepted the caller's data-plane token.
/// </summary>
public sealed class ApprovalLedger(TableClient state)
{
    public async Task<bool> ClaimAsync(Approval approval, CancellationToken cancellationToken)
    {
        // Row keys may not contain / \ # ? or control characters.
        if (approval.Id.Length is 0 or > 256 || approval.Id.Any(character => character is '/' or '\\' or '#' or '?' || char.IsControl(character)))
        {
            throw new RejectedRequestException("approval_invalid", 401);
        }

        try
        {
            await state.AddEntityAsync(new TableEntity("operator-approval", approval.Id) { ["expires"] = TableValueCodec.Value(approval.Expires) }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException failure) when (failure.Status == 409)
        {
            return false;
        }
    }
}

/// <summary>The factory step's <c>DeviceRegistry</c> access, through the caller's token only.</summary>
public sealed class OperatorRegistry(TableClient registry) : IOperatorRegistry
{
    /// <summary>One read that only succeeds if Azure accepts the caller's token and role.</summary>
    public async Task CheckAccessAsync(CancellationToken cancellationToken)
    {
        await using var pages = registry.QueryAsync<TableEntity>(maxPerPage: 1, select: ["PartitionKey"], cancellationToken: cancellationToken).AsPages().GetAsyncEnumerator(cancellationToken);
        await pages.MoveNextAsync().ConfigureAwait(false);
    }

    /// <summary>Adds the row exactly as manufacturing.py did; an existing device is never overwritten.</summary>
    public async Task RegisterAsync(RegistryEntry entry, CancellationToken cancellationToken)
    {
        var row = new TableEntity(entry.Id, "identity")
        {
            ["public_key"] = entry.PublicKey,
            ["hostname"] = entry.Hostname,
            ["enabled"] = true,
            ["serial"] = entry.Serial,
            ["registered_at"] = TableValueCodec.Value(entry.RegisteredAt),
        };
        try
        {
            await registry.AddEntityAsync(row, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException failure) when (failure.Status == 409)
        {
            throw new RejectedRequestException("device_already_registered", 409);
        }
    }
}
