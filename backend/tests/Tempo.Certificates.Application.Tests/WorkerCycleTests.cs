using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application.Tests;

public sealed class WorkerCycleTests : IDisposable
{
    private const long Now = TestDevice.Now;
    private const string Credentials = """{"key":"k","secret":"s"}""";

    private readonly TestDevice device = new();
    private readonly MemoryDeviceStore store = new();
    private readonly TestClock clock = new();
    private readonly RecordingLogger logger = new();
    private readonly MemorySecretSource vault = new();
    private readonly RecordingDnsFactory dnsFactory = new();
    private readonly RecordingAcmeFactory acmeFactory = new(ScriptedIssuer.Issuing());
    private readonly WorkerCycle cycle;

    public WorkerCycleTests()
    {
        store.Register(device);
        vault.Values["spaceship-credentials"] = Credentials;
        cycle = new WorkerCycle(
            store,
            new SecretCache(vault, clock),
            dnsFactory,
            acmeFactory,
            new IssuanceBudget(store),
            new ExpiryReporter(store, clock, logger),
            "staging",
            clock,
            logger);
    }

    public void Dispose() => device.Dispose();

    [Fact]
    [Trait("python", "test_adapters.py::test_worker_cleanup_precedes_candidate_failure")]
    public async Task The_nonce_sweep_runs_before_a_failing_job_enumeration()
    {
        store.CandidatesFailure = new InvalidOperationException("enumeration unavailable");

        await Run(DeviceLane.Dns);

        Assert.Equal(["sweep", "candidates"], store.Calls);
        Assert.Equal([(LogLevel.Warning, "worker_cycle_failed lane=dns")], logger.Lines);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_worker_cleanup_failure_does_not_skip_jobs")]
    public async Task A_failed_sweep_is_logged_and_jobs_still_run()
    {
        store.SweepFailure = new InvalidOperationException("cleanup unavailable");

        await Run(DeviceLane.Dns);

        Assert.Equal([(Now, (string?)null, 1000)], store.Sweeps);
        Assert.Contains("candidates", store.Calls);
        Assert.Equal([(LogLevel.Warning, "nonce_cleanup_failed admission=worker")], logger.Lines);
    }

    // HttpClient and the Azure SDK report their own timeouts as cancellation while the run
    // itself is not cancelled; those are failures and must reach the alerts (C4 review).
    [Theory]
    [InlineData("vault", "worker_cycle_failed lane=dns")]
    [InlineData("enumeration", "worker_cycle_failed lane=dns")]
    [InlineData("sweep", "nonce_cleanup_failed admission=worker")]
    public async Task A_provider_timeout_is_logged_like_any_other_failure(string where, string line)
    {
        var timeout = new TaskCanceledException("timed out", new TimeoutException());
        switch (where)
        {
            case "vault": vault.Failure = timeout; break;
            case "enumeration": store.CandidatesFailure = timeout; break;
            default: store.SweepFailure = timeout; break;
        }

        await Run(DeviceLane.Dns);

        Assert.Contains((LogLevel.Warning, line), logger.Lines);
    }

    [Fact]
    public async Task A_cancelled_cycle_is_not_reported_as_a_failure()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        store.CandidatesFailure = new OperationCanceledException(cancelled.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.RunAsync(DeviceLane.Dns, cancelled.Token));

        Assert.DoesNotContain((LogLevel.Warning, "worker_cycle_failed lane=dns"), logger.Lines);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_worker_cleans_nonces_even_when_vault_is_unavailable")]
    public async Task Nonces_are_swept_even_when_the_vault_is_unavailable()
    {
        vault.Failure = new InvalidOperationException("vault unavailable");

        await Run(DeviceLane.Dns);

        Assert.Equal(["sweep"], store.Calls);
        Assert.Equal([(LogLevel.Warning, "worker_cycle_failed lane=dns")], logger.Lines);
    }

    [Fact]
    [Trait("python", "test_secret_cache.py::test_worker_cycles_reuse_dns_secret_and_refresh_after_auth_failure")]
    public async Task Cycles_reuse_the_dns_secret_and_reread_it_after_an_authentication_failure()
    {
        for (var run = 0; run < 10; run++)
        {
            await Run(DeviceLane.Dns);
        }

        Assert.Equal(["spaceship-credentials"], vault.Reads);
        Assert.All(dnsFactory.Created, credentials => Assert.Equal(new DnsCredentials("k", "s"), credentials));

        dnsFactory.AuthenticationFailed!();
        await Run(DeviceLane.Dns);

        Assert.Equal(2, vault.Reads.Count);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_dns_worker_does_not_contact_ca_or_require_acme_secrets")]
    public async Task The_dns_lane_never_contacts_the_ca_or_reads_acme_secrets()
    {
        store.Update(device.Id, DeviceLane.Dns, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "address", 0, Now);
            (row.JobId, row.DesiredAddress) = ("job", "192.168.1.34");
        });

        await Run(DeviceLane.Dns);

        var row = store.Row(device.Id, DeviceLane.Dns)!;
        Assert.Equal(("ready", "192.168.1.34"), (row.State, row.Address));
        Assert.Equal(["spaceship-credentials"], vault.Reads);
        Assert.Empty(acmeFactory.Accounts);
        Assert.Single(dnsFactory.Dns.Addresses);
        Assert.DoesNotContain("count", store.Calls);
    }

