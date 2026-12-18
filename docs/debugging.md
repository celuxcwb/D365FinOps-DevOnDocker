# Debugging X++ in an instance from Visual Studio on the host

The AOS runs in a Windows container on your machine, so Visual Studio on the host attaches to it directly. No
remote debugger has to be installed or started.

## Attach

1. Open your solution in Visual Studio 2022 with the UDE configuration of the instance's build
   (**Extensions > Dynamics 365 > Configure Metadata**: the current configuration must be the same application
   version as the instance).
2. **Debug > Attach to Process** (`Ctrl+Alt+P`).
3. **Connection type: Docker (Windows Container)**. **Connection target**: find and pick `d365fo-<name>`.
4. Pick the process:

   | Code you want to debug | Process |
   |---|---|
   | Forms, classes run from the browser, services, `SysClassRunner` | `w3wp.exe` of the `AOSService` pool (the one with the large working set; a second small `w3wp.exe` is another pool) |
   | Batch jobs | `Batch.exe` (Batch must be enabled: [performance.md](performance.md#batch)) |

5. **Attach to**: *Managed (.NET Framework 4.x) code*, then **Attach**.
6. Set breakpoints in your X++ code and trigger it in the browser, for example
   `https://<hostname>:<port>/?mi=SysClassRunner&cls=<YourClass>`.

Visual Studio remembers the last attach target: **Debug > Reattach to Process** (`Shift+Alt+P`) after the
container or the AOS was restarted.

## When breakpoints stay hollow ("no symbols loaded")

- **Code from outside your solution**: in **Extensions > Dynamics 365 > Options > Debugging**, clear
  *Load symbols only for items in the solution*.
- **The running code must be the code you see.** Breakpoints bind only when the module in the instance was
  compiled from the same source as the file open in Visual Studio:
  - build in Visual Studio and deploy that build to the instance (the companion Visual Studio extension does it after
    each build), or
  - rebuild the instance's modules from your current source: `New-D365FoInstance.ps1 -Name <name> -CustomModels ...
    -ReplaceContainer` ([custom-models.md](custom-models.md)).

  Modules compiled by the helper are built from a fresh copy of the source; whether breakpoints set in the original
  files bind to them has not been verified yet. Use a Visual Studio build when you need to debug.
- **Same build on both sides.** The UDE configuration in Visual Studio and the instance must be the same
  application and platform version; the helper never mixes builds.
- **Process restarted**: a deploy, a sync and `tools\Set-D365FoBatch.ps1` restart the AOS or Batch; reattach.

## Tips

- Attach before triggering code that runs once at start-up, or it will have run already.
- Batch turned off for speed ([performance.md](performance.md#batch))? Run the job interactively
  (clear *Batch processing* in its dialog) and debug it in `w3wp.exe`.
- Container logs: `docker logs d365fo-<name>`; AOS and sync logs: `<root>\Instances\<name>\instance\logs`.
