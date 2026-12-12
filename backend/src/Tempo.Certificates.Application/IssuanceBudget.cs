using System.Globalization;

namespace Tempo.Certificates.Application;

/// <summary>
/// The issuance cap below Let's Encrypt's limits (design section 3.5): at most
/// four certificates per device and a configurable number per fleet in any
/// rolling seven days. The device's daily <c>issue_window</c> and
/// <c>issue_count</c> stay enforced and maintained, so a rollback to the Python
/// service is never less strict.
/// </summary>
public sealed class IssuanceBudget
{
    public const int DeviceLimit = 4;

    private const long Week = 604800;
    private const long Day = 86400;
    private const int WriteAttempts = 8;

    private readonly IDeviceStateStore store;
    private readonly int fleetLimit;

    /// <param name="fleetLimit">The <c>FLEET_ISSUANCE_LIMIT</c> setting: 1 to 45, below Let's Encrypt's 50 per domain.</param>
    public IssuanceBudget(IDeviceStateStore store, int fleetLimit = 40)
    {
        if (fleetLimit is < 1 or > 45)
        {
            throw new ArgumentOutOfRangeException(nameof(fleetLimit), "The fleet issuance limit must be between 1 and 45.");
        }

        this.store = store;
        this.fleetLimit = fleetLimit;
    }

    /// <summary>Throws <see cref="IssuanceBudgetReachedException"/> if the device may not be issued another certificate now.</summary>
    public static void EnsureDeviceAllows(DeviceRow row, long now)
    {
        var recent = Recent(row.IssueHistory, now);
        if (recent.Count >= DeviceLimit)
        {
            throw new IssuanceBudgetReachedException("device", recent[0] + Week);
        }

        var window = row.IssueWindow ?? 0;
        if (now - window < Day && (row.IssueCount ?? 0) >= DeviceLimit)
        {
            throw new IssuanceBudgetReachedException("device", window + Day);
        }
    }

    /// <summary>Records an issuance on the device row; call it inside a lease checkpoint.</summary>
    public static void ChargeDevice(DeviceRow row, long now)
    {
        EnsureDeviceAllows(row, now);
        var recent = Recent(row.IssueHistory, now);
        recent.Add(now);
        row.IssueHistory = Format(recent.TakeLast(DeviceLimit));
        var window = row.IssueWindow ?? 0;
        var count = now - window < Day ? row.IssueCount ?? 0 : 0;
        row.IssueWindow = count > 0 ? window : now;
        row.IssueCount = count + 1;
    }

    /// <summary>Throws <see cref="IssuanceBudgetReachedException"/> if the fleet budget is spent.</summary>
    public async Task EnsureFleetAllowsAsync(long now, CancellationToken cancellationToken)
    {
        var fleet = await store.GetFleetIssuanceAsync(cancellationToken).ConfigureAwait(false);
        EnsureFleetAllows(Recent(fleet.History, now));
    }

    /// <summary>Records an issuance on the fleet row, under its ETag so concurrent workers never both take the last slot.</summary>
    public async Task ChargeFleetAsync(long now, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var fleet = await store.GetFleetIssuanceAsync(cancellationToken).ConfigureAwait(false);
            var recent = Recent(fleet.History, now);
            EnsureFleetAllows(recent);
            recent.Add(now);
            if (await store.ReplaceFleetIssuanceAsync(fleet with { History = Format(recent) }, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException("The fleet issuance row stayed contended.");
    }

    private void EnsureFleetAllows(List<long> recent)
    {
        if (recent.Count >= fleetLimit)
        {
            throw new IssuanceBudgetReachedException("fleet", recent[0] + Week);
        }
    }

    private static List<long> Recent(string? history, long now) =>
        [.. (history ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(time => long.Parse(time, NumberStyles.None, CultureInfo.InvariantCulture))
            .Where(time => time > now - Week)
            .Order()];

    private static string Format(IEnumerable<long> times) =>
        string.Join(' ', times.Select(time => time.ToString(CultureInfo.InvariantCulture)));
}
