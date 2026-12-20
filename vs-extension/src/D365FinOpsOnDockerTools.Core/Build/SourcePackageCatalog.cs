using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>A custom package in the UDE model store: Descriptor\*.xml plus one folder per model.</summary>
internal sealed class SourcePackage
{
    public string Name { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public List<string> Models { get; } = new();
    /// <summary>Packages this package's models reference (ModuleReferences), excluding itself.</summary>
    public HashSet<string> References { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class SourcePackageCatalog
{
    public static IReadOnlyList<SourcePackage> Find(string modelStoreFolder)
    {
        var result = new List<SourcePackage>();
        if (string.IsNullOrWhiteSpace(modelStoreFolder) || !Directory.Exists(modelStoreFolder)) return result;

        foreach (var directory in Directory.GetDirectories(modelStoreFolder))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            var descriptorFolder = Path.Combine(directory, "Descriptor");
            if (!Directory.Exists(descriptorFolder)) continue;

            var package = new SourcePackage { Name = Path.GetFileName(directory), SourcePath = directory };
            foreach (var descriptor in Directory.GetFiles(descriptorFolder, "*.xml"))
            {
                package.Models.Add(Path.GetFileNameWithoutExtension(descriptor));
                foreach (var reference in ReadModuleReferences(descriptor))
                    if (!string.Equals(reference, package.Name, StringComparison.OrdinalIgnoreCase))
                        package.References.Add(reference);
            }
            if (package.Models.Count > 0) result.Add(package);
        }

        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    private static IEnumerable<string> ReadModuleReferences(string descriptorPath)
    {
        try
        {
            var references = XDocument.Load(descriptorPath).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "ModuleReferences");
            return references == null
                ? Enumerable.Empty<string>()
                : references.Elements().Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList();
        }
        catch (Exception ex) when (ex is IOException || ex is System.Xml.XmlException || ex is UnauthorizedAccessException)
        {
            return Enumerable.Empty<string>();
        }
    }
}
