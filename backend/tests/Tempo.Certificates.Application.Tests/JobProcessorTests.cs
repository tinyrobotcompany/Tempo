using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

public sealed class JobProcessorTests : IDisposable
{
    private const long Now = TestDevice.Now;
    private const long Week = 604800;

    private readonly TestDevice device = new();
    private readonly MemoryDeviceStore store = new();
    private readonly TestClock clock = new();
    private readonly RecordingLogger logger = new();
    private readonly RecordingDns dns = new();

    public JobProcessorTests() => store.Register(device);

    public void Dispose() => device.Dispose();

    [Fact]
    [Trait("python", "test_service.py::test_worker_recovers_crashed_challenge_and_commits_result")]
    public async Task A_crashed_challenge_is_cleaned_and_the_result_committed()
    {
        SeedCertificateJob(row => row.Challenge = TestDevice.OrphanChallenge);

        await Process(ScriptedIssuer.Issuing());

        var row = Device();
        Assert.Equal(("ready", "chain", Now + 10000, Now + 20000), (row.State, row.Certificate, row.RenewAfter, row.ExpiresAt));
        Assert.Equal(("", "", "", "", Now + 60), (row.Challenge, row.Csr, row.Lease, row.Error, row.RetryAfter));
        Assert.Equal("job-1", row.CompletedJob);
        Assert.Equal([TestDevice.OrphanChallenge, TestDevice.CurrentChallenge], dns.Removed.Select(removed => removed.Value));
        Assert.Equal([(LogLevel.Information, "device_job_succeeded operation=certificate")], logger.Lines);
    }

    [Theory]
    [InlineData("timeout", "TimeoutException")]
    [InlineData("value", "ArgumentException")]
    [InlineData("rejected", "RejectedRequestException")]
    [InlineData("http-timeout", "TaskCanceledException<-TimeoutException")]
    [InlineData("known-code", "InvalidOperationException:dns_provider_error")]
    [InlineData("foreign-code", "InvalidOperationException")]
    [InlineData("ca-type", "AcmeProblemException")]
    [InlineData("missing", "SecretNotFoundException")]
    [Trait("python", "test_service.py::test_failed_worker_retains_existing_certificate_and_schedules_retry")]
    public async Task A_failed_attempt_keeps_the_existing_certificate_and_schedules_a_retry(string failure, string type)
    {
        SeedCertificateJob(row => row.Certificate = "still valid");
        Exception error = failure switch
        {
            "timeout" => new TimeoutException("secret"),
            "value" => new ArgumentException("secret"),
            // HttpClient and the Azure SDK report their own timeouts as cancellation
            // while the run itself is not cancelled (local review of C4, 2026-12-18).
            "http-timeout" => new TaskCanceledException("secret", new TimeoutException()),
            // Only one of the service's known codes is shown; any other message, even one
            // shaped like a code, may be data such as a token (local review).
            "known-code" => new InvalidOperationException("dns_provider_error"),
            "foreign-code" => new InvalidOperationException("tok_live_ab12cd"),
            "ca-type" => new AcmeProblemException("acct_9f3a2b_c1"),
            "missing" => new SecretNotFoundException("private_name"),
            _ => new RejectedRequestException("secret"),
        };

        await Process(new ScriptedIssuer(_ => throw error));

        var row = Device();
        Assert.Equal(("pending", "still valid", "certificate_or_dns_unavailable", ""), (row.State, row.Certificate, row.Error, row.Lease));
        Assert.Equal(Now + 600, row.NextAttempt);
        Assert.Equal(Now + 600, row.RetryAfter);
        // The type chain names the cause; the message, which may hold private material, never appears.
        Assert.Equal([(LogLevel.Warning, "device_job_failed error=" + type)], logger.Lines);
    }

    [Fact]
    public async Task The_fourth_failed_attempt_stops_the_job_with_the_longest_backoff()
    {
        SeedCertificateJob(row => row.Attempts = 3);

        await Process(new ScriptedIssuer(_ => throw new TimeoutException()));

        var row = Device();
        Assert.Equal(("error", 4L, Now + 4800), (row.State, row.Attempts, row.NextAttempt));
    }

    [Fact]
    public async Task A_job_past_its_attempt_limit_stops_without_provider_work()
    {
        SeedCertificateJob(row => row.Attempts = 4);
        var issuer = ScriptedIssuer.Unreachable();

        await Process(issuer);

        var row = Device();
        Assert.Equal(("error", "retry_limit_reached", Now + 86400), (row.State, row.Error, row.RetryAfter));
        Assert.Equal(0, issuer.Orders);
    }

