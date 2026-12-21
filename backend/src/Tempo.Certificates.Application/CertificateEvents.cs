using System.Collections.Frozen;
using Microsoft.Extensions.Logging;

namespace Tempo.Certificates.Application;

/// <summary>
/// The alert log events (docs/DEVICE_CERTIFICATE_SERVICE.md, log-event
/// contract). Each message starts with the exact snake_case event name and
/// carries no private material. Loggers use the <see cref="Category"/> category.
/// </summary>
public static partial class CertificateEvents
{
    public const string Category = "tempo.certificates";

    /// <param name="admission"><c>denied</c> from the device API, <c>worker</c> from the worker.</param>
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "nonce_cleanup_failed admission={Admission}")]
    public static partial void NonceCleanupFailed(ILogger logger, string admission);

    /// <summary>Names the cause by exception type, outermost first (for example
    /// <c>TaskCanceledException&lt;-TimeoutException</c>). A message is shown only when it is exactly
    /// one of <see cref="KnownCodes"/> (<c>InvalidOperationException:dns_provider_error</c>): any other
    /// message may hold private material.</summary>
    public static void JobFailed(ILogger logger, Exception exception) => JobFailedEvent(logger, TypeChain(exception));

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "device_job_failed error={Error}")]
    private static partial void JobFailedEvent(ILogger logger, string error);

    /// <summary>The service's fixed failure codes; a test keeps every literal code in backend/src here.</summary>
    public static readonly FrozenSet<string> KnownCodes = FrozenSet.ToFrozenSet(
    [
        "acme_account_mismatch", "acme_challenge_invalid", "acme_finalize_timeout", "acme_order_invalid",
        "acme_staging_roots_invalid", "acme_staging_roots_missing", "acme_validation_timeout", "approval_invalid",
        "backup_not_found", "certificate_chain_invalid", "certificate_key_mismatch", "certificate_lifetime",
        "certificate_name_mismatch", "certificate_size", "device_already_registered", "device_configuration_mismatch",
        "device_not_enrolled", "dns_address_not_converged", "dns_pagination_error", "dns_propagation_timeout",
        "dns_provider_error", "dns_record_conflict", "dns_record_set_too_large", "dns_zone_changed_retry",
        "duplicate_field", "inconsistent_registry_backup", "invalid_csr", "invalid_device_id", "invalid_fields", "invalid_json",
        "invalid_lan_address", "invalid_nonce", "invalid_public_key", "invalid_request", "invalid_serial",
        "invalid_signature", "invalid_time",
        "not_a_registry_backup", "replayed_request", "request_too_large", "retry_later", "slow_down",
        "stale_request", "terms_not_accepted", "unexpected_acme_identifier",
    ], StringComparer.Ordinal);

    private static string TypeChain(Exception exception)
    {
        var names = new List<string>();
        for (Exception? current = exception; current is not null && names.Count < 4; current = current.InnerException)
        {
            names.Add(KnownCodes.Contains(current.Message) ? current.GetType().Name + ":" + current.Message : current.GetType().Name);
        }

        return string.Join("<-", names);
    }

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "device_job_invalid")]
    public static partial void JobInvalid(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "device_job_lease_lost")]
    public static partial void JobLeaseLost(ILogger logger);

    /// <param name="operation"><c>certificate</c> or <c>address</c>.</param>
    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "device_job_succeeded operation={Operation}")]
    public static partial void JobSucceeded(ILogger logger, string operation);

    /// <param name="scope"><c>device</c> or <c>fleet</c>.</param>
    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "issuance_budget_reached scope={Scope}")]
    public static partial void IssuanceBudgetReached(ILogger logger, string scope);

    /// <param name="lane"><c>dns</c> or <c>device</c>.</param>
    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "worker_cycle_failed lane={Lane}")]
    public static partial void WorkerCycleFailed(ILogger logger, string lane);

    /// <param name="count">How many enabled devices hold a certificate expiring within 14 days; never which ones.</param>
    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "certificate_expiring_soon count={Count}")]
    public static partial void CertificatesExpiringSoon(ILogger logger, int count);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "certificate_expiry_check_failed")]
    public static partial void ExpiryCheckFailed(ILogger logger);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "ca_rate_limited")]
    public static partial void CaRateLimited(ILogger logger);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "nonce_cleanup_budget_reached limit={Limit}")]
    public static partial void NonceCleanupBudgetReached(ILogger logger, int limit);

    [LoggerMessage(EventId = 12, Level = LogLevel.Information, Message = "operator_step_completed step={Step}")]
    public static partial void OperatorStepCompleted(ILogger logger, string step);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "operator_step_failed step={Step} error={Error}")]
    public static partial void OperatorStepFailed(ILogger logger, string step, string error);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "ca_account_ready ca={Ca} created={Created}")]
    public static partial void CaAccountReady(ILogger logger, string ca, string created);

    [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "registry_backup_completed entities={Entities}")]
    public static partial void RegistryBackupCompleted(ILogger logger, int entities);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "registry_backup_failed")]
    public static partial void RegistryBackupFailed(ILogger logger);

    [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "registry_restore_{Mode} missing={Missing} differing={Differing} identical={Identical} created={Created}")]
    public static partial void RegistryRestore(ILogger logger, string mode, int missing, int differing, int identical, int created);
}
