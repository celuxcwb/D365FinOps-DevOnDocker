using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>
/// Finds the non-platform assemblies a package needs: the AxReference declarations of its models
/// plus their dependency closure, taken from the package's bin folder. Platform assemblies (anything
/// the UDE PackagesLocalDirectory bin already has) are never copied: a stale copy from another
/// platform build would shadow the right one.
/// </summary>
internal static class ThirdPartyAssemblies
{
    public static IReadOnlyList<string> Resolve(SourcePackage package, string platformBin)
    {
        var sourceBin = Path.Combine(package.SourcePath, "bin");
        if (!Directory.Exists(sourceBin)) return Array.Empty<string>();

        bool IsCandidate(string name) =>
            !name.StartsWith("Dynamics.AX.", StringComparison.OrdinalIgnoreCase) &&
            !IsFrameworkAssembly(name) &&
            !File.Exists(Path.Combine(platformBin, name + ".dll")) &&
            File.Exists(Path.Combine(sourceBin, name + ".dll"));

        var queue = new Queue<string>(DeclaredReferences(package).Where(IsCandidate));
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (queue.Count == 0) return Array.Empty<string>();

        var domain = AppDomain.CreateDomain("D365FinOpsOnDockerTools.ReferenceProbe", null,
            new AppDomainSetup { ApplicationBase = Path.GetDirectoryName(typeof(ReferenceProbe).Assembly.Location) });
        try
        {
            var probe = (ReferenceProbe)domain.CreateInstanceFromAndUnwrap(typeof(ReferenceProbe).Assembly.Location, typeof(ReferenceProbe).FullName);
            while (queue.Count > 0)
            {
                var name = queue.Dequeue();
                if (!found.Add(name)) continue;
                foreach (var reference in probe.GetReferences(Path.Combine(sourceBin, name + ".dll")))
                    if (!found.Contains(reference) && IsCandidate(reference))
                        queue.Enqueue(reference);
            }
        }
        finally
        {
            AppDomain.Unload(domain);
        }

        var files = new List<string>();
        foreach (var name in found.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            files.Add(name + ".dll");
            if (File.Exists(Path.Combine(sourceBin, name + ".dll.config"))) files.Add(name + ".dll.config");
        }
        return files;
    }

    /// <summary>.NET Framework assemblies and facades: a private copy would break assembly binding.</summary>
    private static bool IsFrameworkAssembly(string name) =>
        name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.Win32.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("netstandard", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> DeclaredReferences(SourcePackage package)
    {
        foreach (var model in package.Models)
        {
            var folder = Path.Combine(package.SourcePath, model, "AxReference");
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.GetFiles(folder, "*.xml"))
            {
                string? name;
                try { name = XDocument.Load(file).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value; }
                catch (Exception ex) when (ex is IOException || ex is System.Xml.XmlException) { name = null; }
                if (!string.IsNullOrWhiteSpace(name)) yield return name!.Trim();
            }
        }
    }
}

/// <summary>Reads assembly references in a separate AppDomain so nothing stays loaded in Visual Studio.</summary>
internal sealed class ReferenceProbe : MarshalByRefObject
{
    public string[] GetReferences(string path)
    {
        try
        {
            return Assembly.ReflectionOnlyLoadFrom(path).GetReferencedAssemblies().Select(a => a.Name).ToArray();
        }
        catch (Exception ex) when (ex is BadImageFormatException || ex is FileLoadException || ex is FileNotFoundException)
        {
            return Array.Empty<string>();
        }
    }
}
