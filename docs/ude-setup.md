# Connecting to a UDE environment and downloading its assets

The helper builds every instance from what your Visual Studio already has: the **unified developer experience
(UDE)** assets of a Finance and Operations version. This page covers getting them, following Microsoft's
documentation ([overview](https://learn.microsoft.com/power-platform/developer/unified-experience/finance-operations-dev-overview),
[install and configure the tools](https://learn.microsoft.com/power-platform/developer/unified-experience/finance-operations-install-config-tools)),
and what the helper downloads on its own afterwards.

## What you need

- A **developer-focused sandbox** environment in the Power Platform admin center with Finance and Operations
  (for example the *Finance* template), and the **System Administrator** role in it. Creating one needs a license
  such as Dynamics 365 Finance / Supply Chain Management, or *Operations Application Partner Sandbox* for partners,
  plus Dataverse and Operations capacity. See Microsoft's tutorial "Deploy a new environment with the ERP template".
- Visual Studio 2022 with the *.NET desktop development* workload and the *Modeling SDK*.
- **Power Platform Tools** for Visual Studio (Visual Studio Marketplace).
- At least 16 GB free on the system drive for the assets.

## 1. Connect Visual Studio and download the assets

1. In Visual Studio: **Tools > Connect to Dataverse** (downloads the assets only the first time) or
   **Tools > Download Dynamics 365 FinOps assets** (always downloads, use it after the environment was updated).
2. Sign in with your developer account and pick the environment with Finance and Operations.
3. Accept the download. With the default *Auto setup for Dynamics 365 if using Unified environment*
   (**Tools > Options > Power Platform Tools**) Visual Studio extracts the metadata, installs the Finance and
   Operations extension and creates the metadata configuration. Follow the **Output** pane; accept the elevation
   prompt at the first start after the extension is installed.

The assets land in `%LOCALAPPDATA%\Microsoft\Dynamics365\<application version>`, for example
`...\Dynamics365\10.0.2790.127`: the system metadata (`PackagesLocalDirectory`, with the compiler and the
reference packages), the cross-reference database backup, the Visual Studio extension and Trace Parser.

## 2. Configure metadata

**Extensions > Dynamics 365 > Configure Metadata** (created for you by auto setup; create or edit it by hand
otherwise):

- *Folder for your own custom metadata*: where your X++ modules are. The helper compiles custom models from here
  by default ([custom-models.md](custom-models.md)).
- *Folders for reference metadata*: must include the extracted `PackagesLocalDirectory`.
- Only one configuration is current at a time; it takes effect in new Visual Studio windows.

## 3. How the helper finds it

`New-D365FoInstance.ps1` without `-Version` uses the **current** metadata configuration, the one Visual Studio
uses (the D365 tools record it in `HKCU\Software\Microsoft\Dynamics\AX7\Development\Configurations`,
`CurrentMetadataConfig`; without it, the newest file). The configurations are the X++ configuration files in
`%LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig` (`<environment>___<version>.json`). From it:

| Value | Used for |
|---|---|
| version in the file name | application build of the instance (`-Version 10.0.NNNN.NN` picks another installed one) |
| `FrameworkDirectory` / `ReferencePackagesPaths` | the UDE packages: application modules for the container, `xppc.exe` and the platform version |
| `ModelStoreFolder` | default source of `-CustomModels` |

Nothing is copied: the version cache hard-links the UDE packages (so they must be on the same NTFS volume as
`C:\D365Finops`) and never writes to them.

`Test-D365FoPrerequisites.ps1` reports whether UDE packages are present and which version is active.

## 4. What the helper downloads itself

With `az login` (an account with LCS access) and `lcsProjectId` in `config.json`:

| What | From | How much |
|---|---|---|
| Service update / platform of the build | Developer Tools API catalog | metadata only |
| The pieces of the official application package that the UDE does not have (web root, runtime) | LCS Shared Asset Library | ~4 % of the package, read with HTTP Range; only the changed entries between builds |
| Empty database | LCS Shared Asset Library, "Finance + Operations (on-premises) Empty Data" | ~210 MB once per version line |

Everything is downloaded with your own credentials into `<root>\Cache`, verified (CRC, SHA256) and never
redistributed. Tokens stay in memory and download URLs are never written to logs.

## When the UDE environment is updated

1. **Tools > Download Dynamics 365 FinOps assets** in Visual Studio: a new `<application version>` folder and
   X++ configuration appear.
2. `New-D365FoInstance.ps1 -Name <new name>` creates an instance for the new build; the cache downloads only what
   changed. Instances of older builds keep working with their own cache.
