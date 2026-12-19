using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools;

[Guid("8bdc0d8f-0d44-4f74-9d88-68da2d4f3db3")]
internal sealed class EnvironmentManagerToolWindow : ToolWindowPane
{
    public EnvironmentManagerToolWindow() : base(null)
    {
        Caption = "D365 Docker";
        Content = new EnvironmentManagerControl();
    }
}
