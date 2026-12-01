# Web

ColorVision marketplace web product boundary. `Frontend/` builds the React
portal and `/admin` SPA into `Frontend/dist`; `Backend/` serves the compiled
site, Flask APIs, downloads and storage/index services.

- [Local startup and NAS deployment](../docs/02-developer-guide/deployment/web.md):
  prerequisites, package creation, test promotion and recovery.
- [Web pages and documentation hosting](../docs/02-developer-guide/backend/web-pages.md):
  routes, compression, cache policy and documentation indexes.
- [Backend](../docs/02-developer-guide/backend/README.md): configuration, CLI,
  database ownership and management routes.
- [Web architecture](../docs/03-architecture/components/web.md): responsibilities,
  implemented interfaces, compatibility and build budgets.
- [Historical performance baseline](../docs/02-developer-guide/backend/performance-baseline.md):
  dated measurements and their limits.

## Run locally

Use Windows PowerShell from the repository root with working Node.js, Python
and npm. Prepare `Web/Backend/config.json`, artifact storage and the Backend
SQLite database for the intended environment before starting. `-Storage` only
overrides artifacts; it does not isolate configuration or accounts. The default
Backend host binds all interfaces.

```powershell
# May install dependencies, write build/runtime data, and open a browser.
.\Web\Run-Web.ps1
```

Existing dependencies and documentation output are reused by the local wrapper;
source changes do not necessarily refresh them. Full behavior and skip options
are described in the startup guide linked above.

## Deploy an existing NAS service

`Build-WebPackage.ps1` builds a versioned ZIP from a Web source directory. It
runs the frontend tests and build in a temporary snapshot. The ZIP carries a
source fingerprint, backend, built frontend, locked Python wheels and file
checksums. `Publish-Web.ps1` delivers the verified ZIP over SSH to the configured
Windows target and uses the NAS scheduled task to enable the release.

```powershell
$package = .\Web\Build-WebPackage.ps1
.\Web\Publish-Web.ps1 -PackagePath $package.zipPath -ExpectedSha256 $package.sha256 -Test
.\Web\Publish-Web.ps1 -PackagePath $package.zipPath -ExpectedSha256 $package.sha256
```

Publishing to an initialized target restarts the selected test or production
service. For a target still running the original ZIP installer, add
`-UpdateInstaller` on its first source-directory release. The deployment guide
covers target setup, package verification, shared data and rollback.

When this directory is delivered separately, use the matching repository's
documentation for the full procedures; relative documentation links require
that checkout.
