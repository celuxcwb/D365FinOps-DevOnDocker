# escape=`
# Generic D365FO container base: Windows Server Core + IIS/WCF + VC++ + ODBC 17 + Azurite (npm).
# Contains no Dynamics 365 binaries. The D365 runtime is mounted from the user's local cache.
ARG SERVERCORE=mcr.microsoft.com/windows/servercore:ltsc2025@sha256:a43c2d41a3d6e940dec865731e2f5db5c3e03f705f5300ef0b5817d3e01ecfb1
FROM ${SERVERCORE}
SHELL ["powershell.exe", "-NoProfile", "-Command", "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue';"]

RUN foreach ($feature in @('IIS-WebServerRole','IIS-WebServer','IIS-DefaultDocument','IIS-StaticContent','IIS-HttpErrors','IIS-ASPNET45','IIS-NetFxExtensibility45','IIS-ISAPIExtensions','IIS-ISAPIFilter','IIS-HttpLogging','IIS-RequestFiltering','IIS-WindowsAuthentication','WCF-HTTP-Activation45')) { `
      dism.exe /Online /Enable-Feature /FeatureName:$feature /All /NoRestart | Out-Null; `
      if ($LASTEXITCODE -notin 0,3010) { throw "DISM failed: $feature ($LASTEXITCODE)" } `
    }; `
    New-Item -ItemType Directory -Force C:/D365Container,C:/D365Logs,C:/D365Storage,C:/D365Secrets,C:/AOSService,C:/D365Tools | Out-Null

COPY downloads/ C:/D365Prerequisites/
COPY Install-BasePrerequisites.ps1 C:/D365Container/Install-BasePrerequisites.ps1
RUN ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "C:\\D365Container\\Install-BasePrerequisites.ps1"]

ENV D365_AZURITE_EXE="C:\D365Tools\node\node.exe" `
    D365_AZURITE_SCRIPT="C:\D365Tools\azurite\node_modules\azurite\dist\src\azurite.js" `
    D365_WEB_ROOT="C:\AOSService\WebRoot" `
    D365_PACKAGES_ROOT="C:\AOSService\PackagesLocalDirectory"

ARG RECIPE_SHA256=unknown
LABEL org.opencontainers.image.title="d365fo-base" `
      org.opencontainers.image.licenses="MIT" `
      org.opencontainers.image.description="Generic base for local D365FO development containers. Contains no Dynamics 365 binaries." `
      com.d365fo.recipe.sha256=${RECIPE_SHA256}
