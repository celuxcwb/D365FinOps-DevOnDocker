using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// Display names the developer gives to instances: Environments\instance-aliases.json. Only a label for the panel
/// and the tray; the container, folder, volume and database keep the instance's own name.
/// </summary>
internal static class InstanceAliases
{
    public const int MaxLength = 40;
    private static readonly object Gate = new();

    private static string PathOf => Path.Combine(ToolPaths.EnvironmentsRoot, "instance-aliases.json");

    /// <summary>The alias of the instance, or empty.</summary>
    public static string Get(string instance) =>
        Load().TryGetValue(instance, out var alias) ? alias : string.Empty;

    public static Dictionary<string, string> Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(PathOf))
                    return ((AliasFile)JsonFile.Read(PathOf, typeof(AliasFile))).Aliases
                        .Where(a => a.Instance.Length > 0 && a.Alias.Length > 0)
                        .GroupBy(a => a.Instance, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.Last().Alias, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
            }
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Checks an alias as typed; null when it is fine (an empty alias removes it).</summary>
    public static string? Validate(string alias)
    {
        var text = alias.Trim();
        if (text.Length > MaxLength) return $"Use at most {MaxLength} characters.";
        if (text.Any(char.IsControl)) return "Line breaks and control characters are not allowed.";
        return null;
    }

    /// <summary>Sets or, with an empty text, removes the alias of the instance.</summary>
    public static void Set(string instance, string alias)
    {
        var text = alias.Trim();
        if (Validate(text) is { } error) throw new ArgumentException(error, nameof(alias));
        lock (Gate)
        {
            var aliases = Load();
            if (text.Length == 0 || string.Equals(text, instance, StringComparison.Ordinal)) aliases.Remove(instance);
            else aliases[instance] = text;

            Directory.CreateDirectory(ToolPaths.EnvironmentsRoot);
            var temp = PathOf + ".tmp";
            var file = new AliasFile { Aliases = aliases.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase).Select(a => new AliasEntry { Instance = a.Key, Alias = a.Value }).ToList() };
            using (var output = File.Create(temp))
                new DataContractJsonSerializer(typeof(AliasFile)).WriteObject(output, file);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(PathOf)) File.Replace(temp, PathOf, null);
                    else File.Move(temp, PathOf);
                    return;
                }
                catch (IOException) when (attempt < 10)
                {
                    Thread.Sleep(300);
                }
            }
        }
    }

    [DataContract]
    private sealed class AliasFile
    {
        [DataMember(Name = "aliases", Order = 1)] public List<AliasEntry> Aliases { get; set; } = new();
    }

    [DataContract]
    private sealed class AliasEntry
    {
        [DataMember(Name = "instance", Order = 1)] public string Instance { get; set; } = string.Empty;
        [DataMember(Name = "alias", Order = 2)] public string Alias { get; set; } = string.Empty;
    }
}
