# Faster and lighter instances

An instance shares the host's memory and CPU with SQL Server, Visual Studio and your other instances (process
isolation). Most slowness comes from memory pressure. In order of effect:

## Batch

Each instance runs the Batch service (`Batch.exe`) next to the AOS. It loads the full application metadata and
keeps it in memory even when no batch job runs: about **1.5 GB** per instance (measured on an empty database,
10.0.2790.127). It is also restarted with the AOS after a deploy or a sync and competes with it while both warm up.

For development you rarely need it. Turn it off when you do not run batch jobs:

```powershell
# a running instance, no recreation (takes effect at once)
.\tools\Set-D365FoBatch.ps1 -Name <name> -State Disabled
# and back on
.\tools\Set-D365FoBatch.ps1 -Name <name> -State Enabled

# at creation (or with -ReplaceContainer)
.\New-D365FoInstance.ps1 -Name <name> -Batch Disabled
```

Or `"batch": "Disabled"` in `config.json` as the default for new instances.

What it does: stops `Batch.exe` and sets the `DynamicsAxBatch` service to *Disabled* in the container. That setting
lives in the container, so it stays off after `docker restart`, after a database sync and after a deploy from the
Visual Studio extension (version 0.2.1 or later leaves a disabled Batch off). The health check treats a
disabled Batch as intended. Recreating the container (`-ReplaceContainer`) applies `-Batch` again, `Enabled` unless
you pass `Disabled` or set it in `config.json`.

With Batch off, **batch jobs do not run**: anything scheduled or sent to batch waits (workflow processing, alerts,
recurring integrations, data management jobs run in batch, posting with *Batch processing* on). Run such tasks
interactively (clear *Batch processing* in their dialog), or turn Batch on while you need it.

### From Visual Studio

With the companion extension (0.2.1 or later): **Extensions > Dynamics 365 > Docker > D365 Docker Panel** (also *View > Other Windows*), line **Batch** under *Deploys to*.
It shows *On* or *Off* for the container your builds deploy to, with **Turn off** / **Turn on** next to it. The
change is immediate and does not restart the AOS; progress shows in the status bar and the *D365 FinOps on Docker*
Output pane. It does exactly what `tools\Set-D365FoBatch.ps1` does, so both can be mixed.

## SQL Server memory

SQL Server takes all the memory it can by default. Cap it (a quarter of RAM, 4 to 12 GB); `Install-D365FoPrerequisites.ps1`
does it when the cap is unlimited and `Test-D365FoPrerequisites.ps1` warns otherwise. Without the cap a long sync
can fail ([troubleshooting.md](troubleshooting.md)).

## One instance running at a time

Each running instance holds about 2 GB for the AOS, plus 1.5 GB with Batch. Stop the ones you are not using; they
keep their state (database, models, settings):

```powershell
docker stop d365fo-<name>
docker start d365fo-<name>     # healthy again in about 4 minutes
```

## Database sync

The longest step. `-Sync Auto` (default) runs it only when the platform changed, custom models were built or the
last sync did not finish. `-Sync Never` skips it when you know the schema did not change.

## Disk

Keep the helper root, the UDE packages and SQL Server data on an SSD. The version cache and instance web roots
are hard links: a second instance of the same build costs almost no disk.
