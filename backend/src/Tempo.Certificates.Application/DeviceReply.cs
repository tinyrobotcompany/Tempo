namespace Tempo.Certificates.Application;

/// <summary>A successful reply to a device: the HTTP status and its JSON body (protocol.py <c>Reply</c>).</summary>
public sealed record DeviceReply(int Status, DeviceReplyBody Body);

/// <summary>The JSON body of a <see cref="DeviceReply"/>; the properties appear on the wire in this order.</summary>
public abstract record DeviceReplyBody;

/// <summary><c>{"state", "retry_after"}</c>: the job is queued or already running.</summary>
public sealed record JobAccepted(string State, int RetryAfter) : DeviceReplyBody;

/// <summary>The device's certificate lane and, when known, its DNS lane (service.py <c>status</c>).</summary>
public sealed record DeviceStatus(
    string Hostname,
    string State,
    string Certificate,
    long RenewAfter,
    long ExpiresAt,
    string Address,
    string DnsState,
    string Error,
    int RetryAfter) : DeviceReplyBody;
