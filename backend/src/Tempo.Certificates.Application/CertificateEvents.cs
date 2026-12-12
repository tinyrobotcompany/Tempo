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

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "device_job_failed")]
    public static partial void JobFailed(ILogger logger);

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
}
