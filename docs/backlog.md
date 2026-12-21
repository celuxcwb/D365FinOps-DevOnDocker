# Backlog

Open work on the helper (scripts and PowerShell module). The Visual Studio extension keeps its own list in
[vs-extension/README.md](../vs-extension/README.md). Suggested order: 1, then 3, then 2.

## Next release

1. **Release v0.4.1-alpha.** The `v0.4.0-alpha` tag went to the extension (0.8.0). Release the resume
   checkpoints and the `D365FinOps.DevOnDocker` module 0.4.1 (version follows the release) with the scripts zip,
   the `.nupkg` and `SHA256SUMS.txt`.
2. **PowerShell Gallery: done** (0.4.1, 2026-12-21). `Install-Module D365FinOps.DevOnDocker` installs it; each
   new version is published by the maintainer with their own API key and can only be unlisted, never replaced.

## Validation still missing

3. **Clean machine run:** Windows 11 with no optional features, from `Test-D365FoPrerequisites` to the first
   healthy instance.
   Done on this machine with an empty `D365FO_ROOT` (2026-12-20): official empty database, version cache from
   LCS (264 MB of 5.94 GB), new secrets and a full sync, healthy in 66 min. Base image and host prerequisites were
   reused, so a clean machine is still needed.
4. **Resume paths not exercised yet:** dropping a database copy that stopped midway, resuming with custom models,
   and a container that never becomes healthy.
5. **Real installs:** `Install-D365FoVsExtension` downloading and installing a release (needs the repository to be
   public). `Install-Module` from the Gallery is verified.

## User experience

6. **`Rename-D365FoInstance`.** `Get-D365FoInstance` and `Remove-D365FoInstance` exist; renaming does not. The
   name is in the container, the folder, the volume and the bind mounts, so a rename recreates the container. The
   extension's display names may be enough; decide after they ship.
7. **Read settings from the environment.** Take the tenant, admin user and module exclusions from `az` and the
   UDE's XPPConfig instead of asking for them.
8. **Custom code cache.** Reduce the chance of a stale build reaching an instance (compiled models reused after
   the sources changed outside the recorded fingerprint).
9. **Helper path for the extension.** The extension looks for the scripts in fixed clone locations; installed as
    a module they live in a versioned folder. The extension should ask `Get-D365FoHelperPath`.

## Project engineering

10. **CI on GitHub Actions:** Pester, the public repository hygiene checks and the module build on every push.
11. **Release script:** tag, scripts zip, `.vsix`, `.nupkg`, hashes and release notes in one command.

## Manual steps for maintainers

- Register the redirect URI of each new port (`https://<host>:<port>/`) in the Entra app registration; see
  [entra-app-registration.md](entra-app-registration.md).
- Keep the repository public before announcing a release: the site (GitHub Pages) and the release downloads are
  not reachable while it is private.