    [Fact]
    public async Task The_device_lane_checks_expiry_and_issues_with_the_cas_account()
    {
        vault.Values["acme-account-key"] = "account key";
        vault.Values["acme-account-uri-staging"] = "https://acme-staging-v02.api.letsencrypt.org/acme/acct/7";
        vault.Values["acme-staging-roots"] = "staging roots";
        store.Update(device.Id, DeviceLane.Device, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "certificate", 0, Now);
            (row.JobId, row.Csr) = ("job", TestDevice.Csr(device.Hostname));
        });

        await Run(DeviceLane.Device);

        Assert.Equal(["sweep", "count", "candidates"], store.Calls);
        Assert.Equal(("ready", "chain"), (store.Row(device.Id, DeviceLane.Device)!.State, store.Row(device.Id, DeviceLane.Device)!.Certificate));
        Assert.Equal(
            [new AcmeAccount("staging", "account key", "https://acme-staging-v02.api.letsencrypt.org/acme/acct/7", "staging roots")],
            acmeFactory.Accounts);
    }

    // The start budget covers the whole invocation, so slow pre-work (sweep, expiry check,
    // secret reads) cannot push a job's start late into the function timeout (C4 review).
    [Fact]
    public async Task Time_spent_before_the_jobs_counts_against_the_start_budget()
    {
        vault.Values["acme-account-key"] = "account key";
        vault.Values["acme-account-uri-staging"] = "https://acme-staging-v02.api.letsencrypt.org/acme/acct/7";
        vault.Values["acme-staging-roots"] = "staging roots";
        store.Update(device.Id, DeviceLane.Device, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "certificate", 0, Now);
            (row.JobId, row.Csr) = ("job", TestDevice.Csr(device.Hostname));
        });
        store.OnSweep = () => clock.Advance(JobProcessor.StartBudget);

        await Run(DeviceLane.Device);

        Assert.Equal(("pending", 0), (store.Row(device.Id, DeviceLane.Device)!.State, store.Row(device.Id, DeviceLane.Device)!.Attempts));
        Assert.Empty(acmeFactory.Accounts);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"key":"k"}""")]
    [InlineData("""{"key":"","secret":"s"}""")]
    [InlineData("""["k","s"]""")]
    public async Task Malformed_dns_credentials_fail_the_cycle(string credentials)
    {
        vault.Values["spaceship-credentials"] = credentials;

        await Run(DeviceLane.Dns);

        Assert.Empty(dnsFactory.Created);
        Assert.Equal([(LogLevel.Warning, "worker_cycle_failed lane=dns")], logger.Lines);
    }

    private Task Run(string lane) => cycle.RunAsync(lane, TestContext.Current.CancellationToken);
}
