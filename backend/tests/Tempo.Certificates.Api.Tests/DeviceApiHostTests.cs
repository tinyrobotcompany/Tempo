using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tempo.Certificates.Architecture;

namespace Tempo.Certificates.Api.Tests;

public sealed class DeviceApiHostTests
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["TABLE_ENDPOINT"] = "https://sttempo.table.core.windows.net",
        ["DEVICE_SUFFIX"] = "tempo.tinyrobotcompany.io",
        ["AZURE_CLIENT_ID"] = "00000000-0000-0000-0000-000000000001",
    };

    [Fact]
    public void The_app_exposes_exactly_the_device_health_and_fallback_functions()
    {
        var functions = typeof(DeviceFunctions).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .Select(method => method.GetCustomAttribute<FunctionAttribute>()?.Name)
            .OfType<string>()
            .Order(StringComparer.Ordinal);

        Assert.Equal(["Device", "Fallback", "Health"], functions);
    }

    [Fact]
    public async Task The_functions_route_to_the_endpoint()
    {
        using var provider = Services(Settings);
        var functions = new DeviceFunctions(provider.GetRequiredService<DeviceEndpoint>());
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";

        Assert.Equal(405, ((ContractResult)await functions.Device(context.Request)).Response.Status);
        Assert.Equal(200, ((ContractResult)functions.Health(context.Request)).Response.Status);
        Assert.Equal(404, ((ContractResult)functions.Fallback(context.Request)).Response.Status);
    }

    [Theory]
    [InlineData("TABLE_ENDPOINT", "http://sttempo.table.core.windows.net")]
    [InlineData("TABLE_ENDPOINT", "https://sttempo.blob.core.windows.net")]
    [InlineData("TABLE_ENDPOINT", null)]
    [InlineData("DEVICE_SUFFIX", null)]
    [InlineData("AZURE_CLIENT_ID", null)]
    public void Missing_or_unsafe_settings_fail_at_start_up(string name, string? value)
    {
        var settings = new Dictionary<string, string?>(Settings) { [name] = value };

        Assert.Throws<InvalidOperationException>(() => Services(settings));
    }

    [Fact]
    public void The_api_references_only_the_inner_layers_and_no_worker() =>
        Assert.Equal(["Tempo.Certificates.Infrastructure"], ArchitectureRules.ProjectReferences("Tempo.Certificates.Api"));

    private static ServiceProvider Services(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDeviceApi(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider();
    }
}
