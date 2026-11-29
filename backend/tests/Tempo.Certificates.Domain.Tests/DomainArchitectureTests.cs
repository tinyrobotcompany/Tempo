using Tempo.Certificates.Architecture;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Domain.Tests;

public sealed class DomainArchitectureTests
{
    private const string Project = "Tempo.Certificates.Domain";

    [Fact]
    public void Domain_references_no_other_project() =>
        Assert.Empty(ArchitectureRules.ProjectReferences(Project));

    [Fact]
    public void Domain_uses_only_the_base_class_library() =>
        Assert.Empty(ArchitectureRules.PackageReferences(Project));

    [Fact]
    public void Domain_assembly_compiles_against_no_other_layer_or_azure_sdk() =>
        Assert.Empty(ArchitectureRules.CompiledReferences(typeof(DomainAssembly).Assembly));
}
