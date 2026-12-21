# D365FinOpsOnDockerTools

Visual Studio 2022 extension for the D365FO container helper. Build in Visual Studio as usual; the extension publishes what you built to the Finance and Operations AOS running in Docker, without restarting the container. There is nothing to set up.

The extension and the helper share one contract. The helper **creates** instances (image, runtime, database, certificates, Entra). The extension **reads** them and publishes builds into them. It never creates, renames or reconfigures containers or databases.

## Screenshots

Finance and Operations running in the container, at `https://d365finance.ondocker.local`:

![Finance and Operations dashboard served by the container](../docs/site/img/gallery/d365fo-dashboard.jpg)

The D365 Docker panel in Visual Studio:

![D365 Docker panel with the target container and the packages it runs](../docs/site/img/gallery/vs-panel.png)

| Extensions > Dynamics 365 > Docker | The tray menu |
| --- | --- |
| ![Docker menu of the extension in Visual Studio](../docs/site/img/gallery/vs-menu.png) | ![Tray menu with the container, its versions and the operations](../docs/site/img/gallery/tray-menu.png) |

Resource usage, read only when the window opens:

![Memory of the container, AOS, Batch and SQL Server](../docs/site/img/gallery/tray-resource-usage.png)

The same pictures are on the [project site](https://celuxcwb.github.io/D365FinOps-DevOnDocker/#screenshots).

## How it works

1. **Build** a D365 project in Visual Studio, or models with *Extensions > Dynamics 365 > Build models* (no solution needed). The extension notes which packages the build compiled and with which UDE (the one picked in *Extensions > Dynamics 365 > Configure metadata*). *Build models* compiles in a long-lived `xppcAgent` process and raises no build event, so the extension watches the `BuildModelResult.log` it writes in each package: once the UDE's compiler has been idle for about 20 seconds after the last new one (so several packages make one deploy), each package whose log reports `Errors: 0` and whose assembly was written since its previous log is recorded. A package with errors is not, nor a run while a compiler of another platform was working.
2. **Deploy** happens right after a successful build (on by default), or with *Deploy to Docker* on the project or solution right-click menu, *Extensions > Dynamics 365 > Docker* or the panel.
3. **Follow it** in the status bar. Details go to the *D365 FinOps on Docker* pane of the Output window, which opens by itself only when something fails.

The target is the helper instance created for exactly the UDE's application and platform versions, and the extension never guesses between others' instances: it uses your earlier choice, else the only instance that fits, else the one that already runs your packages. When several fit and none of those applies, nothing is deployed until you choose in the panel (the choice is kept per UDE). If none fits, the panel says which helper command creates one.

## Creating an environment

When no container runs the UDE's versions, the panel offers *Create environment...* (also *Extensions > Dynamics 365 > Docker > Create Environment...* and the *Environment* tab, for another one). The dialog fills in the helper's `New-D365FoInstance.ps1` for the UDE Visual Studio builds with: its version (fixed, so the container always matches your builds), a free name and port, the database to copy (Microsoft's official empty database by default, or one on the host SQL Server), the new database, the host name, database sync and Batch.

The helper does the work exactly as from the command line, so it needs `az login` with an account that has LCS access and takes the tenant settings and secrets from its own `config.json` and `Secrets` folder; the extension passes none. The first instance of a version downloads its packages, which can take an hour or more; follow it in the *Logs* tab or cancel it with *Cancel* on the toolbar (downloads are kept). When it is done, the UDE's builds deploy to the new instance.

The helper's folder (the one with `New-D365FoInstance.ps1`) comes from *Tools > Options > D365 FinOps on Docker > Helper scripts folder*, else the `D365FO_HELPER` environment variable, else the usual clone locations; the dialog asks when it finds none and remembers the choice.

## Starting and stopping the environment

*Extensions > Dynamics 365 > Docker > Start Environment* (or *Start* in the panel) starts the host SQL Server service when it is stopped (Windows asks for administrator rights), Docker Desktop when its engine does not answer, then the instance's container, and waits until the AOS answers. A Linux engine is reported, not switched, because switching stops every Linux container. *Stop Environment* (or *Stop*) stops only that container and frees its memory; Docker Desktop keeps running for other containers, and the database on the host SQL Server is not touched.

A package is deployed only when the instance does not run its newest build yet, so a build with no change does not restart the AOS.

## The D365 Docker panel

*Extensions > Dynamics 365 > Docker > D365 Docker Panel* (also *View > Other Windows > D365 Docker Panel*) opens as a tab next to the Output window. The same menu has *Open https://&lt;host&gt;:&lt;port&gt;/ in Browser*, which opens the environment the builds go to; *Resource Usage...*, the memory of the container (whole, AOS, Batch, other processes) and of the SQL Server on this machine, read only when the window opens or on *Refresh*; and *About D365 FinOps on Docker*, with the version and links to the project site and GitHub. Like Visual Studio's own tool windows it has:

- **A toolbar:** *Start*, *Stop*, *Restart AOS*, *Deploy* (with the number of packages waiting), refresh and open in the browser. Buttons that do not apply are greyed out, and their tooltip says why.
- **One line saying where builds go:** the container (a list when several fit the UDE), its state and the UDE with its versions. Under it, the last thing that happened.
- **Tabs:**
  - *Status*: problems, and for each package its last build for this container and whether the container runs it. When a package cannot be deployed, one line says why and what to do, for example that it was last built with another platform's UDE.
  - *Environment*: what the instance was created from and connects to, read from the helper's files (never a password):
    - *Container*: instance, display name (with *Rename...*), container, image, database sync at creation, creation time. The display name is only a label for the panel and the tray, kept in `Environments\instance-aliases.json`; the container, its folder, volume and database keep the instance's name.
    - *Database*: the host SQL Server and its service state (with *Start SQL Server*), the database, the database it was copied from (Microsoft's Empty Data when none was given) and the SQL login.
    - *Address and certificate*: the address, whether the host name points to this machine (with *Add to hosts file*), and whether the certificate is trusted (with *Trust*, for your Windows user only, as the helper's `Register-D365FoTls.ps1`).
    - *Versions and folders*, and **Run Batch in this container**. Off frees about 1.5 GB and makes AOS restarts faster, but batch jobs do not run. The choice is kept per instance, so it can be set while the container is stopped: it is applied at once when the container runs, otherwise when *Start* starts it. Turning Batch on takes a few minutes while it loads the metadata; the AOS keeps running.
  - *Build & deploy*: deploy after each build, *Clean full build and deploy*, database sync (see below) and the link to the options.
  - *Logs*: what the extension did, and *Container logs* (the last 200 lines of `docker logs`).

## Options

*Tools > Options > D365 FinOps on Docker > General*:

- **Deploy after each successful build** (on). The same switch as the panel's check box and *Extensions > Dynamics 365 > Docker*. One setting for every UDE (before 0.2.1 it was kept per UDE).
- **Sync the database after each deploy** (off). After a successful deploy, a partial sync of the changed customizations. The same switch as the panel's check box.
- **AOS health timeout (minutes)** (10). How long deploy, *Restart AOS* and *Start* wait for the AOS before reporting a failure; a deploy then rolls back.
- **Open the Output window when an operation fails** (on).
- **Helper root folder** (empty). Empty uses `D365FO_ROOT`, as the helper does, else `C:\D365Finops`.
- **Helper scripts folder** (empty). The folder with `New-D365FoInstance.ps1`, for *Create environment*. Empty uses `D365FO_HELPER`, else the usual clone locations.

## Never mixing platform builds

Every UDE configuration shares one model store, so the compiled files there say nothing about which platform built them. The extension therefore records each build as it happens:

- **Visual Studio builds:** after a successful build, every package whose assembly was written during the build is recorded in `C:\D365Finops\Build\visual-studio-builds.json` with the UDE, its platform and the assembly SHA-256. The UDE's `xppc.exe` must be its exact platform build. An incremental build is recorded only if every module it kept came from the previous recorded build of the same platform; otherwise the panel asks for one *Rebuild*.
- **Compile without Visual Studio:** compiles the solution's packages with the UDE's own xppc in `C:\D365Finops\Build\<version>` (junctions to the UDE's standard packages, a copy of the package sources, third-party assemblies, xppc and LabelC), and records them in that folder's `build-manifest.json`.

Deploy accepts a package only while its assembly on disk is still the recorded one, and only if it was compiled by the instance's platform. The staged copy is checked again, so a build that runs during a deploy cannot slip in.

## The contract with the helper

| Item | Owner | Location |
|---|---|---|
| Instance descriptor (container, hostname, port, application, platform, database) | helper | `C:\D365Finops\Instances\<name>\instance\deployment.json` |
| Compiled custom packages | extension | `C:\D365Finops\Instances\<name>\models\{staging,active,previous}\<package>` |
| Bind mount | helper, at creation | `models\active` → `C:\AOSService\LocalModelPackages` (read-write) |
| PackagesLocalDirectory | helper initializer (`D365_PACKAGES_SOURCE`) | links in the container layer to the shared official PLD, mounted read-only at `C:\D365Source\PackagesLocalDirectory` |
| Package links | helper initializer at start; extension for packages added later | `C:\AOSService\PackagesLocalDirectory\<package>` → `LocalModelPackages\<package>` |
| Health check | helper image | `C:\D365Container\Test-AosHealth.ps1` |
| Build records | extension | `C:\D365Finops\Build\visual-studio-builds.json`, `C:\D365Finops\Build\<version>\{pld,logs,build-manifest.json}` (`D365FINOPS_BUILD_ROOT` moves them) |
| Preferences per UDE | extension | `C:\D365Finops\Environments\<xppconfig>.environment.json` (chosen instance when several fit, deploy after build) |

Custom packages must not be baked into the instance's PackagesLocalDirectory: a real folder there shadows the deployed build, and the deploy refuses to continue.

With `D365_PACKAGES_SOURCE` the instance needs no hard-link snapshot of the PackagesLocalDirectory: every instance of the same version shares one read-only copy, and its writable PackagesLocalDirectory holds only links. This was verified on 10.0.2645.136 / 7.0.7996.119.

## Deploy cycle

1. **Gates**, nothing stopped yet:
   - the instance runs the UDE's application and platform versions, and each package's recorded build was compiled by that platform;
   - the instance database exists;
   - the container is running with the `models\active` mount;
   - no custom package exists as a real folder in the instance PackagesLocalDirectory.
2. **Stage:** the runtime folders (`bin`, `Descriptor`, `Resources`, `XppMetadata`, `Reports`, `AdditionalFiles`) are mirrored into `models\staging`, plus each model's web resources (`<Model>\AxResource\ResourceContent`). Only changed files are copied, and the staged assembly must still match the record. Model sources stay on the host.
3. **Stop:** only the `AOSService` app pool and the `DynamicsAxBatch` service are stopped, and the deploy waits until the worker process releases the files.
4. **Swap:** `active\<package>` is renamed to `previous\<package>`, and `staging\<package>` to `active\<package>`. No file is copied while the AOS is stopped; writing thousands of files into the bind-mounted folder took over an hour in testing.
5. **Link:** packages added since the container started are linked into PackagesLocalDirectory, and the web resources of every custom package are published again into `WebRoot\Resources` (copied, since IIS cannot follow a link out of the bind-mounted WebRoot; the same manifest as the helper's initializer), so a new, renamed or removed resource takes effect without a container restart. A rollback publishes them again for the restored build.
6. **Start:** the pool and Batch are started, and the deploy waits for the helper's health check.
7. **Rollback:** on failure, the folders are renamed back and the AOS is restarted.

A build that finishes while a deploy runs is deployed right after it.

## Database sync

New tables, fields and views reach the database with a sync. *Extensions > Dynamics 365 > Docker* and the panel's *Build & deploy* tab offer three:

- **Changed customizations:** the tables and views of the deployed custom packages whose source changed since this database's last sync by the extension. Usually a few objects, so minutes. The first time it covers every customization.
- **All customizations:** every table and view of the deployed custom packages. On a database that never had them this is slower than a full sync (measured: 65 minutes for 2,047 objects), so above 500 objects (where the two take about the same time) the extension offers the full sync instead; an automatic sync after a deploy skips such a list and, once the deploy ends, asks whether to run the full sync now (one click).
- **Full:** the whole application, about 25 minutes (measured: 24.8 minutes, 21 with SyncEngine's `-enableParallelSync`, with about 2,000 custom tables and views already in the database). The full sync uses `-enableParallelSync` by default; *Tools > Options > D365 FinOps on Docker > General > Parallel full database sync* turns it off. It asks first. Afterwards every deployed customization counts as synced, so the next *Changed* sync is small. Needed after a platform update, or when tables or views were removed: a partial sync leaves removed objects in the database (the extension warns about them).

The partial syncs use `SyncEngine.exe -syncmode=partiallist` with the container's own engine, the one Visual Studio uses. The list is built from the packages' source in the UDE model store: tables, views, data entities and their staging tables; an extension (`CustTable.MyExtension`) lists its base object, which then gets the extension's fields. Tables (and extended and staging tables) come first, then views, then data entities, because a long list runs in batches that fit SyncEngine's command line and a view must find what it selects from; a batch that still fails runs once more after the others. SyncEngine can report success although standard views failed (a view that selects a field an extension adds to a table of a later batch); the extension checks those views in the database at the end, syncs the ones still missing or out of date, and fails with a request for a full sync if they still fail. Each batch costs a few fixed minutes. The list is handed to the container through the instance's mounted logs folder (`instance\logs\DbSync`, where the SyncEngine logs also go). The AOS pool and Batch are stopped during the sync and started again afterwards. Only an isolated `D365Exp_*` database is synced, with the login the container already holds; the extension never reads it. What was synced is kept in `C:\D365Finops\Environments\dbsync\<instance>.json`.

## Tray icon

*Extensions > Dynamics 365 > Docker > Show Tray Icon* starts a small tray app that ships with the extension, so the container can be
handled with Visual Studio closed. It follows the same container as the extension: the instance chosen for the UDE that Visual Studio
builds with. Its menu: Start and Stop environment, Restart AOS, Open in browser (also a double-click on the icon), Deploy latest builds,
Sync database (changed, all customizations, full), the operations' log, the container logs, the instance folder, *Rename...* (the same display name as the panel), *Resource usage...*, *About*, and *Start with
Windows*. The icon is the project logo with a status dot: green while the container runs, grey (logo in grey too) when it is stopped or not found, and orange during an operation; a balloon
tells how an operation ended.

Visual Studio and the tray run their operations through the same code, and only one operation runs at a time across both (a lock file
in `<helper root>\Environments`): an operation started while another runs elsewhere says which one and does nothing. *Start with
Windows* points at the extension's folder, which changes with each update; Visual Studio puts the current path back when it loads.

## Installing

Download `D365FinOpsOnDockerTools-<version>.vsix` from the repository's releases, close Visual Studio and open the file
(or run `VSIXInstaller.exe <file>`). It needs Visual Studio 2022 with the Dynamics 365 Finance and Operations tools (UDE)
and an instance created by the helper, or the helper's scripts to create one from Visual Studio.

## Building

```powershell
msbuild D365FinOpsOnDockerTools.sln /restore /p:Configuration=Release
```

The solution has three projects: `D365FinOpsOnDockerTools.Core` (Docker, deploy, database sync, instances and builds, without Visual
Studio), the extension, and `D365FinOpsOnDockerTools.Tray`; the `.vsix` carries all three. The output is
`src\D365FinOpsOnDockerTools\bin\Release\D365FinOpsOnDockerTools.vsix`. Press F5 to debug in the experimental instance.
Before packaging a new version, delete `src\D365FinOpsOnDockerTools\obj\Release\extension.vsixmanifest`: an incremental build
can keep the previous version number inside the `.vsix`.

The Microsoft FinOps VSIX and the AOS runtime are prerequisites and are not redistributed here.
