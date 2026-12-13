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
        var secrets = AzureClients.SecretSource(Required(configuration, "KEY_VAULT_URL"), credential);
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
        var dns = new SpaceshipDnsProviderFactory(OutboundHttp.CreateClient(), Required(configuration, "DNS_DOMAIN"), Required(configuration, "DEVICE_SUFFIX"));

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
        services.AddSingleton(provider => new LaneFunctions(provider.GetRequiredService<WorkerCycle>().RunAsync));
        return services;
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException(name + " is not set.");
}
