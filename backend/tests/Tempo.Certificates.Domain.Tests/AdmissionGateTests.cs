namespace Tempo.Certificates.Domain.Tests;

public sealed class AdmissionGateTests
{
    [Fact]
    public void Admission_recovers_at_the_sustained_rate_without_retaining_identifiers()
    {
        // Port of test_admission_recovers_without_retaining_untrusted_identifiers.
        var clock = new ManualClock();
        var gate = new AdmissionGate(clock, capacity: 2, ratePerSecond: 1);

        Assert.True(gate.Accept());
        Assert.True(gate.Accept());
        Assert.False(gate.Accept());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(gate.Accept());
        Assert.False(gate.Accept());
    }

    [Fact]
    public void Default_budget_is_a_burst_of_sixty_then_five_per_second()
    {
        var clock = new ManualClock();
        var gate = new AdmissionGate(clock);

        Assert.Equal(60, Enumerable.Range(0, 100).Count(_ => gate.Accept()));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(10, Enumerable.Range(0, 100).Count(_ => gate.Accept()));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(60, Enumerable.Range(0, 100).Count(_ => gate.Accept()));
    }

    [Fact]
    public void Concurrent_callers_never_exceed_the_burst()
    {
        var gate = new AdmissionGate(new ManualClock());
        var accepted = 0;

        Parallel.For(0, 1000, _ =>
        {
            if (gate.Accept())
            {
                Interlocked.Increment(ref accepted);
            }
        });

        Assert.Equal(60, accepted);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }
}
