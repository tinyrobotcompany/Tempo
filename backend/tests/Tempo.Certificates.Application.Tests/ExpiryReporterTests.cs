using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application.Tests;

public sealed class ExpiryReporterTests : IDisposable
{
    private const long Now = TestDevice.Now;

    private readonly TestDevice device = new();
    private readonly MemoryDeviceStore store = new();
    private readonly TestClock clock = new();
    private readonly RecordingLogger logger = new();
    private readonly ExpiryReporter reporter;

    public ExpiryReporterTests()
    {
        store.Register(device);
        reporter = new ExpiryReporter(store, clock, logger);
    }

    public void Dispose() => device.Dispose();

    [Fact]
    public async Task Certificates_expiring_within_fourteen_days_are_reported_once_an_hour_as_a_count()
    {
        store.Update(device.Id, DeviceLane.Device, row => row.ExpiresAt = Now + (13 * 86400));

        await Run();
        await Run();

        Assert.Equal([(LogLevel.Warning, "certificate_expiring_soon count=1")], logger.Lines);
        Assert.Equal(Now, store.Expiry.LastCompleted);

        clock.Now += 3600;
        await Run();
        Assert.Equal(2, logger.Lines.Count);
    }

    [Fact]
    public async Task A_healthy_fleet_logs_nothing_but_records_the_check()
    {
        store.Update(device.Id, DeviceLane.Device, row => row.ExpiresAt = Now + (15 * 86400));

        await Run();

        Assert.Empty(logger.Lines);
        Assert.Equal(Now, store.Expiry.LastCompleted);
    }

    [Fact]
    public async Task A_storage_timeout_is_logged_like_any_other_failure()
    {
        store.ExpiryFailure = new TaskCanceledException("timed out", new TimeoutException());

        await Run();

        Assert.Equal([(LogLevel.Warning, "certificate_expiry_check_failed")], logger.Lines);
    }

    [Fact]
    public async Task A_failed_check_is_logged_and_retried_on_the_next_run()
    {
        store.ExpiryFailure = new InvalidOperationException("query failed");

        await Run();
        store.ExpiryFailure = null;
        await Run();

        Assert.Equal([(LogLevel.Warning, "certificate_expiry_check_failed")], logger.Lines);
        Assert.Equal(Now, store.Expiry.LastCompleted);
        Assert.Equal(2, store.Calls.Count(call => call == "count"));
    }

    [Fact]
    public async Task Only_the_worker_that_records_the_check_reports_it()
    {
        store.Update(device.Id, DeviceLane.Device, row => row.ExpiresAt = Now);
        store.OnCount = () => store.Expiry = new ExpiryCheck(Now, "other");

        await Run();

        Assert.Empty(logger.Lines);
    }

    private Task Run() => reporter.RunIfDueAsync(TestContext.Current.CancellationToken);
}
