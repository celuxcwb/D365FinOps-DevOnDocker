using System;

namespace D365FinOpsOnDockerTools;

internal static class PackageGuids
{
    public const string PackageString = "d6bdb4d6-9f1c-4b8d-9a7a-0a54b1d2f2a1";
    public const string CommandSetString = "e5a3a7d6-ecb3-42de-b8d8-2dce22a4df38";
    public static readonly Guid CommandSet = new(CommandSetString);
}
