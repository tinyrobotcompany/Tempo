using System.Reflection;
using System.Xml.Linq;

namespace Tempo.Certificates.Architecture;

/// <summary>
/// Reads the declared project and package references of a source project and the
/// compiled references of its assembly, so each layer's test can enforce the
/// clean-architecture dependency rule (dependencies point inwards only).
/// </summary>
internal static class ArchitectureRules
{
    private const string Prefix = "Tempo.Certificates.";

    public static string BackendRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Tempo.Certificates.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("backend/Tempo.Certificates.sln not found above the test output directory.");
    }

    public static IReadOnlySet<string> ProjectReferences(string project) =>
        Items(project, "ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .ToHashSet(StringComparer.Ordinal);

    public static IReadOnlySet<string> PackageReferences(string project) =>
        Items(project, "PackageReference").ToHashSet(StringComparer.Ordinal);

    public static IReadOnlySet<string> CompiledReferences(Assembly assembly) =>
        assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) || name.StartsWith("Azure.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Items(string project, string item)
    {
        var path = Path.Combine(BackendRoot(), "src", project, project + ".csproj");
        return XDocument.Load(path).Descendants(item)
            .Select(element => element.Attribute("Include")?.Value)
            .OfType<string>();
    }
}
