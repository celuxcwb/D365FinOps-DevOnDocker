# D365FinOps-DevOnDocker

![D365FinOps-DevOnDocker](assets/banner.png)

Local Dynamics 365 Finance & Operations AOS containers for developers, built from official sources and the
active Unified Developer Experience (UDE). MIT licensed. **No Microsoft binaries are shipped here**: the
runtime is downloaded or linked on your machine, from your own entitlements.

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
Instances\<name>\instance\       deployment.json, status.json, history.jsonl, logs\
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
