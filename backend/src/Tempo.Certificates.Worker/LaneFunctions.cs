using Microsoft.Azure.Functions.Worker;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Worker;

/// <summary>
/// The two worker lanes as separate timers (design 2.4), so a long ACME job in
/// <c>DeviceLane</c> never holds back address changes in <c>DnsLane</c>. A timer
/// is not re-triggered while it runs, as the Python loop cycled then slept.
/// </summary>
public sealed class LaneFunctions(Func<string, CancellationToken, Task> run)
{
    [Function("DnsLane")]
    public Task DnsLane([TimerTrigger("*/30 * * * * *")] TimerInfo timer, CancellationToken cancellationToken) =>
        run(Application.DeviceLane.Dns, cancellationToken);

    /// <summary>Every 60 s (decided Q2), which keeps the app within the monthly free grant.</summary>
    [Function("DeviceLane")]
    public Task DeviceLane([TimerTrigger("0 * * * * *")] TimerInfo timer, CancellationToken cancellationToken) =>
        run(Application.DeviceLane.Device, cancellationToken);
}
