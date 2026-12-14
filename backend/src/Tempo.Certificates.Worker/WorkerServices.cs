using System.Globalization;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker;

/// <summary>
/// The worker composition root: Tables, the Key Vault secret cache, Spaceship
/// and the CA. Every setting is checked here, so a bad one fails the app at
/// start-up rather than in the first cycle.
/// </summary>
public static class WorkerServices
{
    public static IServiceCollection AddWorker(this IServiceCollection services, IConfiguration configuration)
    {
        var tables = Required(configuration, "TABLE_ENDPOINT");
        AzureClients.TableEndpoint(tables);
        var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(Required(configuration, "AZURE_CLIENT_ID")));
        var vaultUrl = Required(configuration, "KEY_VAULT_URL");
        var secrets = AzureClients.SecretSource(vaultUrl, credential);
        var acmeEnvironment = Required(configuration, "ACME_ENVIRONMENT");
        if (acmeEnvironment is not ("staging" or "production"))
        {
            throw new InvalidOperationException("ACME_ENVIRONMENT must be staging or production.");
        }

        var fleetLimit = configuration["FLEET_ISSUANCE_LIMIT"] is { Length: > 0 } limit
            ? int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 45
                ? parsed
                : throw new InvalidOperationException("FLEET_ISSUANCE_LIMIT must be 1 to 45.")
            : 40;
        // The operator relay is optional: without its settings it serves nothing, and the lanes still start.
        string[] relay = [.. new[] { "OPERATOR_HOST", "OPERATOR_TENANT_ID", "OPERATOR_REPOSITORY_ID", "OPERATOR_REPOSITORY_OWNER_ID" }.Select(name => Optional(configuration, name))];
        var operators = relay.All(value => value.Length > 0) ? new OperatorOptions(relay[0], relay[1], relay[2], relay[3]) : null;
        var factoryPrincipal = Optional(configuration, "FACTORY_PRINCIPAL_ID");
        var bootstrapPrincipal = Optional(configuration, "BOOTSTRAP_PRINCIPAL_ID");
        var restorePrincipal = Optional(configuration, "RESTORE_PRINCIPAL_ID");
        // A missing or invalid backup setting never stops the lanes: the daily backup then logs registry_backup_failed.
        var blobEndpoint = Optional(configuration, "BACKUP_BLOB_ENDPOINT");
        var backupClient = Optional(configuration, "BACKUP_CLIENT_ID");
        var backupStorage = AzureClients.IsBlobEndpoint(blobEndpoint);
        var suffix = Required(configuration, "DEVICE_SUFFIX");
        var dns = new SpaceshipDnsProviderFactory(OutboundHttp.CreateClient(), Required(configuration, "DNS_DOMAIN"), suffix);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(provider => provider.GetRequiredService<ILoggerFactory>().CreateLogger("tempo.certificates"));
        services.AddSingleton<IDeviceStateStore>(provider => AzureClients.TableStore(tables, credential, provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new SecretCache(secrets, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new WorkerCycle(
            provider.GetRequiredService<IDeviceStateStore>(),
            provider.GetRequiredService<SecretCache>(),
            dns,
            new AcmeIssuerFactory(OutboundHttp.CreateClient(), new DnsTxtProbe(DnsTxtProbe.CreateClient()), provider.GetRequiredService<TimeProvider>()),
            new IssuanceBudget(provider.GetRequiredService<IDeviceStateStore>(), fleetLimit),
            new ExpiryReporter(provider.GetRequiredService<IDeviceStateStore>(), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger>()),
            acmeEnvironment,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new OperatorEndpoint(
            operators,
            new GitHubApprovalVerifier(OutboundHttp.CreateClient(), provider.GetRequiredService<TimeProvider>()).VerifyAsync,
            new ApprovalLedger(AzureClients.State(tables, credential)).ClaimAsync,
            provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new FactoryStep(
            caller => new OperatorRegistry(AzureClients.Registry(tables, caller)), suffix, factoryPrincipal, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new CaAccountStep(
            caller => new KeyVaultBootstrapVault(AzureClients.Vault(vaultUrl, caller)), new CertesRegistrar(OutboundHttp.CreateClient()), bootstrapPrincipal, provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new RegistryRestoreStep(
            caller => new BlobBackupStore(AzureClients.BackupContainer(blobEndpoint, caller)),
            caller => new TableRegistryRows(AzureClients.Registry(tables, caller)),
            suffix, backupStorage ? restorePrincipal : "", provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => BackupJob(backupStorage, backupClient, tables, blobEndpoint, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger>()));
        services.AddSingleton<ILaneCycle>(provider => provider.GetRequiredService<WorkerCycle>());
        return services;
    }

    /// <summary>The daily export with the backup identity, which only reads the registry and adds blobs;
    /// without its settings every run fails visibly as <c>registry_backup_failed</c>.</summary>
    private static RegistryBackupJob BackupJob(bool storage, string client, string tables, string blobEndpoint, TimeProvider time, ILogger logger)
    {
        if (!storage || client.Length == 0)
        {
            return new RegistryBackupJob(UnconfiguredBackup.Instance, UnconfiguredBackup.Instance, time, logger);
        }

        var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(client));
        return new RegistryBackupJob(
            new TableRegistryRows(AzureClients.Registry(tables, credential)), new BlobBackupStore(AzureClients.BackupContainer(blobEndpoint, credential)), time, logger);
    }

    private static string Optional(IConfiguration configuration, string name) => configuration[name] ?? "";

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException(name + " is not set.");
}