    [Fact]
    [Trait("python", "test_service.py::test_revocation_during_issuance_prevents_publication")]
    public async Task Revocation_during_issuance_prevents_publication()
    {
        SeedCertificateJob();

        await Process(new ScriptedIssuer(_ =>
        {
            store.Register(device, enabled: false);
            return Task.FromResult(new IssuedCertificate("chain", Now, Now));
        }));

        Assert.Null(Device().Certificate);
        Assert.Equal([(LogLevel.Warning, "device_job_lease_lost")], logger.Lines);
    }

    [Theory]
    [InlineData("invalid csr")]
    [InlineData("missing csr")]
    [InlineData("public address")]
    [InlineData("public published address")]
    [InlineData("public unconfirmed address")]
    [InlineData("unknown operation")]
    [InlineData("empty job id")]
    [Trait("python", "test_service.py::test_invalid_persisted_job_is_terminal_before_provider_or_quota")]
    public async Task An_invalid_persisted_job_stops_before_provider_work_or_quota(string corruption)
    {
        SeedCertificateJob(row =>
        {
            row.Certificate = "still valid";
            switch (corruption)
            {
                case "invalid csr": row.Csr = "invalid secret CSR"; break;
                case "missing csr": row.Csr = null; break;
                case "public address": (row.Operation, row.DesiredAddress) = ("address", "8.8.8.8"); break;
                case "public published address": (row.Operation, row.DesiredAddress, row.Address) = ("address", "192.168.1.34", "8.8.8.8"); break;
                case "public unconfirmed address": (row.Operation, row.DesiredAddress, row.PublishedAddresses) = ("address", "192.168.1.34", "192.168.1.33 8.8.8.8"); break;
                case "unknown operation": row.Operation = "unknown"; break;
                default: row.JobId = ""; break;
            }
        });
        var issuer = ScriptedIssuer.Unreachable();

        await Process(issuer);

        var row = Device();
        Assert.Equal(("error", "invalid_job", "", 1L), (row.State, row.Error, row.Lease, row.Attempts));
        Assert.Equal(Now + 86400, row.RetryAfter);
        Assert.Null(row.IssueCount);
        Assert.Equal("still valid", row.Certificate);
        Assert.Empty(dns.Addresses);
        Assert.Equal(0, issuer.Orders);
        Assert.Equal([(LogLevel.Warning, "device_job_invalid")], logger.Lines);
    }

    [Fact]
    [Trait("python", "test_service.py::test_completed_certificate_job_with_cleared_csr_does_not_reissue")]
    public async Task A_completed_job_with_a_cleared_csr_is_not_reissued()
    {
        SeedCertificateJob(row =>
        {
            row.CompletedJob = row.JobId;
            row.Csr = "";
            row.Certificate = "issued";
            row.Challenge = TestDevice.OrphanChallenge;
        });
        var issuer = ScriptedIssuer.Unreachable();

        await Process(issuer);

        var row = Device();
        Assert.Equal(("ready", "issued", ""), (row.State, row.Certificate, row.Challenge));
        Assert.Single(dns.Removed);
        Assert.Null(row.IssueHistory);
        Assert.Equal(0, issuer.Orders);
    }

    [Fact]
    public async Task Each_checkpoint_renews_the_lease_so_a_long_order_is_still_saved()
    {
        SeedCertificateJob();
        var minutes14 = 14 * 60;

        await Process(new ScriptedIssuer(async progress =>
        {
            clock.Now += minutes14;
            await progress.RecordChallengeAsync(TestDevice.CurrentChallenge, CancellationToken.None);
            clock.Now += minutes14;
            await progress.ChargeAsync(CancellationToken.None);
            clock.Now += minutes14;
            return new IssuedCertificate("chain", Now + 10000, Now + 20000);
        }));

        var row = Device();
        Assert.Equal(("ready", "chain", "job-1"), (row.State, row.Certificate, row.CompletedJob));
    }

