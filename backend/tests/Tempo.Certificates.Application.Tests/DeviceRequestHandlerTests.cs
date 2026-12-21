using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

public sealed class DeviceRequestHandlerTests : IDisposable
{
    private readonly TestDevice device = new();
    private readonly MemoryDeviceStore store = new();
    private readonly TestClock clock = new();
    private readonly RecordingLogger logger = new();
    private readonly DeviceRequestHandler handler;

    public DeviceRequestHandlerTests()
    {
        store.Register(device);
        handler = new DeviceRequestHandler(store, TestDevice.Suffix, clock, logger);
    }

    public void Dispose() => device.Dispose();

    [Fact]
    [Trait("python", "test_service.py::test_enrollment_and_renewal_are_signed_csr_only")]
    public async Task Enrollment_schedules_a_signed_csr_and_stores_no_private_key()
    {
        var csr = TestDevice.Csr(device.Hostname);
        var (body, signature) = device.Signed("certificate", [("csr", csr)]);

        var reply = await Handle(body, signature);

        Assert.Equal(new DeviceReply(202, new JobAccepted("pending", 30)), reply);
        var row = Device();
        Assert.Equal("pending", row.State);
        Assert.Equal("certificate", row.Operation);
        Assert.Equal(csr, row.Csr);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(TestDevice.Now, row.NextAttempt);
        Assert.Equal("", row.Error);
        Assert.Equal(Nonce(body), row.JobId);
        Assert.DoesNotContain("PRIVATE KEY", row.Csr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("python", "test_service.py::test_replay_cannot_reschedule_work")]
    public async Task A_replayed_request_is_rejected()
    {
        var request = device.Signed();
        await Handle(request);
        clock.Now += 3;

        await Rejected("replayed_request", 409, request);
    }

    [Fact]
    [Trait("python", "test_service.py::test_other_device_cannot_impersonate_registered_key")]
    public async Task Another_key_cannot_sign_for_a_registered_device()
    {
        using var forger = new TestDevice();

        await Rejected("invalid_signature", 401, device.Signed(signer: forger));
        Assert.Empty(store.Nonces);
    }

    [Fact]
    [Trait("python", "test_service.py::test_revoked_identity_is_denied")]
    public async Task A_revoked_or_unknown_device_is_not_enrolled()
    {
        store.Register(device, enabled: false);
        await Rejected("device_not_enrolled", 401, device.Signed());

        using var stranger = new TestDevice();
        await Rejected("device_not_enrolled", 401, stranger.Signed());
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("*.tempo.tinyrobotcompany.io")]
    [InlineData("device-001.tempo.tinyrobotcompany.io")]
    [Trait("python", "test_service.py::test_csr_cannot_select_another_hostname")]
    public async Task A_csr_cannot_select_another_hostname(string name)
    {
        await Rejected("invalid_csr", 400, device.Signed("certificate", [("csr", TestDevice.Csr(name))]));
        Assert.Empty(store.Nonces);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("224.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData(123)]
    [Trait("python", "test_service.py::test_address_must_be_rfc1918")]
    public async Task An_address_must_be_rfc1918(object address) =>
        await Rejected("invalid_lan_address", 400, device.Signed("address", [("address", address)]));

    [Fact]
    [Trait("python", "test_service.py::test_request_bound_to_exact_bytes_and_path")]
    public async Task The_signature_covers_the_exact_bytes_and_the_path()
    {
        var (body, signature) = device.Signed();

        await Rejected("invalid_signature", 401, ([.. body, (byte)' '], signature));
        await Rejected("invalid_signature", 401, (body, device.Sign(body)));
    }

    [Fact]
    [Trait("python", "test_service.py::test_clock_skew_and_unknown_fields_rejected")]
    public async Task Clock_skew_and_unknown_fields_are_rejected()
    {
        var request = device.Signed();
        clock.Now += 301;
        await Rejected("stale_request", 401, request);

        clock.Now = TestDevice.Now;
        await Rejected("invalid_fields", 400, device.Signed(fields: [("hostname", "example.com")]));
    }

    [Fact]
    [Trait("python", "test_service.py::test_busy_request_does_not_replace_csr")]
    public async Task A_request_for_a_busy_lane_does_not_replace_the_csr()
    {
        var first = TestDevice.Csr(device.Hostname);
        await Handle(device.Signed("certificate", [("csr", first)]));
        clock.Now += 3;

        var reply = await Handle(device.Signed("certificate", [("csr", TestDevice.Csr(device.Hostname))]));

        Assert.Equal(new DeviceReply(202, new JobAccepted("pending", 30)), reply);
        Assert.Equal(first, Device().Csr);
    }

    [Fact]
    [Trait("python", "test_service.py::test_valid_certificate_returned_instead_of_early_reissuance")]
    public async Task A_valid_certificate_is_returned_instead_of_reissued_early()
    {
        await Handle(device.Signed());
        store.Update(device.Id, DeviceLane.Device, row =>
        {
            row.State = "ready";
            row.Certificate = "existing";
            row.RenewAfter = TestDevice.Now + 1000;
        });

        var reply = await Handle(device.Signed("certificate", [("csr", TestDevice.Csr(device.Hostname))]));

        Assert.Equal("existing", Assert.IsType<DeviceStatus>(reply.Body).Certificate);
        Assert.Equal("ready", Device().State);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_foreign_product_request_is_rejected")]
    public async Task A_foreign_product_field_is_rejected()
    {
        await Rejected("invalid_fields", 400, device.Signed(fields: [("product", "waveform")]));
        Assert.Empty(store.Nonces);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_existing_tempo_device_needs_no_protocol_change")]
    public async Task A_first_status_request_reports_the_idle_defaults()
    {
        var reply = await Handle(device.Signed());

        Assert.Equal(
            new DeviceReply(200, new DeviceStatus(device.Hostname, "idle", "", 0, 0, "", "idle", "", 30)),
            reply);
        Assert.Equal(TestDevice.Now, Device().LastRequest);
        Assert.Equal(1, Device().RequestCount);
    }

    [Fact]
    public async Task A_timed_out_nonce_sweep_admits_nothing_and_is_logged()
    {
        store.SweepFailure = new TaskCanceledException("timed out", new TimeoutException());

        await Assert.ThrowsAsync<TaskCanceledException>(() => Handle(device.Signed()));

        Assert.Empty(store.Nonces);
        Assert.Equal([(LogLevel.Warning, "nonce_cleanup_failed admission=denied")], logger.Lines);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_cleanup_failure_prevents_more_nonce_admission")]
    public async Task A_failed_nonce_sweep_admits_nothing_and_is_logged()
    {
        store.SweepFailure = new InvalidOperationException("storage unavailable");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Handle(device.Signed()));

        Assert.Empty(store.Nonces);
        Assert.Equal([(LogLevel.Warning, "nonce_cleanup_failed admission=denied")], logger.Lines);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_api_cleanup_is_bounded_scoped_and_independent_of_worker")]
    public async Task The_sweep_is_bounded_scoped_to_the_device_and_runs_once_per_request()
    {
        store.Contention = 2;

        await Handle(device.Signed());

        Assert.Equal([(TestDevice.Now, (string?)device.Id, 32)], store.Sweeps);
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_authentication_precedes_nonce_admission_and_status_retries_are_fresh")]
    public async Task Authentication_precedes_admission_and_a_lost_reply_needs_a_fresh_request()
    {
        using var forger = new TestDevice();
        await Rejected("invalid_signature", 401, device.Signed(signer: forger));
        Assert.Equal(0, store.AcceptCalls);
        Assert.Empty(store.Sweeps);

        store.Contention = 1;
        var request = device.Signed();
        Assert.Equal(200, (await Handle(request)).Status);
        Assert.Equal(2, store.AcceptCalls);
        Assert.Single(store.Nonces);

        await Rejected("replayed_request", 409, request);
        Assert.Equal(200, (await Handle(device.Signed())).Status);
    }

    [Fact]
    public async Task Four_lost_races_report_busy()
    {
        store.Contention = 4;

        await Rejected("busy", 409, device.Signed());
        Assert.Equal(4, store.AcceptCalls);
    }

    [Fact]
    public async Task A_registry_hostname_that_does_not_match_the_key_is_a_service_fault()
    {
        store.Register(device, hostname: "d-" + new string('0', 32) + "." + TestDevice.Suffix);

        await Rejected("device_configuration_mismatch", 503, device.Signed());
    }

    [Fact]
    public async Task Thirty_requests_a_minute_are_allowed_and_the_window_then_resets()
    {
        for (var request = 0; request < 30; request++)
        {
            await Handle(device.Signed());
        }

        await Rejected("slow_down", 429, device.Signed());

        clock.Now += 60;
        await Handle(device.Signed(issuedAt: clock.Now));
        Assert.Equal(clock.Now, Device().RequestWindow);
        Assert.Equal(1, Device().RequestCount);
    }

    [Fact]
    public async Task A_new_job_waits_for_the_previous_jobs_retry_after()
    {
        await Handle(device.Signed());
        store.Update(device.Id, DeviceLane.Device, row => row.RetryAfter = TestDevice.Now + 10);

        await Rejected("retry_later", 429, device.Signed("certificate", [("csr", TestDevice.Csr(device.Hostname))]));
    }

    [Fact]
    public async Task An_address_change_is_a_dns_lane_job_that_leaves_the_certificate_lane_alone()
    {
        await Handle(device.Signed());
        var certificateLane = Device();

        var reply = await Handle(device.Signed("address", [("address", "192.168.1.34")]));

        Assert.Equal(new DeviceReply(202, new JobAccepted("pending", 30)), reply);
        var dns = store.Row(device.Id, DeviceLane.Dns)!;
        Assert.Equal(("pending", "address", "192.168.1.34"), (dns.State, dns.Operation, dns.DesiredAddress));
        Assert.Null(dns.Csr);
        Assert.Null(dns.Certificate);
        Assert.Null(dns.RenewAfter);
        Assert.Null(dns.ExpiresAt);
        Assert.Equal(certificateLane, Device());
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_real_store_keeps_first_and_existing_address_jobs_in_dns_lane")]
    public async Task The_current_address_is_answered_with_status_instead_of_a_new_job()
    {
        await Handle(device.Signed());
        store.Update(device.Id, DeviceLane.Device, row => row.Certificate = "existing-chain");
        await Handle(device.Signed("address", [("address", "192.168.1.34")]));
        store.Update(device.Id, DeviceLane.Dns, row =>
        {
            row.State = "ready";
            row.Address = "192.168.1.34";
        });

        var repeated = await Handle(device.Signed("address", [("address", "192.168.1.34")]));
        var status = await Handle(device.Signed());

        foreach (var reply in new[] { repeated, status })
        {
            var body = Assert.IsType<DeviceStatus>(reply.Body);
            Assert.Equal(("existing-chain", "192.168.1.34", "ready"), (body.Certificate, body.Address, body.DnsState));
        }

        Assert.Null(store.Row(device.Id, DeviceLane.Dns)!.Csr);
    }

    [Fact]
    public async Task The_current_address_starts_a_job_while_an_earlier_publish_is_unfinished()
    {
        await Handle(device.Signed());
        await Handle(device.Signed("address", [("address", "192.168.1.34")]));
        store.Update(device.Id, DeviceLane.Dns, row =>
        {
            (row.State, row.Address, row.PublishedAddresses, row.RetryAfter) = ("error", "192.168.1.34", "192.168.1.34 192.168.1.35", 0);
        });

        var reply = await Handle(device.Signed("address", [("address", "192.168.1.34")]));

        Assert.Equal(202, reply.Status);
        Assert.Equal(("pending", "192.168.1.34"), (store.Row(device.Id, DeviceLane.Dns)!.State, store.Row(device.Id, DeviceLane.Dns)!.DesiredAddress));
    }

    private DeviceRow Device() => store.Row(device.Id, DeviceLane.Device)!;

    private static string Nonce(byte[] body) =>
        System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("nonce").GetString()!;

    private Task<DeviceReply> Handle((byte[] Body, string Signature) request) => Handle(request.Body, request.Signature);

    private Task<DeviceReply> Handle(byte[] body, string signature) =>
        handler.HandleAsync(body, signature, TestContext.Current.CancellationToken);

    private async Task Rejected(string code, int status, (byte[] Body, string Signature) request)
    {
        var rejection = await Assert.ThrowsAsync<RejectedRequestException>(() => Handle(request));
        Assert.Equal((code, status), (rejection.Code, rejection.Status));
    }
}
