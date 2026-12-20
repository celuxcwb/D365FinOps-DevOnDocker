using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace D365FinOpsOnDockerTools.Infrastructure;

internal sealed class ProcessResult
{
    public int ExitCode { get; set; }
    public string StandardOutput { get; set; } = string.Empty;
    public string StandardError { get; set; } = string.Empty;
    public bool Succeeded => ExitCode == 0;

    public string Describe() =>
        $"exit {ExitCode}" + (StandardError.Length > 0 ? ": " + StandardError : StandardOutput.Length > 0 ? ": " + StandardOutput : string.Empty);
}

internal static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var output = new StringBuilder();
        var error = new StringBuilder();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            },
            EnableRaisingEvents = true
        };

        // Read both streams asynchronously: reading them one after the other can
        // deadlock when the other stream's buffer fills (for example docker logs).
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (error) error.AppendLine(e.Data); };
        process.Exited += (_, _) => exited.TrySetResult(true);

        try
        {
            if (!process.Start())
                return new ProcessResult { ExitCode = -1, StandardError = fileName + " could not be started." };
        }
        catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
        {
            return new ProcessResult { ExitCode = -1, StandardError = ex.Message };
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using (cancellationToken.Register(() => exited.TrySetCanceled()))
        {
            Task finished;
            try
            {
                finished = await Task.WhenAny(exited.Task, Task.Delay(timeout)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                finished = Task.CompletedTask;
            }

            if (finished != exited.Task || exited.Task.IsCanceled)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return new ProcessResult
                {
                    ExitCode = -1,
                    StandardError = cancellationToken.IsCancellationRequested
                        ? fileName + " was cancelled."
                        : $"{fileName} timed out after {timeout.TotalSeconds:0} s."
                };
            }
        }

        // Let the asynchronous readers drain the remaining output.
        process.WaitForExit();
        return new ProcessResult
        {
            ExitCode = process.ExitCode,
            StandardOutput = output.ToString().Trim(),
            StandardError = error.ToString().Trim()
        };
    }

    public static string Quote(string value)
    {
        if (value == null) return "\"\"";
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
