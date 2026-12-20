# Troubleshooting

Problems seen while validating the helper, what causes them and what the helper does about them. Every run keeps
its log in `<root>\Instances\<name>\instance\history.jsonl` and the sync logs in `instance\logs\DbSync`.

Run `.\Test-D365FoPrerequisites.ps1` first: most of these show up there as a Warn or Fail with the fix.

## "running scripts is disabled on this system" / "is not digitally signed"

Windows 11 blocks PowerShell scripts by default, and marks files of a downloaded zip as coming from the internet.
Once per user:

```powershell
Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
Get-ChildItem -Recurse | Unblock-File      # in the folder of a release zip; not needed for a git clone
```

## "az login": "No subscriptions found"

The helper needs an account with LCS access, not an Azure subscription: `az login --allow-no-subscriptions`.

## A run stopped midway (error, reboot, SQL Server or Docker stopped)

Fix the cause, then **run the same command again**, without `-ReplaceContainer`. `New-D365FoInstance.ps1` keeps a
checkpoint per instance (`<root>\Instances\<name>\instance\checkpoint.json`) and step 2 prints what it resumes:

| Step | On a new run |
|---|---|
| 3. Version cache | Files already downloaded are kept; only what is missing is downloaded |
| 4. Database | Reused. A copy that an earlier run started and did not finish is dropped (only that `D365Exp_*` database) and copied again; a restore that finished gets the rest of the step (`AUTO_CLOSE OFF`, banner) |
| 6. Custom models | Reused when the source of every module is unchanged since it was compiled; otherwise compiled again |
| 7. WebRoot | Reused when built from the same version cache and not used by another container |
| 8. Container | An existing container created by this command with the same settings is started (if stopped) and waited for; it is not recreated |
| 9. Sync | Run again when the last sync did not finish; skipped when the database and the compiled models were already synchronized |

When the existing container was created with other settings (another port, hostname, image, database or list of
models), or before checkpoints existed, the run stops at step 2 and names what differs: pass `-ReplaceContainer` to
recreate it. `-Batch` does not change a resumed container: use `tools\Set-D365FoBatch.ps1`.

## Database sync fails with "Connection Timeout Expired" / database RECOVERY_PENDING

**Symptom.** Step 9 ends with `Database sync failed`. The sync log (`syncengine-*.stdout.log`) shows
`Connection Timeout Expired`, `Login failed ... Cannot open database "D365Exp_<name>"`, and ends with
`Success: no` / `Should retry?: yes`. In SQL Server the database is `RECOVERY_PENDING` and opening it gives
error 945. The SQL Server error log shows `Failed to allocate BUFs: FAIL_BUFFER_ALLOCATION` shortly before.

**Cause.** Host memory ran out during the sync. With process isolation the AOS container, SQL Server, Visual Studio
and anything else share the host RAM, and SQL Server's default `max server memory` is unlimited. D365FO databases
(AxDB and the LCS bootstrap database) also come with `AUTO_CLOSE ON`, so SQL Server closes and reopens the database
during the long sync; a reopen without memory leaves it `RECOVERY_PENDING`.

**What the helper does.**
- The databases it creates or copies get `AUTO_CLOSE OFF`.
- `Test-D365FoPrerequisites.ps1` warns when `max server memory` is unlimited or above 60% of RAM, and
  `Install-D365FoPrerequisites.ps1` caps it when it is unlimited (a quarter of RAM, 4 to 12 GB).
- Running `New-D365FoInstance.ps1` again with the same `-Name` reuses the database and runs the sync again when
  the last one did not finish.

**Fix by hand.**

```powershell
# Cap SQL Server memory (takes effect at once, no restart). 12 GB on a 32 GB machine.
sqlcmd -S . -E -Q "EXEC sp_configure 'show advanced options',1; RECONFIGURE; EXEC sp_configure 'max server memory (MB)',12288; RECONFIGURE;"

# Bring the instance database back, check it, keep it open
sqlcmd -S . -E -Q "ALTER DATABASE [D365Exp_<name>] SET ONLINE; DBCC CHECKDB([D365Exp_<name>]) WITH NO_INFOMSGS, PHYSICAL_ONLY; ALTER DATABASE [D365Exp_<name>] SET AUTO_CLOSE OFF;"

# Resume: the same command as before (see "A run stopped midway" above)
.\New-D365FoInstance.ps1 -Name <name> -HttpsPort <port>
```

