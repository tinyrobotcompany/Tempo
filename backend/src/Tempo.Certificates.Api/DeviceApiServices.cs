using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Api;

/// <summary>The device-api composition root: the API holds Table access only, never DNS or CA secrets.</summary>
public static class DeviceApiServices
{
    public static IServiceCollection AddDeviceApi(this IServiceCollection services, IConfiguration configuration)
    {
        var endpoint = Required(configuration, "TABLE_ENDPOINT");
        var suffix = Required(configuration, "DEVICE_SUFFIX");
        var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(Required(configuration, "AZURE_CLIENT_ID")));
        AzureClients.TableEndpoint(endpoint);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(provider => provider.GetRequiredService<ILoggerFactory>().CreateLogger("tempo.certificates"));
        services.AddSingleton<IDeviceStateStore>(provider => AzureClients.TableStore(endpoint, credential, provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new AdmissionGate(provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new DeviceRequestHandler(
            provider.GetRequiredService<IDeviceStateStore>(), suffix, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new DeviceEndpoint(
            provider.GetRequiredService<AdmissionGate>().Accept, provider.GetRequiredService<DeviceRequestHandler>().HandleAsync));
        return services;
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException(name + " is not set.");
}
