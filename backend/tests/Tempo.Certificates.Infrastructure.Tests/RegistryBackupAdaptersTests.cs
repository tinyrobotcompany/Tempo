using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class RegistryBackupAdaptersTests(Azurite azurite)
{
    private static readonly Dictionary<string, object> Row = new()
    {
        ["PartitionKey"] = "0123456789abcdef0123456789abcdef",
        ["RowKey"] = "identity",
        ["public_key"] = "pem",
        ["enabled"] = true,
        ["hostname"] = "d-0123456789abcdef0123456789abcdef.tempo.tinyrobotcompany.io",
        ["serial"] = "S1",
        ["registered_at"] = 1_800_000_000L,
        ["count"] = 3,
    };

    [Fact]
    public async Task Registry_rows_keep_their_table_types_and_no_metadata()
    {
        var rows = new TableRegistryRows(await azurite.TableAsync());

        Assert.True(await rows.AddAsync(Row, Token));
        var listed = await rows.ListAsync(Token).ToListAsync(Token);
        var read = (await rows.GetAsync("0123456789abcdef0123456789abcdef", "identity", Token))!;

        Assert.Equal(Row.OrderBy(pair => pair.Key, StringComparer.Ordinal), Assert.Single(listed).OrderBy(pair => pair.Key, StringComparer.Ordinal));
        Assert.Equal(Row.OrderBy(pair => pair.Key, StringComparer.Ordinal), read.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        Assert.IsType<long>(read["registered_at"]);
        Assert.IsType<int>(read["count"]);
    }

    [Fact]
    public async Task A_missing_row_reads_as_null_and_an_existing_one_is_never_overwritten()
    {
        var table = await azurite.TableAsync();
        var rows = new TableRegistryRows(table);

        Assert.Null(await rows.GetAsync("absent", "identity", Token));
        Assert.True(await rows.AddAsync(Row, Token));
        Assert.False(await rows.AddAsync(new Dictionary<string, object>(Row) { ["enabled"] = false }, Token));
        Assert.Equal(true, (await table.GetEntityAsync<TableEntity>("0123456789abcdef0123456789abcdef", "identity", cancellationToken: Token)).Value["enabled"]);
    }

    [Fact]
    public async Task Backups_are_created_once_read_back_and_listed_oldest_first()
    {
        var blobs = new BlobBackupStore(await azurite.ContainerAsync());

        await blobs.CreateAsync("device-registry/2027/01/16/20270116T080000Z.json", "b"u8.ToArray(), Token);
        await blobs.CreateAsync("device-registry/2027/01/15/20270115T080000Z.json", "a"u8.ToArray(), Token);
        var replace = await Assert.ThrowsAsync<RequestFailedException>(() => blobs.CreateAsync("device-registry/2027/01/15/20270115T080000Z.json", "x"u8.ToArray(), Token));

        Assert.Equal(409, replace.Status);
        Assert.Equal("a"u8.ToArray(), await blobs.ReadAsync("device-registry/2027/01/15/20270115T080000Z.json", Token));
        Assert.Equal(["device-registry/2027/01/15/20270115T080000Z.json", "device-registry/2027/01/16/20270116T080000Z.json"], await blobs.NamesAsync(Token));
    }

    [Fact]
    public async Task Only_backup_prefixed_blobs_are_listed()
    {
        var container = await azurite.ContainerAsync();
        await container.UploadBlobAsync("other/file.json", BinaryData.FromString("{}"), Token);

        Assert.Empty(await new BlobBackupStore(container).NamesAsync(Token));
    }

    [Theory]
    [InlineData("https://sttempo.blob.core.windows.net", true)]
    [InlineData("http://sttempo.blob.core.windows.net", false)]
    [InlineData("", false)]
    [InlineData("https://sttempo.table.core.windows.net", false)]
    public void The_backup_container_needs_an_azure_https_blob_endpoint(string endpoint, bool valid)
    {
        Assert.Equal(valid, AzureClients.IsBlobEndpoint(endpoint));
        var create = () => AzureClients.BackupContainer(endpoint, new NoCredential());

        if (valid)
        {
            Assert.Equal("device-registry-backups", create().Name);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(create);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class NoCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
