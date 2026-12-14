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
        var operators = new OperatorOptions(
            Required(configuration, "OPERATOR_HOST"),
            Required(configuration, "OPERATOR_TENANT_ID"),
            Required(configuration, "OPERATOR_REPOSITORY_ID"),
            Required(configuration, "OPERATOR_REPOSITORY_OWNER_ID"));
        var factoryPrincipal = Required(configuration, "FACTORY_PRINCIPAL_ID");
        var bootstrapPrincipal = Required(configuration, "BOOTSTRAP_PRINCIPAL_ID");
        var restorePrincipal = Required(configuration, "RESTORE_PRINCIPAL_ID");
        // The backup identity only reads the registry and adds blobs; the app identity has neither right.
        var backupCredential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(Required(configuration, "BACKUP_CLIENT_ID")));
        var blobEndpoint = Required(configuration, "BACKUP_BLOB_ENDPOINT");
        var backups = AzureClients.BackupContainer(blobEndpoint, backupCredential);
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
            caller => new OperatorRegistry(AzureClients.Registry(tables, caller)), suffix, factoryPrincipal, operators, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new CaAccountStep(
            caller => new KeyVaultBootstrapVault(AzureClients.Vault(vaultUrl, caller)), new CertesRegistrar(OutboundHttp.CreateClient()), bootstrapPrincipal, operators, provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new RegistryRestoreStep(
            caller => new BlobBackupStore(AzureClients.BackupContainer(blobEndpoint, caller)),
            caller => new TableRegistryRows(AzureClients.Registry(tables, caller)),
            suffix, restorePrincipal, operators, provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new RegistryBackupJob(
            new TableRegistryRows(AzureClients.Registry(tables, backupCredential)), new BlobBackupStore(backups), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger>()));
        services.AddSingleton<ILaneCycle>(provider => provider.GetRequiredService<WorkerCycle>());
        return services;
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException(name + " is not set.");
}
