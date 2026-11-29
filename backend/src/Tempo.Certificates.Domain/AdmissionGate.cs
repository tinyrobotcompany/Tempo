namespace Tempo.Certificates.Domain;

/// <summary>
/// Port of admission.Admission: a per-process token bucket that bounds
/// unauthenticated work before any storage access (burst 60, 5 per second).
/// It keys on nothing the caller controls.
/// </summary>
public sealed class AdmissionGate
{
    private readonly TimeProvider clock;
    private readonly double capacity;
    private readonly double rate;
    private readonly Lock gate = new();
    private double tokens;
    private long updated;

    public AdmissionGate(TimeProvider? clock = null, int capacity = 60, double ratePerSecond = 5)
    {
        this.clock = clock ?? TimeProvider.System;
        this.capacity = capacity;
        rate = ratePerSecond;
        tokens = capacity;
        updated = this.clock.GetTimestamp();
    }

    public bool Accept()
    {
        lock (gate)
        {
            var now = clock.GetTimestamp();
            var elapsed = Math.Max(0, clock.GetElapsedTime(updated, now).TotalSeconds);
            tokens = Math.Min(capacity, tokens + (elapsed * rate));
            updated = now;
            if (tokens < 1)
            {
                return false;
            }

            tokens -= 1;
            return true;
        }
    }
}
