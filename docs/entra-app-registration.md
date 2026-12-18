# Entra ID app registration and environment settings

The AOS in the container signs users in with Microsoft Entra ID (WS-Federation), like a cloud-hosted environment.
It needs one app registration in your tenant. One registration serves all your instances; each instance URL
(hostname + port) is added to it as a redirect URI.

You do these steps yourself: the helper never changes your tenant.

## 1. Create the app registration (once)

Settings that are known to work:

| Setting | Value |
|---|---|
| Supported account types | **Single tenant** (accounts in this organizational directory only) |
| Platform | **Web** |
| Redirect URIs | `https://<hostname>:<port>/` **and** `https://<hostname>:<port>/oauth`, for every instance (see 2) |
| Implicit grant (access / ID tokens) | off |
| Client secret / certificate | none: the AOS only uses the app as the sign-in realm |
| Application ID URI | not needed: the realm is `spn:<application id>`, set by the helper |
| API permissions | Microsoft Graph, delegated `User.Read` (the default) |
| Enterprise application: Assignment required | off, or on and assign the users who may sign in |

Portal: **Entra ID > App registrations > New registration**, name it (for example `D365FO on Docker`), choose
*Single tenant*, platform *Web*, redirect URI `https://d365finance.ondocker.local:18443/`, then add the `/oauth` one
under **Authentication**.

Or with Azure CLI (needs permission to create apps in your tenant):

```powershell
$app = az ad app create --display-name "D365FO on Docker" --sign-in-audience AzureADMyOrg `
    --web-redirect-uris "https://d365finance.ondocker.local:18443/" "https://d365finance.ondocker.local:18443/oauth" | ConvertFrom-Json
az ad sp create --id $app.appId | Out-Null
$app.appId     # -> aadApplicationId in config.json
```

## 2. Add the redirect URIs of each new instance

Every instance URL needs its pair of redirect URIs. Without them the sign-in stops at Microsoft's page with
**AADSTS50011** (*the redirect URI ... does not match*). `Test-D365FoPrerequisites.ps1 -HttpsPort <port>` checks
it, and `New-D365FoInstance.ps1` warns in its first step.

`az ad app update --web-redirect-uris` replaces the whole list, so add to the current one:

```powershell
$appId = "<application id>"; $base = "https://d365finance.ondocker.local:23449"
$uris = @(az ad app show --id $appId --query web.redirectUris -o json | ConvertFrom-Json) + "$base/", "$base/oauth" | Select-Object -Unique
az ad app update --id $appId --web-redirect-uris @uris
```

Remove the pairs of instances you no longer use the same way.

## 3. config.json

`<root>\config.json` (default root `C:\D365Finops`; it is never part of the repository):

| Key | What | Where to find it |
|---|---|---|
| `lcsProjectId` | LCS project used for the official downloads | the number in your LCS project URL (`lcs.dynamics.com/V2/ProjectHome/<id>`) |
| `aadTenantId` | tenant domain, e.g. `contoso.onmicrosoft.com` | `az account show --query tenantDefaultDomain -o tsv` |
| `aadTenantGuid` | tenant id | `az account show --query tenantId -o tsv` |
| `aadApplicationId` | application (client) id of the registration above | step 1 |
| `adminPrincipal` | your sign-in name (UPN): becomes the D365FO `Admin` user | `az account show --query user.name -o tsv` |
| `hostname`, `httpsPort` | default instance URL | optional; defaults `d365finance.ondocker.local`, `18443` |

## 4. On this machine, per hostname

- `127.0.0.1 <hostname>` in `C:\Windows\System32\drivers\etc\hosts` (`Install-D365FoPrerequisites.ps1` adds it).
- Trust the instance TLS certificate for your user: `tools\Register-D365FoTls.ps1 -Hostname <hostname>`
  (Windows asks you to confirm). The certificate is created per hostname by the first instance and reused.

## Nuances

- **One port per instance.** Instances share the hostname and differ by port, so each one needs its own redirect
  URI pair. A port reserved by Windows (Hyper-V, WSL and VPN clients reserve ranges) cannot be used: the helper
  checks `netsh int ipv4 show excludedportrange protocol=tcp`.
- **Sign in with the admin account first.** `adminPrincipal` is written to the AOS settings at every container
  start; use that account for the first sign-in, then add other users in *System administration > Users*.
- **Official empty database.** Its `Admin` user comes unmapped from any tenant; mapping it to `adminPrincipal`
  on first start is still being validated. If sign-in says the user is not set up, report it with the run log.
- **Other tenant than your UDE.** The instance can use any tenant where you can create the app registration; it
  does not have to be the tenant of your Dataverse/UDE environment. `az login` must use an account with LCS access
  for the downloads.
- **Conditional Access** policies of your tenant apply to this sign-in like to any other app (for example
  compliant device or MFA).
