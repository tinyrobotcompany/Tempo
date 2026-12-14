using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tempo.Certificates.Application;
using Tempo.Certificates.Architecture;

namespace Tempo.Certificates.Worker.Tests;

public sealed class WorkerHostTests
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["TABLE_ENDPOINT"] = "https://sttempo.table.core.windows.net",
        ["KEY_VAULT_URL"] = "https://kv-tempo.vault.azure.net/",
        ["AZURE_CLIENT_ID"] = "00000000-0000-0000-0000-000000000001",
        ["DNS_DOMAIN"] = "tinyrobotcompany.io",
        ["DEVICE_SUFFIX"] = "tempo.tinyrobotcompany.io",
        ["ACME_ENVIRONMENT"] = "staging",
    };

    [Fact]
    public void The_app_has_exactly_the_two_lane_timers_on_their_schedules()
    {
        var timers = typeof(LaneFunctions).GetMethods()
            .Where(method => method.GetCustomAttribute<FunctionAttribute>() is not null)
            .ToDictionary(
                method => method.GetCustomAttribute<FunctionAttribute>()!.Name,
                method => method.GetParameters().Select(parameter => parameter.GetCustomAttribute<TimerTriggerAttribute>()?.Schedule).Single(schedule => schedule is not null));

        Assert.Equal(new Dictionary<string, string?> { ["DnsLane"] = "*/30 * * * * *", ["DeviceLane"] = "0 * * * * *" }, timers);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_dns_job_runs_while_certificate_is_waiting")]
    public async Task A_dns_job_runs_while_a_certificate_job_is_waiting()
    {
        var entered = new TaskCompletionSource();
        var addressDone = new TaskCompletionSource();
        var lanes = new LaneFunctions(new Lanes(async (lane, _) =>
        {
            if (lane == DeviceLane.Device)
            {
                entered.SetResult();
                await addressDone.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
            }
            else
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
                addressDone.SetResult();
            }
        }));

        await Task.WhenAll(Task.Run(() => lanes.DeviceLane(null!, Token), Token), Task.Run(() => lanes.DnsLane(null!, Token), Token));

        Assert.True(addressDone.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void All_settings_compose_a_worker_cycle()
    {
        using var provider = Services(Settings);

        Assert.NotNull(provider.GetRequiredService<WorkerCycle>());
        // The Functions host builds function classes with ActivatorUtilities, never from a registration.
        Assert.NotNull(ActivatorUtilities.CreateInstance<LaneFunctions>(provider));
    }

    [Fact]
    public void The_program_builds_the_isolated_worker_pipeline_with_the_lane_timers()
    {
        using var host = WorkerHost.Build([.. Settings.Select(setting => "--" + setting.Key + "=" + setting.Value)]);

        Assert.NotNull(host.Services.GetRequiredService<IFunctionActivator>());
        Assert.NotNull(host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WorkerOptions>>().Value);
        Assert.NotNull(ActivatorUtilities.CreateInstance<LaneFunctions>(host.Services));
    }

    [Theory]
    [InlineData("TABLE_ENDPOINT", "https://sttempo.blob.core.windows.net")]
    [InlineData("KEY_VAULT_URL", "http://kv-tempo.vault.azure.net/")]
    [InlineData("AZURE_CLIENT_ID", null)]
    [InlineData("DNS_DOMAIN", null)]
    [InlineData("DEVICE_SUFFIX", "tempo.example.com")]
    [InlineData("ACME_ENVIRONMENT", "test")]
    [InlineData("FLEET_ISSUANCE_LIMIT", "46")]
    [InlineData("FLEET_ISSUANCE_LIMIT", "forty")]
    public void Missing_or_unsafe_settings_fail_at_start_up(string name, string? value)
    {
        var settings = new Dictionary<string, string?>(Settings) { [name] = value };

        var failure = Record.Exception(() => Services(settings));

        Assert.True(failure is InvalidOperationException or ArgumentException, failure?.GetType().Name);
    }

    [Fact]
    public void The_worker_references_the_application_it_composes_and_infrastructure_only() =>
        Assert.Equal(["Tempo.Certificates.Application", "Tempo.Certificates.Infrastructure"], ArchitectureRules.ProjectReferences("Tempo.Certificates.Worker").Order(StringComparer.Ordinal));

    /// <summary>The host discovers functions only from the SDK-generated functions.metadata, never by reflection.</summary>
    [Fact]
    public void The_build_generates_metadata_for_exactly_the_two_lane_timers()
    {
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "functions.metadata")))!.AsArray();

        Assert.Equal(
            [("DeviceLane", "Tempo.Certificates.Worker.LaneFunctions.DeviceLane", "timerTrigger", "0 * * * * *"), ("DnsLane", "Tempo.Certificates.Worker.LaneFunctions.DnsLane", "timerTrigger", "*/30 * * * * *")],
            metadata.Select(function => ((string)function!["name"]!, (string)function["entryPoint"]!, (string)function["bindings"]![0]!["type"]!, (string)function["bindings"]![0]!["schedule"]!)).Order());
        Assert.All(metadata, function => Assert.Equal(("Tempo.Certificates.Worker.dll", "dotnet-isolated"), ((string)function!["scriptFile"]!, (string)function["language"]!)));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ServiceProvider Services(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorker(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider();
    }

    private sealed class Lanes(Func<string, CancellationToken, Task> run) : ILaneCycle
    {
        public Task RunAsync(string lane, CancellationToken cancellationToken) => run(lane, cancellationToken);
    }
}