    // The worker's functionTimeout (30 minutes) is longer than LeaseSeconds (15): safe because each
    // checkpoint renews the lease, so another run during a long job never sees it due (Codex, #111).
    [Fact]
    public async Task A_run_overlapping_a_long_job_never_takes_it()
    {
        SeedCertificateJob();
        var overlapping = ScriptedIssuer.Unreachable();

        await Process(new ScriptedIssuer(async progress =>
        {
            for (var step = 0; step < 3; step++)
            {
                clock.Now += 10 * 60;
                await progress.RecordChallengeAsync(TestDevice.CurrentChallenge, CancellationToken.None);
                clock.Now += 4 * 60;
                await Processor(overlapping).RunJobsAsync(DeviceLane.Device, clock.GetTimestamp(), CancellationToken.None);
            }

            await progress.ChargeAsync(CancellationToken.None);
            return new IssuedCertificate("chain", Now + 10000, Now + 20000);
        }));

        Assert.Equal(0, overlapping.Orders);
        Assert.Equal(("ready", "chain", 1L), (Device().State, Device().Certificate, Device().Attempts));
    }

    [Fact]
    public async Task An_expired_lease_stops_the_order_before_any_budget_is_charged()
    {
        SeedCertificateJob();

        await Process(new ScriptedIssuer(async progress =>
        {
            clock.Now += JobProcessor.LeaseSeconds;
            await progress.ChargeAsync(CancellationToken.None);
            throw new InvalidOperationException("finalized without a lease");
        }));

        Assert.Equal("", store.Fleet.History);
        Assert.Null(Device().IssueHistory);
        Assert.Equal([(LogLevel.Warning, "device_job_lease_lost")], logger.Lines);
    }

    [Fact]
    public async Task A_malformed_recorded_challenge_makes_the_job_invalid_without_any_dns_change()
    {
        SeedCertificateJob(row => row.Challenge = "not a dns-01 value");

        await Process(ScriptedIssuer.Unreachable());

        Assert.Equal(("error", "invalid_job"), (Device().State, Device().Error));
        Assert.Empty(dns.Removed);
    }

    [Fact]
    public async Task Retries_wait_600_seconds_then_double_as_in_python()
    {
        SeedCertificateJob(row => row.Attempts = 1);

        await Process(new ScriptedIssuer(_ => throw new TimeoutException()));

        Assert.Equal(Now + 1200, Device().NextAttempt);
    }

    [Fact]
    public async Task An_address_job_replaces_the_published_record_and_never_contacts_the_ca()
    {
        SeedAddressJob(row => row.Address = "192.168.1.33");
        var issuer = ScriptedIssuer.Unreachable();

        await Process(issuer, DeviceLane.Dns);

        var row = store.Row(device.Id, DeviceLane.Dns)!;
        Assert.Equal(("ready", "192.168.1.34", "", Now + 60), (row.State, row.Address, row.PublishedAddresses, row.RetryAfter));
        Assert.Equal([(device.Hostname, "192.168.1.34", "192.168.1.33")], dns.Addresses);
        Assert.Null(row.Csr);
        Assert.Equal(0, issuer.Orders);
        Assert.Equal([(LogLevel.Information, "device_job_succeeded operation=address")], logger.Lines);
    }

    [Fact]
    public async Task Every_address_an_unfinished_job_may_have_published_is_deleted_by_the_next_one()
    {
        // Attempt 1 may have published .34 before failing; the device then moves to .35.
        SeedAddressJob(row => row.Address = "192.168.1.33");
        dns.Failure = new InvalidOperationException("dns_provider_error");
        await Process(ScriptedIssuer.Unreachable(), DeviceLane.Dns);
        Assert.Equal("192.168.1.33 192.168.1.34", store.Row(device.Id, DeviceLane.Dns)!.PublishedAddresses);

        dns.Failure = null;
        SeedAddressJob(row => row.DesiredAddress = "192.168.1.35");
        await Process(ScriptedIssuer.Unreachable(), DeviceLane.Dns);

        var row = store.Row(device.Id, DeviceLane.Dns)!;
        Assert.Equal((device.Hostname, "192.168.1.35", "192.168.1.33 192.168.1.34"), dns.Addresses[^1]);
        Assert.Equal(("ready", "192.168.1.35", ""), (row.State, row.Address, row.PublishedAddresses));
    }

    [Fact]
    public async Task A_job_another_worker_took_first_is_left_alone()
    {
        SeedCertificateJob();
        var candidate = await Candidate();
        store.Update(device.Id, DeviceLane.Device, row => row.Lease = "other");
        var issuer = ScriptedIssuer.Unreachable();

        await Processor(issuer).ProcessAsync(candidate, TestContext.Current.CancellationToken);

        Assert.Equal(("other", 0L), (Device().Lease, Device().Attempts));
        Assert.Empty(logger.Lines);
    }

