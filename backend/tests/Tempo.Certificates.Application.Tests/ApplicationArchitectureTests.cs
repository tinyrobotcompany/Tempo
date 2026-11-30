using Tempo.Certificates.Application;
using Tempo.Certificates.Architecture;

namespace Tempo.Certificates.Application.Tests;

public sealed class ApplicationArchitectureTests
{
    private const string Project = "Tempo.Certificates.Application";

    [Fact]
    public void Application_references_only_the_domain() =>
        Assert.Subset(new HashSet<string> { "Tempo.Certificates.Domain" }, ArchitectureRules.ProjectReferences(Project).ToHashSet());

    [Fact]
    public void Application_uses_no_azure_sdk_package() =>
        Assert.DoesNotContain(ArchitectureRules.PackageReferences(Project), package => package.StartsWith("Azure.", StringComparison.Ordinal));

    [Fact]
    public void Application_assembly_compiles_against_nothing_outward() =>
        Assert.Subset(new HashSet<string> { "Tempo.Certificates.Domain" }, ArchitectureRules.CompiledReferences(typeof(ApplicationAssembly).Assembly).ToHashSet());
}
