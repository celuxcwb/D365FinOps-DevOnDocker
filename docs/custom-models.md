# Custom models

How your own X++ modules get from your UDE source folder into an instance.

```powershell
.\New-D365FoInstance.ps1 -Name dev -CustomModels MyBase,MyFeature
# source somewhere else than the UDE model store:
.\New-D365FoInstance.ps1 -Name dev -CustomModels MyBase,MyFeature -ModelSourceRoot D:\src\Metadata
```

## Where the source is read from

`-ModelSourceRoot` is a **metadata root**: a folder that holds one folder per module (package), each with a
`Descriptor` folder. This is the same layout as the UDE model store folder and as `samples\metadata`:

```
<ModelSourceRoot>\
  MyBase\
    Descriptor\MyBase.xml          AxModelInfo: model name, module, references
    MyBase\                        one folder per model named in the descriptors
      AxClass\ AxTable\ AxForm\ AxLabelFile\ AxResource\ AxReference\ ...
    bin\                           only if the module references .NET assemblies (AxReference)
  MyFeature\
    ...
```

Without `-ModelSourceRoot`, the helper uses the `ModelStoreFolder` of the UDE X++ configuration for the instance's
build (`%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig\*___<build>.json`): the folder Visual Studio works in.

The source folder is **only read**. Each build starts from a fresh copy of the module's `Descriptor`, its model
folders and the .NET assemblies it references, so builds never touch your working folder or its `bin`.

## What `-CustomModels` takes

- Module (package) names, i.e. the folder names under the metadata root, not model display names.
- **In dependency order**: a module is compiled against the UDE packages plus the custom modules already built for
  this build, so list `MyBase` before `MyFeature` when `MyFeature` references it. The order is not worked out for you
  yet.
- Modules that exist in the UDE packages (standard Microsoft modules) are not compiled; they come from the
  version cache.

## What happens to them (steps 6 to 9)

| Step | What happens | Where |
|---|---|---|
| 6. Build | Junctions to every UDE package of the build (no copy), fresh source copy, `.NET` references resolved from the source `bin` (`AxReference` entries and their own dependencies, minus what the platform has), compile with the build's own `xppc.exe` (version must equal the platform) and `LabelC.exe` | `<root>\Build\<build>\pld\<Module>` + `build-manifest.json` (compile time, errors, DLL hash) |
| | Compiler logs | `<root>\Build\<build>\logs\<Module>.xppc.log`, `.xppc.xml`, `.labelc.log` |
| 6. Mount set | Built packages copied to the instance's model set; the folder is recreated on every run, so a module left out of `-CustomModels` is gone | `<root>\Instances\<name>\models\active\<Module>` |
| 8. Container | `models\active` is mounted and its packages are linked next to the standard ones (read-only, shared per version). Web resources (`AxResource`) are published into the WebRoot at start; resources of models no longer present are removed | inside the container |
| 9. Sync | With `-Sync Auto` (default) a sync runs whenever custom models were built, so new tables and fields reach the database | `instance\logs\DbSync` |

`bootstrap-manifest.json` in the instance folder records which modules went in, with their compile errors and DLL
hash, for every run.

## After changing code

Run the same command again. The modules are rebuilt from a fresh copy, the container is recreated
(`-ReplaceContainer`, no data lives in it) and the database is synchronized:

```powershell
.\New-D365FoInstance.ps1 -Name dev -CustomModels MyBase,MyFeature -ReplaceContainer
```

The version cache and the database are reused. If your change has no schema changes, `-Sync Never` skips the sync.

## Checking it worked

- The step 6 line shows each module with its compile seconds and error count.
- `?mi=SysClassRunner&cls=<a runnable class of yours>` on the instance URL. With the sample:
  `-CustomModels D365FoDockerSample -ModelSourceRoot .\samples\metadata`, then `?mi=SysClassRunner&cls=DockerSampleHello`.
- The DLL hash in `build-manifest.json` matches `models\active\<Module>\bin\Dynamics.AX.<Module>.dll` in the instance.

## Not covered yet

- Dependency order between custom modules is not computed: pass them in order.
- No incremental rebuild in the helper: every run recompiles the listed modules and recreates the container. The
  companion Visual Studio extension (not published yet) deploys each Visual Studio build into the running instance
  instead, restarting only the AOS.
- Modules whose source is not in the metadata-root layout above (for example only a deployable package) are not
  imported.
- A step-by-step debugging guide (attaching Visual Studio to the AOS in the container) is still to be written.
