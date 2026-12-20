using System;
using System.IO;
using System.Text;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>
/// One operation at a time across programs: Visual Studio (possibly several instances) and the tray app all
/// stop and start the same AOS. Holds a lock file open without sharing; Windows releases it when the program
/// ends, even when it crashes, so a stale lock cannot block anyone.
/// </summary>
internal sealed class OperationLock : IDisposable
{
    private readonly FileStream _file;

    private OperationLock(FileStream file) => _file = file;

    private static string LockPath => Path.Combine(ToolPaths.EnvironmentsRoot, "operation.lock");
    private static string OwnerPath => Path.Combine(ToolPaths.EnvironmentsRoot, "operation.txt");

    /// <summary>The lock, or null with what holds it (for example "Deploy, by devenv 1234, since 10:42").</summary>
    public static OperationLock? TryTake(string operation, out string heldBy)
    {
        heldBy = string.Empty;
        try
        {
            Directory.CreateDirectory(ToolPaths.EnvironmentsRoot);
            var file = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            File.WriteAllText(OwnerPath, $"{operation}, by {self.ProcessName} {self.Id}, since {DateTime.Now:HH:mm}", Encoding.UTF8);
            return new OperationLock(file);
        }
        catch (IOException)
        {
            try { heldBy = File.ReadAllText(OwnerPath).Trim(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (heldBy.Length == 0) heldBy = "another program";
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
