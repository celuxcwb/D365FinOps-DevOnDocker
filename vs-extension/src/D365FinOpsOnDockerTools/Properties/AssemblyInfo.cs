using System.Reflection;

[assembly: AssemblyTitle("D365 FinOps on Docker Tools")]
[assembly: AssemblyDescription("Visual Studio tooling for deploying FinOps artifacts to an AOS running in Docker.")]
[assembly: AssemblyCompany("D365FinOpsOnDockerTools")]
[assembly: AssemblyProduct("D365FinOpsOnDockerTools")]

// The shared code ships next to the package assembly; register it so Visual Studio loads it from there.
[assembly: Microsoft.VisualStudio.Shell.ProvideCodeBase(AssemblyName = "D365FinOpsOnDockerTools.Core")]
