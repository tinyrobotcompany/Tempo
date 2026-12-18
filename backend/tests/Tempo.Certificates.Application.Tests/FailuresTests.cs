using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Tempo.Certificates.Application.Tests;

// Every catch-all in the backend logs only its own event, never the exception: provider
// errors must not reach the host log. Only a genuine cancellation of the caller's own run
// passes through; HttpClient and Azure SDK timeouts throw TaskCanceledException while the
// run continues, so they are failures (C4 local review, 2026-12-18).
public sealed class FailuresTests
{
    [Theory]
    [InlineData("cancellation", true, false)]
    [InlineData("cancellation", false, true)]
    [InlineData("http-timeout", false, true)]
    [InlineData("http-timeout", true, false)]
    [InlineData("provider", true, true)]
    [InlineData("provider", false, true)]
    public void Only_a_cancellation_of_the_callers_own_run_passes_through(string kind, bool runCancelled, bool caught)
    {
        using var run = new CancellationTokenSource();
        if (runCancelled)
        {
            run.Cancel();
        }

        Exception exception = kind switch
        {
            "cancellation" => new OperationCanceledException(),
            "http-timeout" => new TaskCanceledException("timed out", new TimeoutException()),
            _ => new InvalidOperationException("provider detail"),
        };

        Assert.Equal(caught, Failures.Caught(exception, run.Token));
    }

    [Fact]
    public void Every_catch_all_in_the_backend_uses_the_shared_rule()
    {
        var source = Path.GetFullPath(Path.Combine(Here(), "..", "..", "src"));
        var filter = new Regex(@"catch \(Exception(?: \w+)?\) when \((?!Failures\.Caught\()[^\n]*Cancel", RegexOptions.CultureInvariant);
        var offenders = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => filter.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(source, file))
            .ToList();

        Assert.True(Directory.Exists(source), source);
        Assert.Empty(offenders);
    }

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
