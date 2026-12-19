using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Security.Cryptography.X509Certificates;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// What an instance was created from and connects to, read from the helper's files: the instance's
/// secrets\sql.json (server, database, login; never the password), secrets\tls-certificate.json (thumbprint,
/// expiry; never the password) and the creation parameters the helper wrote to its history.jsonl.
/// Read only: the extension does not change any of it.
/// </summary>
internal sealed class InstanceDetails
{
    public string SqlServer { get; private set; } = string.Empty;
    public string SqlLogin { get; private set; } = string.Empty;
    public string SourceDatabase { get; private set; } = string.Empty;
    public string Image { get; private set; } = string.Empty;
    public string Sync { get; private set; } = string.Empty;
    public string CreatedUtc { get; private set; } = string.Empty;

    public string TlsThumbprint { get; private set; } = string.Empty;
    public DateTime? TlsNotAfter { get; private set; }
    public string TlsCertificateFile { get; private set; } = string.Empty;
    /// <summary>True when the browser trusts the AOS certificate (CurrentUser or LocalMachine Root).</summary>
    public bool TlsTrusted { get; private set; }
    /// <summary>True when the host name resolves to this machine (hosts file).</summary>
    public bool HostResolvesLocally { get; private set; }

    public static InstanceDetails Read(DockerInstance instance)
    {
        var details = new InstanceDetails { CreatedUtc = instance.CreatedUtc, Image = instance.ImageId };
        var secrets = Path.Combine(instance.RootPath, "secrets");

        if (TryRead<SqlFile>(Path.Combine(secrets, "sql.json")) is { } sql)
        {
            details.SqlServer = sql.Server ?? string.Empty;
            details.SqlLogin = sql.Login ?? string.Empty;
        }

        if (TryRead<TlsFile>(Path.Combine(secrets, "tls-certificate.json")) is { } tls)
        {
            details.TlsThumbprint = (tls.Thumbprint ?? string.Empty).ToUpperInvariant();
            if (DateTime.TryParse(tls.NotAfter, out var notAfter)) details.TlsNotAfter = notAfter;
            details.TlsCertificateFile = Path.Combine(secrets, "tls.cer");
            details.TlsTrusted = details.TlsThumbprint.Length > 0 &&
                                 (InStore(StoreLocation.CurrentUser, details.TlsThumbprint) || InStore(StoreLocation.LocalMachine, details.TlsThumbprint));
        }

        details.HostResolvesLocally = ResolvesLocally(instance.HostName);
        ReadCreation(details, instance.Name);
        return details;
    }

    /// <summary>The newest New-D365FoInstance run for this instance in the helper's history: its parameters.</summary>
    private static void ReadCreation(InstanceDetails details, string instanceName)
    {
        var history = Path.Combine(ToolPaths.D365Root, "history.jsonl");
        if (!File.Exists(history)) return;
        try
        {
            var marker = "\"name\":\"" + instanceName + "\"";
            foreach (var line in File.ReadLines(history).Where(l => l.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0 &&
                                                                    l.IndexOf("\"New-D365FoInstance\"", StringComparison.Ordinal) >= 0).Reverse())
            {
                if (JsonFile.Parse(line, typeof(HistoryLine)) is not HistoryLine { Data: { } data }) continue;
                if (!string.Equals(data.Name, instanceName, StringComparison.OrdinalIgnoreCase)) continue;
                details.SourceDatabase = data.SourceDatabase ?? string.Empty;
                if (!string.IsNullOrEmpty(data.Image)) details.Image = data.Image!;
                details.Sync = data.Sync ?? string.Empty;
                return;
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
        {
            // The history is informative only.
        }
    }

    private static T? TryRead<T>(string file) where T : class
    {
        try
        {
            return File.Exists(file) ? JsonFile.Read(file, typeof(T)) as T : null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
        {
            return null;
        }
    }

    private static bool InStore(StoreLocation location, string thumbprint)
    {
        var store = new X509Store(StoreName.Root, location);
        try
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).Count > 0;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException || ex is UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            store.Close();
        }
    }

    private static bool ResolvesLocally(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        try
        {
            return Dns.GetHostAddresses(host).Any(IPAddress.IsLoopback);
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [DataContract]
    private sealed class SqlFile
    {
        [DataMember(Name = "Server")] public string? Server { get; set; }
        [DataMember(Name = "Login")] public string? Login { get; set; }
    }

    [DataContract]
    private sealed class TlsFile
    {
        [DataMember(Name = "Thumbprint")] public string? Thumbprint { get; set; }
        [DataMember(Name = "NotAfter")] public string? NotAfter { get; set; }
    }

    [DataContract]
    private sealed class HistoryLine
    {
        [DataMember(Name = "data")] public CreationData? Data { get; set; }
    }

    [DataContract]
    private sealed class CreationData
    {
        [DataMember(Name = "name")] public string? Name { get; set; }
        [DataMember(Name = "image")] public string? Image { get; set; }
        [DataMember(Name = "sourceDatabase")] public string? SourceDatabase { get; set; }
        [DataMember(Name = "sync")] public string? Sync { get; set; }
    }
}
