# D365FinOps-DevOnDocker

![D365FinOps-DevOnDocker](assets/banner.png)

[![PowerShell Gallery](https://img.shields.io/powershellgallery/v/D365FinOps.DevOnDocker?label=PowerShell%20Gallery&include_prereleases)](https://www.powershellgallery.com/packages/D365FinOps.DevOnDocker)

Local Dynamics 365 Finance & Operations AOS containers for developers, built from official sources and the
active Unified Developer Experience (UDE). MIT licensed. **Microsoft binaries are obtained directly from
Microsoft's official repositories** (UDE, LCS Shared Asset Library, Developer Tools API): they are downloaded or
linked on your machine, with your own entitlements, and none are stored in this repository.

**Project site:** <https://celuxcwb.github.io/D365FinOps-DevOnDocker/> (English, Português, Español, Norsk, 日本語, 简体中文). Its source is `docs/site/` (template + one JSON per language); regenerate the pages with `docs\site\Build-Site.ps1`.

## Goals

- **Develop locally.** Compile, deploy, run and debug X++ against an AOS on your own machine. For a lot of
  day-to-day work (forms, classes, tables, reports logic, unit tests, debugging) the inner loop can be 100 % local:
  no round trip to a cloud environment for each change.
- **One isolated environment per context.** Each instance has its own container, its own database copy
  (`D365Exp_*`), its own custom models and its own URL, pinned to the exact application/platform build of a UDE.
- **Only official sources.** Runtime, packages and the empty database come from Microsoft (UDE, LCS Shared Asset
  Library, Developer Tools API) with your own access. The repository is scripts and documentation only.
- **Simple to install and repeat.** A handful of prerequisites, one validator, one installer and one command per instance.

## How the idea started

The Unified Developer Experience (UDE) moved F&O development to environments hosted in Dataverse. Visual Studio
still builds on your machine, but every deploy goes to the cloud environment, and waiting for it became the slowest
part of the day. The question was simple: *the UDE already puts the full application packages and the compiler on
the developer's machine, so why not run the AOS there too?* The first experiments ran an AOS in a Windows
container from those packages; once login and forms worked, the work turned into a repeatable helper built only
from official sources, plus a Visual Studio extension that deploys what you build.

## Developing without depending on a UDE environment

The helper uses the application packages and the compiler that the UDE already put on your machine
(`%LOCALAPPDATA%\Microsoft\Dynamics365\<version>`). Once a version is there, compiling, deploying and testing happen
against the local container: the UDE environment does not have to be available for that. The UDE is still needed to
download a new version (or update) of the packages, once, and to validate and integrate on the shared environment with
the team and the customer. Sign-in to the local AOS still goes through Entra ID.

## Who it helps most

Partner developers who serve **several customers from the same machine**. Each customer usually means a different
UDE, a different application build and platform, different models and different data. With this helper each of them
becomes an independent instance with its own local database, configured once:

```
d365fo-customerA   10.0.2645.136 / 7.0.7996.119   D365Exp_customerA   models A   https://customer-a.ondocker.local:18443/
d365fo-customerB   10.0.2790.127 / 7.0.8199.82    D365Exp_customerB   models B   https://customer-b.ondocker.local:18444/
```

Stop the ones you are not using (they keep their database, models and settings) and start the one you need in
about 4 minutes. Instances of the same build share the version cache through hard links, so a second one costs
almost no disk.

## Benefits of local containers

| | What you get |
|---|---|
| Fast inner loop | Build in Visual Studio, the extension deploys the changed packages into the local AOS; no cloud deploy queue |
| Isolation | Container + database copy per instance; a broken database or experiment does not affect the others |
| Disposable | No data lives in the container: `-ReplaceContainer` recreates it in minutes; the database copy is recreated in seconds |
| Exact versions | Each instance is pinned to its UDE's application and platform; platform builds are never mixed |
| Independent of the UDE environment | After the first download of a version, compiling, running and debugging need no UDE or other cloud environment (sign-in still goes through Entra ID) |
| Lower cost | Runs on the developer's own workstation; no VM per developer per project |
| Traceable | Every step of every run is in `history.jsonl` with its duration |

## Times measured

Measured on a developer workstation (Windows 11, SQL Server Developer on the host) during the alpha validation
cycles, 10.0.2645.136 and 10.0.2790.x builds, from the run history.

**Day to day, every build.** The container, the database and the cache stay in place; only the AOS restarts.

| Operation | Time |
|---|---|
| Build in Visual Studio → AOS ready to test (deploy of the changed packages + IIS/AOS restart in the container) | about 2 min (measured: 122 s) |
| Start a stopped container (start of the day, switching customer) | about 4 min (2–8 min) |
| Database copy for a new instance | 2–30 s |

**Only when the UDE moves to a new build** (once per application/platform version, never on a normal build):

| Operation | Time |
|---|---|
| Preflight + version resolution | under 30 s |
| First cache of the new build | 16–25 min; reads ~220–280 MB of a ~6.4 GB package (~4 %) |
| Create the container of the new version (cache ready, no sync) | about 6–7 min end to end |
| Custom models compiled with the build's `xppc` | 1–11 min, depending on the models |
| Full database sync (only when the platform changed or models were added) | 20–45 min |
| Minor update of a build already cached for another build | about half of the package entries reused by hard link |

## Docker vs. a local VHD vs. an Azure VM (projection)

Before UDE, F&O developers worked either on a cloud-hosted development VM (one per developer, per project, often a
D13 v2-class VM; partners quote roughly US$ 700–800/month pay-as-you-go when it runs all the time) or on the
development VHD Microsoft publishes in LCS, run locally in Hyper-V. Rough comparison, to be adjusted to your own
prices and habits:

| | Azure development VM | Local VHD (Hyper-V) | DevOnDocker on the workstation |
|---|---|---|---|
| Infrastructure cost | One VM per developer and per customer/version, billed per hour plus disks | No cloud cost, but a full VM (Windows Server, SQL Server, Visual Studio, AOS) on the developer's machine | No extra infrastructure; uses the developer's machine (32 GB RAM recommended) |
| Memory and CPU | Sized and billed per VM | RAM reserved for a whole second machine: guest OS, SQL Server, Visual Studio and AOS | Shares the host's SQL Server and Visual Studio; ~2 GB per running AOS (+1.5 GB with Batch) |
| Several customers | One VM each, each with its own patching, start/stop and RDP | One copy of the virtual disk per customer/version, each with its own SQL Server and data | One container + database each, on one machine |
| Start of the day | Start VM, RDP, wait for services | Start the VM in Hyper-V, sign in, wait for services | `docker start`, AOS healthy in about 4 min |
| Works without the UDE environment | Yes, but the VM itself must run in Azure | Yes, at the version of the VHD | Yes, to compile and test: it uses the UDE packages already on the machine |
| New environment | Deployment of a VM | Download and extract the VHD, configure the VM (hours) | Minutes from a cached version; a database copy in seconds |
| Version alignment | Manual servicing of each VM | Fixed at the version of the VHD; updates applied inside the VM | Follows the UDE build automatically; minor updates download only changed entries |
| Disk per extra environment | A full VM disk | A full virtual disk | Hard links to the shared cache + one database |
| Developer experience | Visual Studio inside the VM, over RDP | Visual Studio inside the VM (Hyper-V console or RDP) | Native Visual Studio on the host, debugger attached to the AOS in the container |

The VM remains the right choice when you need a shared, always-on environment or a tier-2+ topology; the local
container is for the individual developer's inner loop.

## From zero to the first instance

The order matters. Each step links to the page with the details.

1. **Machine.** Windows 11 Pro, Enterprise or Education 24H2 or later, 16 GB RAM (24–32 GB recommended) and about
   120 GB free on a fresh machine (150 GB for a new VM): [docs/prerequisites.md](docs/prerequisites.md#disk-space).
   A VM needs no nested virtualization with Docker Engine (the default); Docker Desktop needs it.
2. **The helper.** Windows 11 blocks scripts by default: run `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`
   once, then `Install-Module D365FinOps.DevOnDocker -Scope CurrentUser` from the
   [PowerShell Gallery](https://www.powershellgallery.com/packages/D365FinOps.DevOnDocker). The commands below are
   then available in any window. Alternatively `git clone` this repository or unzip the scripts of a
   [release](https://github.com/celuxcwb/D365FinOps-DevOnDocker/releases) (for a zip, also
   `Get-ChildItem -Recurse | Unblock-File` in its folder) and run the scripts with `.\`.
3. **Host prerequisites.** `Test-D365FoPrerequisites`, then in an elevated window
   `Install-D365FoPrerequisites -InstallSqlServer -AcceptLicenses` (restart when asked and run it again):
   [docs/prerequisites.md](docs/prerequisites.md).
4. **UDE in Visual Studio.** Connect to your Finance and Operations environment and download its assets:
   [docs/ude-setup.md](docs/ude-setup.md).
5. **Azure CLI.** `az login --allow-no-subscriptions` with an account that has LCS access (no Azure subscription
   needed).
6. **Entra app registration and `config.json`.** Created by you, in a tenant where you may register apps:
   [docs/entra-app-registration.md](docs/entra-app-registration.md), sections 1 and 3.
7. **Check.** `Test-D365FoPrerequisites` again, until it reports no `FAIL`.
8. **First instance.** `New-D365FoInstance`. The first one builds the base image and the version cache,
   downloads the empty database and synchronizes it: allow one to two hours. Later instances of the same version
   take minutes.
9. **Browser.** Trust the certificate with `Register-D365FoTls -Hostname d365finance.ondocker.local`
   (the installer already added the hosts entry), open the URL the run prints and sign in with `adminPrincipal`.
10. **Visual Studio extension (optional).** `Install-D365FoVsExtension`, with Visual Studio closed.

## Install

The helper is a PowerShell module, `D365FinOps.DevOnDocker` (Windows PowerShell 5.1). Its commands are the scripts
of this repository, with the same parameters: `New-D365FoInstance`, `Test-D365FoPrerequisites`,
`Install-D365FoPrerequisites`, `Install-D365FoVsExtension`, `Set-D365FoBatch`, `Register-D365FoTls` and the tools
listed under [Other scripts](#other-scripts) (`Get-Command -Module D365FinOps.DevOnDocker`).

From the [PowerShell Gallery](https://www.powershellgallery.com/packages/D365FinOps.DevOnDocker):

```powershell
Install-Module D365FinOps.DevOnDocker -Scope CurrentUser      # the first time Windows may ask to install the NuGet provider
Test-D365FoPrerequisites
Install-D365FoPrerequisites -InstallSqlServer -AcceptLicenses   # elevated, once
# az login --allow-no-subscriptions, Entra app registration and config.json: steps 5 and 6 above
New-D365FoInstance
Install-D365FoVsExtension                                     # optional: Visual Studio 2022/2026, while it is closed
```

From a clone, either run the scripts directly (`.\New-D365FoInstance.ps1`, as below) or load the module:
`Import-Module .\D365FinOps.DevOnDocker.psd1`. `build\Build-D365FoModule.ps1` builds the module folder and package.

Update with `Update-Module D365FinOps.DevOnDocker`. Updating the module does not touch existing instances: each container mounts its runtime scripts from a copy under
`<root>\runtime\<hash>`, made when the container is created.

## Prerequisites

Windows 11 Pro/Enterprise 24H2 or later, Docker (Windows containers), SQL Server Developer, Azure CLI and the UDE
packages. Check and install them with two scripts; details in [docs/prerequisites.md](docs/prerequisites.md).
When a run fails, see [docs/troubleshooting.md](docs/troubleshooting.md).

```powershell
.\Test-D365FoPrerequisites.ps1                                   # what is missing (changes nothing)
.\Install-D365FoPrerequisites.ps1 -InstallSqlServer -AcceptLicenses   # elevated; -PlanOnly to preview
```

## One command

```powershell
.\New-D365FoInstance.ps1 -CustomModels <Module1>,<Module2>      # optional: -SourceDatabase <a local DB to copy>
```

With no `-Version`, the build of the active UDE (most recent X++ configuration) is used. Nothing is hard-coded
per build or platform. The script prints each step with its number and duration, and you only follow along:

| Step | What happens |
|---|---|
| 1. Preflight | Docker (Windows containers), `az login`, local SQL Server, base image (built from `images/base` if missing) |
| 2. Versions | Application build from the UDE configuration, platform from the UDE binaries, service update/PU from the Developer Tools API catalog (cross-checked) |
| 3. Version cache | Official application package located in the LCS Shared Asset Library; only the needed entries are read by HTTP Range (~4 %), the release WebRoot is assembled and the UDE packages are hard-linked |
| 4. Database | Isolated `D365Exp_*` copy of `-SourceDatabase`, or by default of Microsoft's official empty database from LCS (downloaded once, ~210 MB, kept as a template) |
| 5. Secrets | Host-level SQL login, AOS certificates and TLS certificate per hostname, created once and reused |
| 6. Custom models | Compiled with the build's own `xppc`, from a copy of the UDE model store folder (or `-ModelSourceRoot`); their web resources (`AxResource`) are published into the WebRoot at container start. Source layout, order and logs: [docs/custom-models.md](docs/custom-models.md) |
| 7. Instance | Per-instance WebRoot (hard links + private `*.config`) and `bootstrap-manifest.json` |
| 8. Container | Process-isolated AOS; the version's packages are mounted read-only and shared, custom packages are linked in |
| 9. Database sync | Automatic when the database platform differs from the target or custom models were added (`-Sync Auto/Always/Never`) |
| 10. Health | Services, HTTPS response, storage and SQL |

Useful options: `-Version 10.0.NNNN.NN` (another installed UDE build), `-ReplaceContainer` (recreate the container,
e.g. to change `-Hostname`/`-HttpsPort`; no data lives in it), `-SecretsRoot`/`-SqlLogin` (separate certificates
and SQL login), `-Sync Never`, `-Batch Disabled` (lighter and faster, no batch jobs: [docs/performance.md](docs/performance.md)).

If a run stops midway (an error, a reboot, SQL Server or Docker stopped), run the same command again: it resumes from
a per-instance checkpoint and reuses the database, compiled models, WebRoot and container that are still valid
([docs/troubleshooting.md](docs/troubleshooting.md#a-run-stopped-midway-error-reboot-sql-server-or-docker-stopped)).

## Listing and removing instances

```powershell
.\tools\Get-D365FoInstance.ps1            # name, container state, URL, versions, database (add -Size for disk use)
.\tools\Remove-D365FoInstance.ps1 -Name customer-c -WhatIf   # what would be removed
.\tools\Remove-D365FoInstance.ps1 -Name customer-c           # asks, then removes
```

`Remove-D365FoInstance` removes the container, its storage volume, the instance folder and its database. The
database is dropped only when its name starts with `D365Exp_` and no other instance uses it; `-KeepDatabase` keeps it
anyway. The version cache, the template databases and the runtime scripts are shared and stay.

## Visual Studio extension

[`vs-extension`](vs-extension/README.md) holds *D365 FinOps on Docker Tools* for Visual Studio 2022: build in Visual Studio as
usual and what you built is deployed to the instance of the UDE's versions, without restarting Visual Studio. It adds
*Extensions > Dynamics 365 > Docker* (start/stop the environment, deploy, clean full build, create an environment with
`New-D365FoInstance.ps1`) and the *D365 Docker* panel (status, SQL Server, certificate, Batch, logs). Install the `.vsix`
attached to each [release](https://github.com/celuxcwb/D365FinOps-DevOnDocker/releases), or build it from
`vs-extension\D365FinOpsOnDockerTools.sln`.

## Documentation

| Page | What it covers |
|---|---|
| [docs/prerequisites.md](docs/prerequisites.md) | Host requirements from a standard Windows 11, and the installer |
| [docs/ude-setup.md](docs/ude-setup.md) | Connecting Visual Studio to a UDE environment, downloading its assets, what the helper downloads |
| [docs/entra-app-registration.md](docs/entra-app-registration.md) | Entra app registration, redirect URIs per instance, `config.json` |
| [docs/custom-models.md](docs/custom-models.md) | Compiling and mounting your own X++ modules |
| [docs/debugging.md](docs/debugging.md) | Attaching Visual Studio on the host to the AOS or Batch in an instance |
| [docs/performance.md](docs/performance.md) | Batch on/off, SQL Server memory, running fewer instances |
| [docs/troubleshooting.md](docs/troubleshooting.md) | Failures seen so far, their causes and fixes |

## Browser access (once per hostname, by you)

The run never changes trust stores or system files. To open `https://<hostname>:<port>/` without warnings:

```powershell
# as administrator, once
Add-Content C:\Windows\System32\drivers\etc\hosts "127.0.0.1 d365finance.ondocker.local"
# as yourself; Windows asks for confirmation (current user only)
.\tools\Register-D365FoTls.ps1 -Hostname d365finance.ondocker.local
```

The Entra app registration needs `https://<hostname>:<port>/` and `https://<hostname>:<port>/oauth` as web redirect URIs,
for every instance port. How to create it, the settings it needs and how to add the URIs of a new instance:
[docs/entra-app-registration.md](docs/entra-app-registration.md).

## Sample model and tests

`samples\metadata\D365FoDockerSample` is a minimal public model (a runnable class, a label file and an HTML
resource). Use it with `-CustomModels D365FoDockerSample -ModelSourceRoot .\samples\metadata`, or build it on its own with
`tools\Invoke-D365FoModelBuild.ps1`. Then run `?mi=SysClassRunner&cls=DockerSampleHello`.

`Invoke-Pester .\tests` (Pester 3.4+, about 30 s) checks SQL copy, ACLs, WebRoot links and the safety gate,
version resolution, run history, the sample model and that the repository holds no binaries, machine paths or secrets.

## Database and dashboard banner

Without `-SourceDatabase`, each new instance starts from Microsoft's official empty database ("Finance + Operations
(on-premises) Empty Data" in the LCS Shared Asset Library, newest at or below the application version). It is
downloaded on demand with your own LCS access (~210 MB, once), kept as a template database and copied per instance;
nothing of it is stored in this repository.

New databases also get a dashboard banner for legal entity `dat` (the same setting as Legal entities > Dashboard
image > Banner): `-Banner <png|jpg>`, or `banner` in config.json, or `<root>\branding\banner.png`, else the project banner `assets\banner.png`. `-NoBanner` keeps
the standard one. `tools\Set-D365FoBanner.ps1` applies it to an existing `D365Exp_*` database (with the AOS stopped).

## Minor updates

When the UDE moves to a new build (for example `10.0.2790.127` → `10.0.2790.135`), the next run resolves the new
build and creates its cache. Every package entry whose name, size and CRC32 equal one already cached for another
build is hard-linked from there; only the entries that changed are downloaded.

## Local layout (`C:\D365Finops`, or `$env:D365FO_ROOT`)

```
config.json                      per-machine settings (LCS project, Entra app, defaults) - never committed
history.jsonl                    every action of every run (JSON lines)
Cache\<build>\lcs\               official package entries + entries.json (name, size, CRC32)
Cache\<build>\WebRoot            release WebRoot
Cache\<build>\PackagesLocalDirectory   hard-link snapshot of the UDE packages
Cache\<build>\cache.json         source asset, bytes downloaded/reused, stage timings
Secrets\                         host-level secrets (ACL: current user, SYSTEM, Administrators)
Build\<build>\                   custom model builds and compiler logs
Instances\<name>\                WebRoot, secrets, models\active, bootstrap-manifest.json
Instances\<name>\instance\       deployment.json, status.json, history.jsonl, checkpoint.json (resume), logs\
runtime\<hash>\                  runtime scripts mounted into containers (one immutable copy per content hash)
module-build\<version>\          output of build\Build-D365FoModule.ps1
```

`status.json` holds the current step of a running command (for a tray or IDE). `history.jsonl` lines look like
`{"utc":..., "run":..., "operation":..., "step":..., "status":"started|ok|skipped|failed", "seconds":..., "data":{...}}`.
Tokens and download URLs are never written.

## config.json

```json
{
  "lcsProjectId": "<any LCS project you can access>",
  "dataverseUrl": "https://<your-ude-org>.crm.dynamics.com",
  "aadTenantId": "<tenant domain>", "aadTenantGuid": "<tenant id>",
  "aadApplicationId": "<app registration id>", "adminPrincipal": "<your UPN>",
  "hostname": "d365finance.ondocker.local", "httpsPort": 18443,
  "batch": "Enabled"
}
```

## Other scripts

- `runtime/Restart-AosWeb.ps1` — restarts IIS and the AOS app pool inside a container.
- `runtime/Invoke-SyncEngineInsideContainer.ps1` — full database sync with the platform `SyncEngine.exe`.
- `tools/Update-D365FoCache.ps1`, `tools/Resolve-D365FoVersion.ps1` — usable on their own.
- `tools/Import-D365FoDatabase.ps1` — downloads and restores the official empty (or demo) database as a template.
- `tools/Set-D365FoBanner.ps1` — sets the dashboard banner of a legal entity in a `D365Exp_*` database.
- `tools/Set-D365FoBatch.ps1` — turns the Batch service of a running instance on or off.
- `Test-D365FoPrerequisites.ps1`, `Install-D365FoPrerequisites.ps1` — host checks and setup ([docs/prerequisites.md](docs/prerequisites.md)).

## Not yet covered

- Release-update data scripts (AXUpdateInstaller) when the database platform is older than the target: only the schema is synchronized.
- WebRoot parts the official package ships elsewhere: `monaco-editor`, Commerce connector localizations.
- Importing your own `.bacpac`: restore it yourself and pass `-SourceDatabase`.
- The official empty database is published for on-premises releases, which trail the cloud ones (e.g. 10.0.48 for a
  10.0.49 UDE); the sync brings its schema to the target platform.
