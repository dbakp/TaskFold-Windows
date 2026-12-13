# Distribution and releases

How a Taskfold build reaches people, and what is still missing before it feels like a mainstream Windows app.

## Version: one source

`<Version>` in `Directory.Build.props` (repository root) is the only place the version is written. The SDK derives the assembly, file
and product versions from it; the installer script takes `/DAppVersion` (it refuses to build without it); About reads the assembly.
Pushing a tag `vX.Y.Z` overrides it in CI (`-p:Version=X.Y.Z`), so a release build is always named after its tag. CI fails the build
when the version stamped into `Taskfold.exe` does not match.

## Release process

1. Bump `<Version>` in the csproj (and `src/Taskfold.WidgetProvider/Taskfold.WidgetProvider.csproj`), merge to `main`.
2. Tag the merge commit: `git tag vX.Y.Z && git push origin vX.Y.Z`.
3. The `Build` workflow tests, publishes win-x64 and win-arm64, builds the per-user installers and portable zips, runs the installer
   smoke test, writes `SHA256SUMS.txt` and creates the GitHub release with all of it attached.
4. Edit the generated release notes (they become the "what's new" text the update notice can show). Keep the release a normal
   release: drafts and pre-releases are ignored by the app's update check.
5. Submit the winget update (below).

## Updates

The running app asks `https://api.github.com/repos/dbakp/TaskFold-Windows/releases/latest` at most once a day, a minute after start,
with a generic `Taskfold-Windows` user agent and no user data. A newer release shows a quiet notice with a Download button that opens
the release page; nothing installs on its own. Switch it off with the setting `updates.autoCheck` (false). The installer upgrades in
place and asks a running copy to quit first. Never in previews, tests or the self test.

## Code signing (not set up yet)

No certificate exists, so every artifact is unsigned and Windows SmartScreen shows "unknown publisher" until the app builds
reputation. The workflow is ready: when the repository secrets exist, the steps below switch on by themselves.

| Secret | Content |
|---|---|
| `SIGN_CERT` | the code-signing `.pfx`, base64 encoded (`[Convert]::ToBase64String([IO.File]::ReadAllBytes('cert.pfx'))`) |
| `SIGN_CERT_PASSWORD` | its password |

With them, `scripts/Sign-Files.ps1` signs (SHA-256, timestamped) `Taskfold.exe` for both architectures before they are packed, the
installers after they are built, and the widgets `.msix`. Options: an OV/EV certificate from a CA (EV removes the SmartScreen warning
at once), or Azure Trusted Signing (replace the `signtool` call with its dlib arguments; no `.pfx` to guard). The widgets package must
be signed with a certificate trusted on the machine before Windows registers it (see `docs/WIDGETS.md`).

SmartScreen: until signed, users click "More info" then "Run anyway". Reputation attaches to the signing certificate and to download
volume, so sign every release with the same certificate.

## winget

1. Install `wingetcreate` (or write the manifests by hand) on your own machine; CI never installs tools.
2. For a new release: `wingetcreate update Taskfold.Taskfold --urls <x64 installer URL> <arm64 installer URL> --version X.Y.Z --submit`
   (first release: `wingetcreate new <x64 installer URL>`; package id `Taskfold.Taskfold`, installer type `inno`, scope `user`).
3. The installer hashes are in `SHA256SUMS.txt` on the release.
4. `winget-pkgs` runs validation (it installs silently with `/VERYSILENT`, scans, and may flag unsigned installers); fix and push to
   the same pull request.

## What is not done

- Code signing certificate (above). MSIX / Microsoft Store packaging for the main app.
- A Danish installer language; the installer is English only.
- In-app "Restart to update": the app only points to the release page.
