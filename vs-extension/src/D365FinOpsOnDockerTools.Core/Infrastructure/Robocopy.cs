using System;
using System.Threading;
using System.Threading.Tasks;

namespace D365FinOpsOnDockerTools.Infrastructure;

internal static class Robocopy
{
    /// <summary>
    /// Mirrors <paramref name="source"/> to <paramref name="destination"/>, copying only changed files.
    /// Returns null on success or the failure text. Junctions are skipped.
    /// </summary>
    public static async Task<string?> MirrorAsync(string source, string destination, CancellationToken cancellationToken)
    {
        // A trailing backslash before the closing quote would escape it.
        var arguments = $"{ProcessRunner.Quote(source.TrimEnd('\\'))} {ProcessRunner.Quote(destination.TrimEnd('\\'))} " +
                        "/MIR /XJ /R:2 /W:1 /NP /NFL /NDL /NJH /NJS";
        var result = await ProcessRunner.RunAsync("robocopy.exe", arguments, TimeSpan.FromMinutes(30), cancellationToken)
            .ConfigureAwait(false);

        // Robocopy exit codes 0-7 are success variants; 8 and above mean failures.
        return result.ExitCode is >= 0 and < 8
            ? null
            : $"robocopy {source} -> {destination} failed ({result.Describe()})";
    }
}
