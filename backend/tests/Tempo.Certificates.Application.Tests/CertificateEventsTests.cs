namespace Tempo.Certificates.Application.Tests;

public sealed class CertificateEventsTests
{
    /// <summary>The alert contract (docs/DEVICE_CERTIFICATE_SERVICE.md) plus the events kept from Python and added by the design.</summary>
    [Fact]
    public void Every_event_renders_its_exact_name_and_fields()
    {
        var logger = new RecordingLogger();

        CertificateEvents.NonceCleanupFailed(logger, "worker");
        CertificateEvents.JobFailed(logger, new TaskCanceledException("secret", new TimeoutException("secret")));
        CertificateEvents.JobInvalid(logger);
        CertificateEvents.JobLeaseLost(logger);
        CertificateEvents.JobSucceeded(logger, "address");
        CertificateEvents.IssuanceBudgetReached(logger, "fleet");
        CertificateEvents.WorkerCycleFailed(logger, "device");
        CertificateEvents.CertificatesExpiringSoon(logger, 3);
        CertificateEvents.ExpiryCheckFailed(logger);
        CertificateEvents.CaRateLimited(logger);
        CertificateEvents.NonceCleanupBudgetReached(logger, 1000);
        CertificateEvents.OperatorStepCompleted(logger, "factory");
        CertificateEvents.OperatorStepFailed(logger, "factory", "busy");
        CertificateEvents.CaAccountReady(logger, "staging", "false");
        CertificateEvents.RegistryBackupCompleted(logger, 2);
        CertificateEvents.RegistryBackupFailed(logger);
        CertificateEvents.RegistryRestore(logger, "checked", 1, 2, 3, 0);

        Assert.Equal(
            [
                "nonce_cleanup_failed admission=worker",
                "device_job_failed error=TaskCanceledException<-TimeoutException",
                "device_job_invalid",
                "device_job_lease_lost",
                "device_job_succeeded operation=address",
                "issuance_budget_reached scope=fleet",
                "worker_cycle_failed lane=device",
                "certificate_expiring_soon count=3",
                "certificate_expiry_check_failed",
                "ca_rate_limited",
                "nonce_cleanup_budget_reached limit=1000",
                "operator_step_completed step=factory",
                "operator_step_failed step=factory error=busy",
                "ca_account_ready ca=staging created=false",
                "registry_backup_completed entities=2",
                "registry_backup_failed",
                "registry_restore_checked missing=1 differing=2 identical=3 created=0",
            ],
            logger.Lines.Select(line => line.Message));
    }
}

public sealed class CertificateEventsCodeTests
{
    /// <summary>
    /// Every literal snake_case code an exception in backend/src carries (thrown as
    /// <c>…Exception("code")</c>, target-typed <c>new("code")</c>, or alone on a line as an argument, like the <c>PollAsync</c> timeouts) is a known code,
    /// so <c>device_job_failed</c> can name it; anything else stays out of the logs.
    /// </summary>
    [Fact]
    public void Every_literal_exception_code_in_the_service_is_known()
    {
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (source is not null && !Directory.Exists(Path.Combine(source.FullName, "src", "Tempo.Certificates.Application")))
        {
            source = source.Parent;
        }

        var codes = Directory.EnumerateFiles(Path.Combine(Assert.IsType<DirectoryInfo>(source).FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), "(?m)(?:Exception|new)\\(\"([a-z0-9]+(?:_[a-z0-9]+)+)\"|^\\s*\"([a-z0-9]+(?:_[a-z0-9]+)+)\",\\s*$").Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(codes.Count > 30, "the scan found too few codes: " + codes.Count);
        Assert.Empty(codes.Except(CertificateEvents.KnownCodes, StringComparer.Ordinal));
    }
}
