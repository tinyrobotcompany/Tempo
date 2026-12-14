using Azure.Data.Tables;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class OperatorTablesTests(Azurite azurite)
{
    private static readonly RegistryEntry Entry = new(
        "0123456789abcdef0123456789abcdef", "-----BEGIN PUBLIC KEY-----\nkey\n-----END PUBLIC KEY-----\n",
        "d-0123456789abcdef0123456789abcdef.tempo.tinyrobotcompany.io", "TEMPO-0001", 1_800_000_000);

    [Fact]
    public async Task An_approval_is_claimed_once_and_a_replay_is_refused()
    {
        var ledger = new ApprovalLedger(await azurite.TableAsync());

        Assert.True(await ledger.ClaimAsync(new Approval("6d9f1c2e-0000-4000-8000-000000000001", 1_800_000_300), Token));
        Assert.False(await ledger.ClaimAsync(new Approval("6d9f1c2e-0000-4000-8000-000000000001", 1_800_000_300), Token));
        Assert.True(await ledger.ClaimAsync(new Approval("6d9f1c2e-0000-4000-8000-000000000002", 1_800_000_300), Token));
    }

    [Fact]
    public async Task The_claim_row_is_kept_apart_from_device_rows_with_its_expiry()
    {
        var table = await azurite.TableAsync();

        await new ApprovalLedger(table).ClaimAsync(new Approval("jti-1", 1_800_000_300), Token);

        var row = (await table.GetEntityAsync<TableEntity>("operator-approval", "jti-1", cancellationToken: Token)).Value;
        Assert.Equal(1_800_000_300, row["expires"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a#b")]
    [InlineData("a\u0001b")]
    public async Task An_approval_id_that_cannot_be_a_row_key_is_refused(string id)
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(async () => await new ApprovalLedger(await azurite.TableAsync()).ClaimAsync(new Approval(id, 1), Token));

        Assert.Equal("approval_invalid", failure.Code);
    }

    [Fact]
    public async Task A_device_is_registered_once_in_the_python_shape()
    {
        var table = await azurite.TableAsync();
        var registry = new OperatorRegistry(table);

        await registry.CheckAccessAsync(Token);
        await registry.RegisterAsync(Entry, Token);
        var duplicate = await Assert.ThrowsAsync<RejectedRequestException>(() => registry.RegisterAsync(Entry, Token));

        Assert.Equal(("device_already_registered", 409), (duplicate.Code, duplicate.Status));
        var row = (await table.GetEntityAsync<TableEntity>(Entry.Id, "identity", cancellationToken: Token)).Value;
        Assert.Equal(
            [("enabled", (object)true), ("hostname", Entry.Hostname), ("public_key", Entry.PublicKey), ("registered_at", 1_800_000_000), ("serial", "TEMPO-0001")],
            row.Keys.Where(key => key is not ("PartitionKey" or "RowKey" or "Timestamp" or "odata.etag")).Order(StringComparer.Ordinal).Select(key => (key, row[key])));
    }

    [Fact]
    public async Task An_inaccessible_registry_fails_the_access_check()
    {
        var missing = azurite.Service.GetTableClient("missing" + Guid.NewGuid().ToString("N")[..8]);

        await Assert.ThrowsAsync<Azure.RequestFailedException>(() => new OperatorRegistry(missing).CheckAccessAsync(Token));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
