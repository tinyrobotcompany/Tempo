using System.Text.RegularExpressions;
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
    /// <c>TaskCanceledException&lt;-TimeoutException</c>). A message is shown only when it is a fixed
    /// snake_case code thrown by the service's own code (<c>InvalidOperationException:dns_provider_error</c>):
    /// any other message, including one from a library, may hold private material.</summary>
    public static void JobFailed(ILogger logger, Exception exception) => JobFailedEvent(logger, TypeChain(exception));

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "device_job_failed error={Error}")]
    private static partial void JobFailedEvent(ILogger logger, string error);

    [GeneratedRegex("^[a-z0-9]+(?:_[a-z0-9]+)+\\z")]
    private static partial Regex Code();

    // Source is the assembly of the method that threw, where our codes are literals. An ACME
    // problem carries the CA's own type string, so it is data even when our code throws it.
    private static bool IsOwnCode(Exception exception) =>
        exception is not AcmeProblemException
        && exception.Source is "Tempo.Certificates.Domain" or "Tempo.Certificates.Application" or "Tempo.Certificates.Infrastructure"
        && exception.Message.Length <= 64
        && Code().IsMatch(exception.Message);

    private static string TypeChain(Exception exception)
    {
        var names = new List<string>();
        for (Exception? current = exception; current is not null && names.Count < 4; current = current.InnerException)
        {
            names.Add(IsOwnCode(current) ? current.GetType().Name + ":" + current.Message : current.GetType().Name);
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
