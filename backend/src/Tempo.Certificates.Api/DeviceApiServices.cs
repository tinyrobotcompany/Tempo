using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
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
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var tables) || tables.Scheme != Uri.UriSchemeHttps
            || !tables.Host.EndsWith(".table.core.windows.net", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("TABLE_ENDPOINT must be an Azure HTTPS Table endpoint.");
        }

        var suffix = Required(configuration, "DEVICE_SUFFIX");
        var clientId = Required(configuration, "AZURE_CLIENT_ID");

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(provider => provider.GetRequiredService<ILoggerFactory>().CreateLogger("tempo.certificates"));
        services.AddSingleton<IDeviceStateStore>(provider =>
        {
            var client = new TableServiceClient(tables, new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId)), AzureOptions.Configure(new TableClientOptions()));
            return new TableDeviceStore(client.GetTableClient("DeviceState"), client.GetTableClient("DeviceRegistry"), provider.GetRequiredService<ILogger>());
        });
        services.AddSingleton(provider => new AdmissionGate(provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new DeviceRequestHandler(
            provider.GetRequiredService<IDeviceStateStore>(), suffix, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new DeviceEndpoint(
            provider.GetRequiredService<AdmissionGate>().Accept, provider.GetRequiredService<DeviceRequestHandler>().HandleAsync));
        return services;
    }

    internal static string Required(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException(name + " is not set.");
}

/// <summary>Azure SDK client settings from design section 3: no SDK logging or tracing, two retries, the hardened transport.</summary>
public static class AzureOptions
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
}
