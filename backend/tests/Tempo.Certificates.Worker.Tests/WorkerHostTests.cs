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
        ["OPERATOR_HOST"] = "func-tempo-worker.azurewebsites.net",
        ["OPERATOR_TENANT_ID"] = "00000000-0000-0000-0000-000000000002",
        ["OPERATOR_REPOSITORY_ID"] = "1001",
        ["OPERATOR_REPOSITORY_OWNER_ID"] = "2002",
        ["FACTORY_PRINCIPAL_ID"] = "00000000-0000-0000-0000-000000000003",
        ["BOOTSTRAP_PRINCIPAL_ID"] = "00000000-0000-0000-0000-000000000004",
        ["RESTORE_PRINCIPAL_ID"] = "00000000-0000-0000-0000-000000000005",
        ["BACKUP_CLIENT_ID"] = "00000000-0000-0000-0000-000000000006",
        ["BACKUP_BLOB_ENDPOINT"] = "https://sttempo.blob.core.windows.net",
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
    public void The_registry_backup_runs_daily_at_03_17_utc_like_the_python_job() =>
        Assert.Equal("0 17 3 * * *", typeof(BackupFunctions).GetMethod(nameof(BackupFunctions.RegistryBackup))!.GetParameters()[0].GetCustomAttribute<TimerTriggerAttribute>()!.Schedule);

    [Fact]
    public void The_app_exposes_exactly_the_lane_timers_and_the_operator_routes()
    {
        var functions = typeof(LaneFunctions).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .Select(method => method.GetCustomAttribute<FunctionAttribute>()?.Name)
            .OfType<string>()
            .Order(StringComparer.Ordinal);

        Assert.Equal(["DeviceLane", "DnsLane", "OperatorCaAccount", "OperatorFactory", "OperatorRegistryRestore", "RegistryBackup"], functions);
    }

    [Fact]
    public async Task The_factory_route_answers_through_the_relay_with_no_store()
    {
        using var provider = Services(Settings);
        var functions = ActivatorUtilities.CreateInstance<OperatorFunctions>(provider);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString("enroll.tempo.tinyrobotcompany.io");
        context.Response.Body = new MemoryStream();

        var result = await functions.Factory(context.Request);
        await result.ExecuteResultAsync(new Microsoft.AspNetCore.Mvc.ActionContext { HttpContext = context });

        Assert.Equal(404, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Equal("""{"detail":"Not Found"}""", System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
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
    public void The_program_builds_the_isolated_worker_pipeline_with_the_lane_timers_and_operator_routes()
    {
        using var host = WorkerHost.Build([.. Settings.Select(setting => "--" + setting.Key + "=" + setting.Value)]);

        Assert.NotNull(host.Services.GetRequiredService<IFunctionActivator>());
        Assert.NotNull(host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WorkerOptions>>().Value);
        Assert.NotNull(ActivatorUtilities.CreateInstance<LaneFunctions>(host.Services));
        Assert.NotNull(ActivatorUtilities.CreateInstance<OperatorFunctions>(host.Services));
        Assert.NotNull(ActivatorUtilities.CreateInstance<BackupFunctions>(host.Services));
    }

    [Theory]
    [InlineData("TABLE_ENDPOINT", "https://sttempo.blob.core.windows.net")]
    [InlineData("KEY_VAULT_URL", "http://kv-tempo.vault.azure.net/")]
    [InlineData("AZURE_CLIENT_ID", null)]
    [InlineData("DNS_DOMAIN", null)]
    [InlineData("DEVICE_SUFFIX", "tempo.example.com")]
    [InlineData("ACME_ENVIRONMENT", "test")]
    [InlineData("FLEET_ISSUANCE_LIMIT", "46")]
    [InlineData("OPERATOR_HOST", null)]
    [InlineData("OPERATOR_TENANT_ID", null)]
    [InlineData("OPERATOR_REPOSITORY_ID", null)]
    [InlineData("OPERATOR_REPOSITORY_OWNER_ID", null)]
    [InlineData("FACTORY_PRINCIPAL_ID", null)]
    [InlineData("BOOTSTRAP_PRINCIPAL_ID", null)]
    [InlineData("RESTORE_PRINCIPAL_ID", null)]
    [InlineData("BACKUP_CLIENT_ID", null)]
    [InlineData("BACKUP_BLOB_ENDPOINT", null)]
    [InlineData("BACKUP_BLOB_ENDPOINT", "https://sttempo.table.core.windows.net")]
    [InlineData("FLEET_ISSUANCE_LIMIT", "forty")]
    public void Missing_or_unsafe_settings_fail_at_start_up(string name, string? value)
    {
        var settings = new Dictionary<string, string?>(Settings) { [name] = value };

        var failure = Record.Exception(() => Services(settings));

        Assert.True(failure is InvalidOperationException or ArgumentException, failure?.GetType().Name);
    }

    [Fact]
    public void The_worker_references_only_infrastructure() =>
        Assert.Equal(["Tempo.Certificates.Infrastructure"], ArchitectureRules.ProjectReferences("Tempo.Certificates.Worker"));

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
