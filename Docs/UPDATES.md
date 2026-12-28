# Updating the Windows program from inside it

File / Application Menu › **Check for Updates** (fork only). Nothing happens by itself: the program looks
on GitHub only when the button is pressed.

## What the operator sees

1. Press **Check for Updates**. The host asks GitHub for two releases of the repository: **Beta** (tag `beta`,
   rebuilt from the default branch) and **Stable** (tag `stable`, published on purpose).
2. Each is shown as *newer*, *the version you have*, *older than yours*, *a different build*, or *nothing
   published yet*. A **Stable** nobody has published stays "nothing published yet".
3. **Update to this Beta/Stable version** on a newer (or different) one. A question is asked first. The
   program downloads the file, checks it, closes (saving as the X does) and opens again as the new version.

It is refused with AutoSteer on, from a screen that does not hold control, and anywhere but the Windows
program window (the daemon, the service, Android, iOS and the Linux and macOS launchers have no way to close
and reopen themselves, so the page says to update by hand).

## How it works (`Shared/AgOpenWeb.Services/Update`)

- `UpdateRules` (pure): the channel tags, the commit a build was made from (`AssemblyInformationalVersion`
  `26.7.1+<hash>`), how GitHub's compare answer reads (`ahead` = the release is newer), the release's Windows file
  and its SHA-256 (the `digest` GitHub keeps for each file; a release without one is **never offered**), and the safe
  unpack (the zip's own folder taken off; a path that climbs out of the folder, or a zip without
  `AgOpenWeb.Desktop.exe`, is refused).
- `UpdateService`: the checks and the download (progress is polled by the page from `GET /update/status`;
  `POST /update/check` and `POST /update/install?channel=` need the screen holding control). Files go to
  `Documents\AgOpenWeb\Updates\`. After the download matches its fingerprint and unpacks, it writes the helper and
  starts it, then asks the window to close (`ExitHandler`, set by `WebViewLauncher`).
- `UpdateScript` (PowerShell, which Windows 10 and 11 have): waits for the program to end; copies the program's whole folder to
  `<program folder>.previous`; lays the new files over it (nothing else in the folder is deleted); starts the new
  program and waits up to 40 s for its page on the web port; if anything fails it puts the backup back
  (`robocopy /MIR`) and starts the old program. Its log is `Documents\AgOpenWeb\Updates\update.log`.
- Fields, jobs, vehicles, tools and settings live in `Documents\AgOpenWeb`, outside the program folder, so they are
  not touched.

## Publishing the two channels

- Beta: Actions › Build Deployment Bundles › Run workflow › `publish = beta` (as before).
- Stable: the same with `publish = stable`, started on the branch or tag that holds the build you tested. It reuses
  the one `stable` release (the old one is deleted first), and it is the only way a Stable appears.

## Not done

- No signing: Windows may show its "unknown publisher" notice for a program with no signature, as it does for the
  zip downloaded by hand; a program that downloads the file itself usually shows none. A signing certificate would
  remove it for good.
- No downgrade offer: a release this build already contains is shown as "older" with no button.
- Only the release's commit and file fingerprint are checked; the repository is trusted as the source.
- The helper script was written and reviewed but could not be run on Windows from the build machine; the service,
  the rules and the page are tested (`Tests/AgOpenWeb.Services.Tests/Update`). Try it once on the real PC with a
  beta newer than the installed one before relying on it.

## Android

On the Android app the check works the same, but the app installs nothing itself: **Update** opens the GitHub release page of the chosen channel in the phone's browser. The person downloads `agopenweb-android-small.apk` (or `agopenweb-android.apk`, any device) from that page, then taps the file and Install.
The first time, Android asks to allow the browser to install apps. The new version must be signed with the same
key as the one installed, which the release builds are. The app asks for no permission to install apps: an
earlier build that did (and installed the file itself) made Google's Play Protect warn "this app may be harmful"
(17 Dec 2026), and the manifest change was the only difference between the two builds. Untested on a real phone.
