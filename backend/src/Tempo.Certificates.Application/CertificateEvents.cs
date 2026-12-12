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
}