Note: once capped, `sqlservr.exe` uses little memory when idle, and Windows may trim it further, so it may not
appear among the processes using the most memory in Task Manager. That is expected: check the service instead
(`Get-Service MSSQLSERVER`).

## "Port N is reserved by Windows" when recreating an instance

**Cause.** A published container port gets a one-port entry in Windows' excluded port ranges
(`netsh int ipv4 show excludedportrange protocol=tcp`) while the container exists.

**What the helper does.** With `-ReplaceContainer`, a one-port exclusion on the port that the instance's own
container publishes is accepted; it goes away when the container is removed. A wider range (Hyper-V, WSL, VPN
clients reserve blocks of ports) still stops the run: choose another `-HttpsPort`.

## Docker is not running after a restart

Docker Desktop starts only when you sign in, and only if "Start Docker Desktop when you sign in" is on
(`Test-D365FoPrerequisites.ps1` warns otherwise). The Docker Engine service starts by itself. Containers do not
restart on their own: `docker start d365fo-<name>`.

If Windows restarts during a run, run the same command again: finished steps are reused, including the container
(see "A run stopped midway" above).

## Azurite fails to start in a new container (ENOENT on `__azurite_db_*.json~`)

Azurite saves its metadata to a `.json~` file and renames it. On a **mounted folder** (Docker named volume or bind
mount) that save fails on a new container, and Azurite exits. In the container layer it never failed. Since
2026-12-17 Azurite's data stays in the container layer (`C:\D365Storage`, not mounted). The runtime also waits until
all three services log *successfully listening* before testing the ports, and retries up to three times.

Consequence: local blob, queue and table data (attachments, DMF files) survives `docker stop/start/restart` but not
`-ReplaceContainer`.

Instances created before that date mount a `d365fo-<name>-storage` volume. They keep working once started; if one
hits the error, recreate it with `New-D365FoInstance.ps1 -ReplaceContainer` and then
`docker volume rm d365fo-<name>-storage` (its local blob data is lost).

## Sync fails with SQL error 802 ("insufficient memory available in the buffer pool")

The SQL Server cap is a maximum, not a reservation: when the machine runs out of RAM, Windows trims SQL Server far
below it (770 MB was seen) and a full sync fails after about an hour. Seen with three AOS containers and Visual
Studio running on 32 GB. Step 9 warns when less than 6 GB is free. Stop the other instances
(`docker stop d365fo-<name>`), close what you can, and run `New-D365FoInstance.ps1` again with the same name: it
sees that the last sync did not finish and runs it again.

## Batch stopped on a new instance before the sync

Normal: the database copied from the template is behind the binaries until step 9, so Batch stops with "Invalid
column name". Batch is not part of the health check; the runtime starts it again every 5 minutes, and after the sync
it stays up.

## Container "unhealthy" right after the sync

The sync restarts the AOS, and Docker's own health probe may fail meanwhile. Step 10 waits until both the direct
health check and Docker report healthy (up to 10 minutes). During the sync itself `docker ps` showing
`(unhealthy)` is expected.

## "cache.json is being used by another process"

The version cache state is written to a temporary file and moved into place, retrying for up to a minute, so a
virus scanner or indexer holding the file no longer fails the run. A WebRoot that was fully built before an
interruption is recorded instead of being rebuilt.

## SQL errors about QUOTED_IDENTIFIER (Msg 1934)

`sqlcmd` runs with `QUOTED_IDENTIFIER OFF` by default, and D365FO tables have filtered and computed-column indexes.
Scripts that write to D365FO tables must start with
`SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET CONCAT_NULL_YIELDS_NULL ON; SET ARITHABORT ON;`.
The helper's scripts do.
