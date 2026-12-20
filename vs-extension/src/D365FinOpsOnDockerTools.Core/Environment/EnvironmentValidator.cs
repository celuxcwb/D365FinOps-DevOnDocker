using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

internal sealed class EnvironmentValidationResult
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool IsValid => Errors.Count == 0;
}

internal sealed class EnvironmentValidator
{
    public EnvironmentValidationResult Validate(XppConfigInfo config, DockerInstance? instance, bool checkDatabase = true)
    {
        var result = new EnvironmentValidationResult();
        RequireDirectory(result, "UDE PackagesLocalDirectory (FrameworkDirectory)", config.FrameworkDirectory);
        RequireFile(result, "xppc.exe", config.XppcPath);
        RequireDirectory(result, "Model store (ModelStoreFolder)", config.ModelStoreFolder);

        if (Directory.Exists(config.ModelStoreFolder) && SourcePackageCatalog.Find(config.ModelStoreFolder).Count == 0)
            result.Warnings.Add($"No custom packages (Descriptor\\*.xml) in {config.ModelStoreFolder}.");

        if (instance == null)
        {
            result.Errors.Add("No Docker instance selected.");
            return result;
        }

        // The version gate: the container runs the UDE's application packages and must run the
        // exact platform build that compiled the code. Mixing builds is never attempted.
        var udePlatform = config.PlatformVersion;
        if (udePlatform.Length == 0)
            result.Errors.Add("The UDE platform version could not be read from AOSKernel.dll.");
        else if (!string.Equals(udePlatform, instance.PlatformVersion, StringComparison.OrdinalIgnoreCase))
            result.Errors.Add($"Platform mismatch: UDE {udePlatform}, instance '{instance.Name}' {instance.PlatformVersion}. Create an instance for this platform with the helper.");

        if (!string.Equals(config.ApplicationVersion, instance.ApplicationVersion, StringComparison.OrdinalIgnoreCase))
            result.Errors.Add($"Application mismatch: UDE {config.ApplicationVersion}, instance '{instance.Name}' {instance.ApplicationVersion}.");

        if (string.IsNullOrWhiteSpace(instance.DatabaseName))
            result.Warnings.Add($"Instance '{instance.Name}' does not declare its database.");
        else if (checkDatabase)
            CheckDatabaseExists(result, ToolPaths.HostSqlServer, instance.DatabaseName);

        return result;
    }

    /// <summary>The extension only checks the database; it never renames or creates one.</summary>
    private static void CheckDatabaseExists(EnvironmentValidationResult result, string server, string database)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            ConnectTimeout = 5,
            ApplicationName = "D365FinOpsOnDockerTools"
        };

        try
        {
            using var connection = new SqlConnection(builder.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT DB_ID(@name)", connection) { CommandTimeout = 5 };
            command.Parameters.AddWithValue("@name", database);
            if (command.ExecuteScalar() is DBNull or null)
                result.Errors.Add($"Database '{database}' was not found on '{server}'. It is not created automatically.");
        }
        catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
        {
            result.Warnings.Add($"Could not check database '{database}' on '{server}': {ex.Message}");
        }
    }

    private static void RequireFile(EnvironmentValidationResult result, string label, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            result.Errors.Add($"{label} was not found: {path}");
    }

    private static void RequireDirectory(EnvironmentValidationResult result, string label, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            result.Errors.Add($"{label} was not found: {path}");
    }
}
