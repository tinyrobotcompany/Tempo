using Tempo.Certificates.Architecture;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class InfrastructureArchitectureTests
{
    private const string Project = "Tempo.Certificates.Infrastructure";

    private static readonly HashSet<string> InnerLayers = new(StringComparer.Ordinal)
    {
        "Tempo.Certificates.Domain",
        "Tempo.Certificates.Application",
    };

    [Fact]
    public void Infrastructure_references_only_inner_layers() =>
        Assert.Subset(InnerLayers, ArchitectureRules.ProjectReferences(Project).ToHashSet());

    [Fact]
    public void Infrastructure_assembly_never_compiles_against_a_host() =>
        Assert.DoesNotContain(
            ArchitectureRules.CompiledReferences(typeof(InfrastructureAssembly).Assembly),
            reference => reference.StartsWith("Tempo.Certificates.", StringComparison.Ordinal) && !InnerLayers.Contains(reference));
}
