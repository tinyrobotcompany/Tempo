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
        Assert.Equal(404, await FactoryOnOperatorHost(Settings, "enroll.tempo.tinyrobotcompany.io"));
    }

    [Theory]
    [InlineData("OPERATOR_HOST")]
    [InlineData("OPERATOR_TENANT_ID")]
    [InlineData("OPERATOR_REPOSITORY_ID")]
    [InlineData("OPERATOR_REPOSITORY_OWNER_ID")]
    [InlineData("FACTORY_PRINCIPAL_ID")]
    public async Task Without_a_relay_setting_the_lanes_still_start_and_the_route_is_not_served(string name)
    {
        var settings = new Dictionary<string, string?>(Settings) { [name] = null };
        using var provider = Services(settings);

        Assert.NotNull(ActivatorUtilities.CreateInstance<LaneFunctions>(provider));
        Assert.Equal(404, await FactoryOnOperatorHost(settings, "func-tempo-worker.azurewebsites.net"));
    }

    [Theory]
    [InlineData("BACKUP_CLIENT_ID", null)]
    [InlineData("BACKUP_BLOB_ENDPOINT", null)]
    [InlineData("BACKUP_BLOB_ENDPOINT", "https://sttempo.table.core.windows.net")]
    public async Task Without_backup_storage_the_lanes_start_the_backup_fails_visibly_and_restore_is_not_served(string name, string? value)
    {
        using var provider = Services(new Dictionary<string, string?>(Settings) { [name] = value });

        Assert.NotNull(ActivatorUtilities.CreateInstance<LaneFunctions>(provider));
        Assert.Equal((null, 0), await provider.GetRequiredService<RegistryBackupJob>().ExportAsync(Token));
        Assert.Equal(name == "BACKUP_CLIENT_ID" ? "00000000-0000-0000-0000-000000000005" : "", provider.GetRequiredService<RegistryRestoreStep>().PrincipalId);
    }

    private static async Task<int> FactoryOnOperatorHost(Dictionary<string, string?> settings, string host)
    {
        using var provider = Services(settings);
        var functions = ActivatorUtilities.CreateInstance<OperatorFunctions>(provider);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);
        context.Response.Body = new MemoryStream();

        var result = await functions.Factory(context.Request);
        await result.ExecuteResultAsync(new Microsoft.AspNetCore.Mvc.ActionContext { HttpContext = context });

        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Equal("""{"detail":"Not Found"}""", System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        return context.Response.StatusCode;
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
    public void The_build_generates_metadata_for_exactly_the_lane_timers_and_operator_routes()
    {
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "functions.metadata")))!.AsArray();

        Assert.Equal(
            [
                ("DeviceLane", "Tempo.Certificates.Worker.LaneFunctions.DeviceLane", "timerTrigger", "0 * * * * *"),
                ("DnsLane", "Tempo.Certificates.Worker.LaneFunctions.DnsLane", "timerTrigger", "*/30 * * * * *"),
                ("OperatorCaAccount", "Tempo.Certificates.Worker.OperatorFunctions.CaAccount", "httpTrigger", "operator/v1/ca-account"),
                ("OperatorFactory", "Tempo.Certificates.Worker.OperatorFunctions.Factory", "httpTrigger", "operator/v1/factory"),
                ("OperatorRegistryRestore", "Tempo.Certificates.Worker.OperatorFunctions.RegistryRestore", "httpTrigger", "operator/v1/registry-restore"),
                ("RegistryBackup", "Tempo.Certificates.Worker.BackupFunctions.RegistryBackup", "timerTrigger", "0 17 3 * * *"),
            ],
            metadata.Select(function => ((string)function!["name"]!, (string)function["entryPoint"]!, (string)function["bindings"]![0]!["type"]!, (string)(function["bindings"]![0]!["schedule"] ?? function["bindings"]![0]!["route"])!)).Order());
        Assert.All(metadata, function => Assert.Equal(("Tempo.Certificates.Worker.dll", "dotnet-isolated"), ((string)function!["scriptFile"]!, (string)function["language"]!)));
        // Every method reaches the relay, which answers non-POST itself with an audited 405.
        Assert.All(
            metadata.Where(function => (string)function!["bindings"]![0]!["type"]! == "httpTrigger"),
            function => Assert.Equal(["get", "post", "put", "patch", "delete", "head", "options"], function!["bindings"]![0]!["methods"]!.AsArray().Select(method => (string)method!)));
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

    // A run starts jobs only within JobProcessor.StartBudget, but one issuance can take well over
    // ten minutes once every ACME poll, HTTP call (15 s) and Table retry hits its limit. The
    // worker's functionTimeout must leave that whole case room (C4 review, 2026-12-18).
    [Fact]
    public void The_function_timeout_covers_the_start_budget_and_a_worst_case_job()
    {
        using var host = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "host.json")));
        var timeout = TimeSpan.Parse(host.RootElement.GetProperty("functionTimeout").GetString()!, System.Globalization.CultureInfo.InvariantCulture);

        Assert.True(timeout >= JobProcessor.StartBudget + TimeSpan.FromMinutes(25), $"functionTimeout {timeout} is too short");
    }
}