    [Fact]
    public async Task A_lane_run_processes_only_that_lanes_due_jobs()
    {
        SeedCertificateJob();
        SeedAddressJob();
        var issuer = ScriptedIssuer.Unreachable();

        await Processor(issuer).RunJobsAsync(DeviceLane.Dns, clock.GetTimestamp(), TestContext.Current.CancellationToken);

        Assert.Equal("ready", store.Row(device.Id, DeviceLane.Dns)!.State);
        Assert.Equal("pending", Device().State);
    }

    [Fact]
    public async Task A_cancelled_run_leaves_the_job_leased_and_logs_nothing()
    {
        SeedCertificateJob();
        using var cancelled = new CancellationTokenSource();
        var issuer = new ScriptedIssuer(_ =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Processor(issuer).ProcessAsync(await Candidate(), cancelled.Token));

        Assert.Equal("running", Device().State);
        Assert.Empty(logger.Lines);
    }

    // A run stops starting new jobs once its budget is spent, so a backlog cannot push it
    // past the function timeout; the rest wait for the next run.
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task A_run_starts_no_new_job_once_its_time_budget_is_spent(bool slow, int orders)
    {
        using var other = new TestDevice();
        store.Register(other);
        SeedCertificateJob();
        store.Update(other.Id, DeviceLane.Device, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "certificate", 0, Now);
            (row.JobId, row.Error, row.Csr) = ("job-3", "", TestDevice.Csr(other.Hostname));
        });
        var issuer = new ScriptedIssuer(async progress =>
        {
            if (slow)
            {
                clock.Advance(JobProcessor.StartBudget);
            }

            await progress.RecordChallengeAsync(TestDevice.CurrentChallenge, CancellationToken.None);
            await progress.ChargeAsync(CancellationToken.None);
            return new IssuedCertificate("chain", Now + 10000, Now + 20000);
        });

        await Processor(issuer).RunJobsAsync(DeviceLane.Device, clock.GetTimestamp(), TestContext.Current.CancellationToken);

        Assert.Equal(orders, issuer.Orders);
        var waiting = new[] { Device(), store.Row(other.Id, DeviceLane.Device)! }.Where(row => row.State == "pending").ToList();
        Assert.Equal(2 - orders, waiting.Count);
        Assert.All(waiting, row => Assert.Equal(0, row.Attempts));
    }

    [Fact]
    public async Task The_fifth_issuance_within_seven_days_is_refused()
    {
        long[] recent = [Now - (6 * 86400), Now - (5 * 86400), Now - 86400, Now - 3600];
        SeedCertificateJob(row => row.IssueHistory = string.Join(' ', recent));
        var issuer = ScriptedIssuer.Issuing();

        await Process(issuer);

        var row = Device();
        Assert.Equal(("error", "issuance_quota", recent[0] + Week), (row.State, row.Error, row.RetryAfter));
        Assert.Equal(0, issuer.Orders);
        Assert.Equal([(LogLevel.Warning, "issuance_budget_reached scope=device")], logger.Lines);
    }

    [Fact]
    public async Task The_seven_day_window_slides()
    {
        SeedCertificateJob(row => row.IssueHistory = $"{Now - Week} {Now - 86400} {Now - 7200} {Now - 3600}");

        await Process(ScriptedIssuer.Issuing());

        var row = Device();
        Assert.Equal("ready", row.State);
        Assert.Equal($"{Now - 86400} {Now - 7200} {Now - 3600} {Now}", row.IssueHistory);
        Assert.Equal((Now, 1L), (row.IssueWindow, row.IssueCount));
        Assert.Equal(Now.ToString(System.Globalization.CultureInfo.InvariantCulture), store.Fleet.History);
    }

    [Fact]
    public async Task A_crash_after_the_charge_still_counts()
    {
        SeedCertificateJob();

        await Process(new ScriptedIssuer(async progress =>
        {
            await progress.ChargeAsync(CancellationToken.None);
            throw new TimeoutException("finalize lost");
        }));

        var row = Device();
        Assert.Equal(("pending", $"{Now}", 1L), (row.State, row.IssueHistory, row.IssueCount));
    }

    [Fact]
    public async Task A_failed_order_before_finalize_does_not_count()
    {
        SeedCertificateJob();

        await Process(new ScriptedIssuer(_ => throw new TimeoutException("dns_propagation_timeout")));

        Assert.Null(Device().IssueHistory);
        Assert.Null(Device().IssueCount);
        Assert.Equal("", store.Fleet.History);
    }

    [Fact]
    public async Task A_spent_fleet_budget_refuses_the_order_up_front()
    {
        SeedCertificateJob();
        store.Fleet = new FleetIssuance($"{Now - 3600} {Now - 7200}", null);
        var issuer = ScriptedIssuer.Issuing();

        await Process(issuer, fleetLimit: 2);

        Assert.Equal(("error", "issuance_quota", Now - 7200 + Week), (Device().State, Device().Error, Device().RetryAfter));
        Assert.Equal(0, issuer.Orders);
        Assert.Equal([(LogLevel.Warning, "issuance_budget_reached scope=fleet")], logger.Lines);
    }

    [Fact]
    public async Task A_fleet_budget_spent_during_the_order_stops_it_before_finalize()
    {
        SeedCertificateJob(row => row.Certificate = "still valid");
        store.Fleet = new FleetIssuance($"{Now - 3600}", null);

        await Process(
            new ScriptedIssuer(async progress =>
            {
                store.Fleet = store.Fleet with { History = $"{Now - 3600} {Now - 60}" };
                await progress.ChargeAsync(CancellationToken.None);
                throw new InvalidOperationException("finalized despite the refusal");
            }),
            fleetLimit: 2);

        var row = Device();
        Assert.Equal(("error", "issuance_quota", Now - 3600 + Week, "still valid"), (row.State, row.Error, row.RetryAfter, row.Certificate));
        Assert.Null(row.IssueHistory);
        Assert.Equal([(LogLevel.Warning, "issuance_budget_reached scope=fleet")], logger.Lines);
    }

    [Fact]
    public async Task Fleet_charges_retry_on_etag_contention()
    {
        SeedCertificateJob();
        store.FleetContention = 2;

        await Process(ScriptedIssuer.Issuing());

        Assert.Equal("ready", Device().State);
        Assert.Equal($"{Now}", store.Fleet.History);
    }

    [Fact]
    public async Task Endless_fleet_contention_fails_the_attempt_for_a_retry()
    {
        SeedCertificateJob();
        store.FleetContention = 100;

        await Process(ScriptedIssuer.Issuing());

        Assert.Equal(("pending", "certificate_or_dns_unavailable"), (Device().State, Device().Error));
        Assert.Null(Device().IssueHistory);
    }

    [Fact]
    public async Task A_python_shaped_row_keeps_its_daily_limit()
    {
        SeedCertificateJob(row => (row.IssueWindow, row.IssueCount) = (Now - 3600, 4));
        var issuer = ScriptedIssuer.Issuing();

        await Process(issuer);

        Assert.Equal(("error", "issuance_quota", Now - 3600 + 86400), (Device().State, Device().Error, Device().RetryAfter));
        Assert.Equal(0, issuer.Orders);
    }

    [Fact]
    public async Task The_daily_count_continues_within_its_window()
    {
        SeedCertificateJob(row => (row.IssueWindow, row.IssueCount) = (Now - 3600, 2));

        await Process(ScriptedIssuer.Issuing());

        Assert.Equal((Now - 3600, 3L), (Device().IssueWindow, Device().IssueCount));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(46)]
    public void The_fleet_limit_is_between_one_and_forty_five(int limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new IssuanceBudget(store, limit));

    private void SeedCertificateJob(Action<DeviceRow>? change = null) =>
        store.Update(device.Id, DeviceLane.Device, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "certificate", 0, Now);
            (row.JobId, row.Error, row.Csr) = ("job-1", "", TestDevice.Csr(device.Hostname));
            change?.Invoke(row);
        });

    private void SeedAddressJob(Action<DeviceRow>? change = null) =>
        store.Update(device.Id, DeviceLane.Dns, row =>
        {
            (row.State, row.Operation, row.Attempts, row.NextAttempt) = ("pending", "address", 0, Now);
            (row.JobId, row.Error, row.DesiredAddress) = ("job-2", "", "192.168.1.34");
            change?.Invoke(row);
        });

    private DeviceRow Device() => store.Row(device.Id, DeviceLane.Device)!;

    private async Task<DeviceRow> Candidate(string lane = DeviceLane.Device) =>
        (await store.GetAsync(device.Id, lane, TestContext.Current.CancellationToken))!;

    private JobProcessor Processor(ICertificateIssuer issuer, int fleetLimit = 40) =>
        new(store, issuer, dns, new IssuanceBudget(store, fleetLimit), clock, logger);

    private async Task Process(ICertificateIssuer issuer, string lane = DeviceLane.Device, int fleetLimit = 40) =>
        await Processor(issuer, fleetLimit).ProcessAsync(await Candidate(lane), TestContext.Current.CancellationToken);
}
