using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Infrastructure;

/// <summary>
/// Azure SDK clients as design section 3 sets them (mirroring the Python
/// <c>logging_enable=False</c>, <c>retry_total=2</c> and timeouts), reached
/// only at the expected Azure HTTPS endpoints.
/// </summary>
public static class AzureClients
{
    public static T Configure<T>(T options)
        where T : ClientOptions
    {
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.Retry.MaxRetries = 2;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        options.Transport = new HttpClientTransport(OutboundHttp.CreateHandler());
        return options;
    }

    /// <summary>The endpoint, if it is an Azure HTTPS Table endpoint; checked at start-up.</summary>
    public static Uri TableEndpoint(string endpoint) => Endpoint(endpoint, ".table.core.windows.net", "TABLE_ENDPOINT");

    /// <summary>The <c>DeviceState</c> and <c>DeviceRegistry</c> tables at an Azure HTTPS Table endpoint.</summary>
    public static TableDeviceStore TableStore(string endpoint, TokenCredential credential, ILogger logger)
    {
        var service = new TableServiceClient(TableEndpoint(endpoint), credential, Configure(new TableClientOptions()));
        return new TableDeviceStore(service.GetTableClient("DeviceState"), service.GetTableClient("DeviceRegistry"), logger);
    }

    /// <summary>The <c>DeviceRegistry</c> table with an operator caller's own token.</summary>
    public static TableClient Registry(string endpoint, TokenCredential caller) =>
        new(TableEndpoint(endpoint), "DeviceRegistry", caller, Configure(new TableClientOptions()));

    /// <summary>The <c>DeviceState</c> table with the app's identity.</summary>
    public static TableClient State(string endpoint, TokenCredential credential) =>
        new(TableEndpoint(endpoint), "DeviceState", credential, Configure(new TableClientOptions()));

    public static KeyVaultSecretSource SecretSource(string url, TokenCredential credential) => new(Vault(url, credential));

    /// <summary>The Key Vault client, with the app's identity or an operator caller's own token.</summary>
    public static SecretClient Vault(string url, TokenCredential credential) =>
        new(Endpoint(url, ".vault.azure.net", "KEY_VAULT_URL"), credential, Configure(new SecretClientOptions()));

    /// <summary>The <c>device-registry-backups</c> container (design 9), with the backup identity or the restore caller's token.</summary>
    public static BlobContainerClient BackupContainer(string endpoint, TokenCredential credential) =>
        new(new Uri(Endpoint(endpoint, ".blob.core.windows.net", "BACKUP_BLOB_ENDPOINT"), "device-registry-backups"), credential, Configure(new BlobClientOptions()));

    public static bool IsBlobEndpoint(string endpoint) => IsEndpoint(endpoint, ".blob.core.windows.net");

    private static bool IsEndpoint(string value, string hostSuffix) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith(hostSuffix, StringComparison.Ordinal);

    private static Uri Endpoint(string value, string hostSuffix, string setting) =>
        IsEndpoint(value, hostSuffix)
            ? new Uri(value)
            : throw new InvalidOperationException(setting + " must be an Azure HTTPS endpoint ending in " + hostSuffix + ".");
}
