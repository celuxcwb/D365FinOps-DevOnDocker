# Host prerequisites

Starting point: a standard **Windows 11 Pro, Enterprise or Education, 24H2 (build 26100) or later**, x64, with no
optional features enabled. Windows Home cannot run Windows containers.

```powershell
# 1. See what is missing (no elevation, changes nothing)
.\Test-D365FoPrerequisites.ps1

# 2. Install what can be installed unattended (elevated). -PlanOnly shows the plan first.
.\Install-D365FoPrerequisites.ps1 -PlanOnly -InstallSqlServer
.\Install-D365FoPrerequisites.ps1 -InstallSqlServer -AcceptLicenses     # restart if asked, then run it again

# 3. Your own steps (below), then the full check, including a throwaway container
.\Test-D365FoPrerequisites.ps1 -Deep
```

`New-D365FoInstance.ps1` runs the same checks in its first step and stops with the fix when a required item is missing.

## What is required and why

| Area | Requirement | Why | Installed by the script |
|---|---|---|---|
| Windows | 11 Pro/Enterprise/Education 24H2+ (26100+), x64 | The base image is Server 2025 (26100) and runs with process isolation, which needs the same kernel family | no |
| Windows | .NET Framework 4.8 | X++ compiler (`xppc.exe`) on the host | built into Windows 11 |
| Hardware | 16 GB RAM minimum, 32 GB recommended | SQL Server + AOS container (+ Visual Studio) | no |
| Storage | NTFS; the helper root (`C:\D365Finops` or `D365FO_ROOT`) on the **same volume** as `%LOCALAPPDATA%`; 80 GB free recommended once Windows, Visual Studio and the UDE are in place ([disk space](#disk-space)) | The version cache hard-links UDE files, so they must share a volume | no |
| Feature | `Containers` | Windows containers | yes |
| Feature | `Microsoft-Hyper-V` (only with Docker Desktop) | Docker Desktop's Windows-containers mode | yes, when Docker Desktop is chosen or present |
| Docker | A Windows-containers engine: **Docker Engine** service (default) or Docker Desktop in Windows-containers mode; your account in `docker-users` | Runs the AOS containers | yes (`-DockerEngine DockerCE` or `DockerDesktop`) |
| Azure CLI | `az`, signed in (`az login --allow-no-subscriptions`) with an account that has LCS access | Tokens for the official downloads (LCS Shared Asset Library, Developer Tools API) | installs `az`; sign-in is yours |
| SQL Server | 2019/2022/2025 **Developer** (not Express), default instance `MSSQLSERVER`, you as sysadmin, mixed-mode authentication, TCP 1433, inbound 1433 allowed from the container network, `max server memory` capped (a quarter of RAM, 4–12 GB) | Instance databases live on the host; containers sign in with a SQL login through the host address. Uncapped, SQL Server takes the RAM the containers need and a sync can fail (see [troubleshooting](troubleshooting.md)) | `-InstallSqlServer` installs 2022 Developer; configures mode, TCP, the firewall rule and the memory cap (only when unlimited) on any default instance |
| SQL tools | `sqlcmd` (ODBC, validated with version 15 on ODBC Driver 17) | Database copy, login mapping, checks | yes, when missing |
| UDE | Visual Studio 2022 + Power Platform Tools, UDE packages deployed once under `%LOCALAPPDATA%\Microsoft\Dynamics365\<version>` | They are the application packages of the containers and give the compiler | **no** (needs your Dataverse environment) |
| Database | Nothing by default: the official empty database is downloaded from the LCS Shared Asset Library ("Finance + Operations (on-premises) Empty Data"). Optionally your own database (`-SourceDatabase`) | Each instance gets an isolated `D365Exp_*` copy | downloaded by `New-D365FoInstance.ps1` |
| Config | `config.json`: `lcsProjectId`, `aadTenantId`, `aadTenantGuid`, `aadApplicationId`, `adminPrincipal` | LCS downloads and Entra sign-in to the AOS | **no** |
| Browser | `127.0.0.1 <hostname>` in the hosts file; TLS certificate trusted with `tools\Register-D365FoTls.ps1` | Opening the instance URL without warnings | hosts entry yes; trust is yours (Windows asks you) |

The helper itself (`New-D365FoInstance.ps1` and the tools) runs **without elevation** once the above is in place.

Windows 11 does not run downloaded scripts by default. Once per user: `Set-ExecutionPolicy -Scope CurrentUser
RemoteSigned`; for a release zip, also `Get-ChildItem -Recurse | Unblock-File` in the extracted folder.

`az login --allow-no-subscriptions`: the account needs LCS access, not an Azure subscription; without the switch,
`az login` fails for an account that has none.

## Disk space

Measured with one 10.0.2790.x version and one instance:

| What | Size |
|---|---|
| Windows 11 24H2 with updates and page file | ~35 GB |
| Visual Studio 2022 with the workloads and its package cache | ~16 GB |
| UDE assets of one version (`%LOCALAPPDATA%\Microsoft\Dynamics365\<version>`) | ~22 GB, plus ~10 GB while they download |
| Docker: Windows Server Core and the `d365fo-base` image | ~10 GB |
| SQL Server Developer, SQL tools, Azure CLI | ~3 GB |
| Version cache (`<root>\Cache\<version>`): only the downloaded entries take space, the rest are hard links to the UDE | ~2 GB |
| Downloads (empty database backup) | ~4 GB |
| Databases: template, instance copy, log growth during a sync | 6–8 GB |
| Instance folder (WebRoot links, models, logs) | ~1.5 GB |

About 100 GB in all: plan **120 GB** on a fresh machine, **150 GB** for a new VM. Each further UDE version adds
about 25 GB, each further instance of a cached version about 4 GB.

## How the installer works

- Every step checks first and skips what is in place, so you can run it again after a restart.
- Each installer is downloaded from the vendor's official URL into its own temporary folder and verified before it
  runs: Authenticode signature (Microsoft Corporation, Docker Inc) or the SHA256 published next to the file
  (Docker Engine static binaries). The temporary folder is removed at the end.
- License terms: SQL Server Developer, ODBC Driver 17, the SQL Server command-line utilities and Docker Desktop are
  only installed with `-AcceptLicenses`, which states that you accept them. Without it those steps are listed and
  skipped. Azure CLI (MIT) and Docker Engine (Apache 2.0) need no switch.
- SQL Server setup gets a random `sa` password that is not stored anywhere; the helper uses Windows authentication
  and creates its own SQL login on first use.
- Docker Engine vs Docker Desktop: Docker Engine needs no Hyper-V and has no subscription terms; Docker Desktop is
  fine if you already use it (its subscription terms apply to larger companies). The helper finds either one.
- `-User DOMAIN\name` when the elevated session runs under a different account than the developer's.

## After a restart

Docker Desktop must be running (enable "Start Docker Desktop when you sign in"); the Docker Engine service starts
by itself. Containers do not restart on their own: `docker start d365fo-<name>`.

## Not validated yet

- The installer's install paths ran only in plan mode on a machine that already had everything; a clean-machine run
  is the next validation cycle.
- The Go-based `sqlcmd` (winget `Microsoft.Sqlcmd`) is not validated; the validator warns when it is the one on PATH.
