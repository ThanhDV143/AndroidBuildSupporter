# Android Build Supporter

An Android build window for Unity: the settings you edit most in one place, QA and release builds, then install, upload and report.

- **Settings**: app identity, version, icon, orientation, API levels, scripting backend, architectures, stripping, define symbols and signing, read from and written to Unity's own settings.
- **Build QA**: an APK with every scripting define symbol.
- **Build release**: an AAB without the symbols you list, then a universal APK made from that AAB with bundletool.
- **After a build**: install and open the APK with adb (USB or Wi-Fi), upload to Google Drive, report to Discord.
- **Changelog**: an English changelog written by an AI from the code diffs, reviewed before each build and attached to the Discord message.
- **History**: the last 100 builds of this machine, to install, upload or report one again.
- **Checks before Unity starts building**: keystore passwords, version code, package name, backend and architectures.

## Installation

Requires Unity 2022.3 or newer and the Android Build Support module.

- **Git URL** (*Package Manager → + → Add package from git URL*):
  `https://github.com/ThanhDV143/AndroidBuildSupporter.git?path=/Packages/thanhdv.androidbuildsupporter`
- **Scoped registry** (*Project Settings → Package Manager*): name `ThanhDVs`, URL `https://upm.thanhdv.com`, scope `thanhdv`; then add `thanhdv.androidbuildsupporter` by name.

Open the window from *Tools → ThanhDV → Android Build Supporter*.

## Where settings live

Each label has a coloured dot:

| Dot | Saved in | Committed |
|---|---|---|
| Blue | Unity's own settings (Player Settings, Build Settings) | Yes |
| Grey | `ProjectSettings/ThanhDV.AndroidBuildSupporter.asset` | Yes |
| Orange | `UserSettings/ThanhDV.AndroidBuildSupporter.asset` | No |

Opening the window never changes Unity's settings; only your edits and a build do.

Secrets (keystore passwords, Google client secret and sign-in, Discord webhook, AI API key) are saved as plain text in `UserSettings/`, which Unity's `.gitignore` template ignores. The window warns when git does not ignore that file.

## Version code

Each version part after the first takes 2 digits, then a 2-digit build number: `1.2.3` build 0 is `1020300`, `1.11` build 3 is `11103`.

- *Version parts* (App tab, 3 by default) is fixed per project. Every part after the first must be 0–99 without a leading zero.
- The build number goes up after every successful build and restarts at 00 for a new version. *Bundle version code* in the App tab shows the code the next build uses.
- In a git repository the code comes from the build tags. A successful build tags the commit it was built from (`qa/1.0.0-1000009`, `release/…`); the next build takes the highest of the code after the last tag, the version's build 00 and the code after Player Settings' one. A failed build has no tag, so its code is used again. The build tags of the remote are fetched before each build, so two machines do not take the same code.
- Player Settings only holds the code while a build runs, then gets its own value back: a build leaves nothing to commit. Its value only matters for a project with codes already on Google Play and no tag yet: the first tagged build goes above it.
- A version lower than the last tagged build, or with all 100 build numbers used, stops the build: raise the version.
- Outside a git repository the code is stored in Player Settings: a successful build stores the next one, and changing the version back and forth without building changes nothing.

## Release builds

- *Symbols to remove* (Build tab) are removed from Player Settings and, on Unity 6, from the active Build Profile, then restored after the build even when it fails.
- A release build fails if an assembly listed in *Forbidden assemblies* is compiled into it.
- The keystore and both passwords are checked with keytool as you enter them and again before every build, so a wrong password stops the build at once.

## After a build

Four switches above the build buttons turn each step on. A switch checks its setup when it is turned on and turns itself off, saying why, when something is missing.

- **Install & run**: installs the APK on the device chosen in the Build tab with the adb of the Editor's Android SDK, then opens the app. When no device is connected, the switch turns itself off when the window opens or gets focus, or when a build button is pressed: that build does not start, press the button again to build without installing. Install problems are reported as warnings and never fail the build.
- **Upload to Drive**: uploads the files ticked in the Distribution tab.
- **Notify Discord**: posts the result to the webhook in the Distribution tab.
- **Attach changelog**: a build button first opens the changelog review (see [Changelog](#changelog)); the reviewed changelog goes into the Discord message, the history and the build's tag.

### Installing over Wi-Fi

The device and the computer must be on the same network.

- **Android 11+**: on the device open *Developer options → Wireless debugging → Pair device with pairing code*. Enter that IP:port and code next to *Pair*, then enter the IP:port shown on the Wireless debugging screen as *Device address* and press **Connect**.
- **Any version**: plug the device in by USB, select it as the device, then press **Switch selected USB device to Wi-Fi** (runs `adb tcpip 5555` and connects). The cable can then be unplugged.

The last address is reconnected automatically before each install.

### Google Drive

1. In [Google Cloud Console](https://console.cloud.google.com/), create a project and enable the **Google Drive API**.
2. Configure the OAuth consent screen (External) and **publish it** (*In production*). Apps left in *Testing* get sign-ins that expire after 7 days.
3. Create an OAuth client ID of type **Desktop app**.
4. Enter its Client ID and Client secret in the Distribution tab and press **Sign in**. The window then shows the account's name and email.

Files are uploaded to *Subfolder* (`Builds/{version}` by default, folders are created as needed) and shared as "anyone with the link can view". *Copy links* copies them as `[file name](link)`. Where *Subfolder* starts:

- **Project folder empty**: in My Drive. The tool only asks for the `drive.file` scope, so it sees nothing on Drive but the folders and files it created.
- **Project folder set**: inside the folder whose link is pasted there (*Share → Copy link*), for example the folder a manager created for the project and shared with the team, also on a shared drive. The setting is committed, so the whole team uploads to the same folder. The account needs Editor access to it.
  Opening a folder the tool did not create needs the full `drive` scope, so after setting a project folder press **Sign in again**. Google treats `drive` as a restricted scope: until the OAuth app is verified by Google, sign-in shows an "unverified app" warning and the app is limited to a small number of users, which is fine for a team. If the shared drive forbids public links, the files stay reachable by everyone with access to the folder and the build reports a warning.

### Discord

Create a webhook in the channel settings (*Integrations → Webhooks*) and paste its URL. Every build message mentions the users in *Mention* (Discord user IDs separated by commas: *Settings → Advanced → Developer Mode*, then right-click a user → *Copy User ID*), and failed builds attach the build log.

## Changelog

Needs git on the PATH and a project in a git repository with at least one commit.

### Changelog AI (Distribution tab)

The base URL (for example `https://api.example.com/v1`) and model of any OpenAI-compatible chat completions API are committed, so the team shares them; each machine enters its own API key, or sets the `ABS_LLM_API_KEY` environment variable (build machines). The base URL must be `https://`, or `http://` on localhost. *Choose* lists the models the key can use (`GET /models`) in a searchable drop-down; when the server does not list them, type the name. Without an AI writer the changelog lists the commit messages.

### Review before each build

With *Attach changelog* on, *Build QA* and *Build release* open a review window instead of building at once:

- **Uncommitted changes** (`.meta` files not listed): type a message and *Commit* to have them in the changelog (saves open scenes and assets, then `git add -A`). Left uncommitted, they are built but not in the changelog, and the build says how many.
- **Changelog**: written for this build, then editable. *Regenerate* reads every commit again.
- **Build** uses the text as it is; **Build without changelog** attaches none. Closing the window, or a build stopped by its checks, keeps the text until HEAD moves.

Without the switch, a build button builds at once with no changelog.

### What it covers

Each successful build is tagged in git (`qa/1.0.0-1000009`, `release/1.0.0-1000012`) with its reviewed changelog as the tag message, so the team shares them:

- **QA**: the commits since the last QA tag in HEAD's history.
- **Release**: the reviewed changelogs of the QA tags since the last release tag, plus the commits no reviewed changelog covers (after the last QA build, or of a QA build made without one), merged into one: a feature added then fixed is one *Added* entry, a change undone leaves none. Without QA builds in between, the commits since the last release are read.
- **First build**: with no QA tag, or no release tag, the changelog is *First QA build.* or *First release build.*, without reading anything.
- Tags only count in the history they are on: QA builds of a branch not merged are not in a release of another.

The first tagged build turns on `push.followTags` in the repository (unless set), so pushing a branch also pushes the build tags on it, and a pull brings them to the team. Nothing is pushed by the tool.

### How it is written

- Commit messages are often vague, so the AI reads each commit's file list and the diff of its code files (`.cs`, shaders, `.json`, …); scenes, prefabs and art are listed by name only. Entries citing files the commit did not change are dropped.
- Each commit is summarised once and cached in `Library/ThanhDV.AndroidBuildSupporter/Changelog`, which is reused when a review is opened again.
- A long list is merged into a short one with Added, Fixed and Changed; an entry the AI neither merges nor drops on purpose is kept, so none is lost silently. At most the newest 300 commits are read.

## History

The History tab lists the last 100 builds made on this machine, newest first; click *Last* in the footer to open the latest one. Filter by QA or release, failed builds only, or version.

Open a build to see its files, links, warnings, error, the slowest build steps, its commit and changelog, and to:

- **Install again**: install its APK on the device chosen in the Build tab, for example to go back to an older version.
- **Upload again**: upload the files that have no Drive link yet, after a failed upload.
- **Send to Discord**: post its result again.
- **Copy links**, **Open log** (failed builds), **Remove** (optionally deleting its files).

The history is saved in `UserSettings/ThanhDV.AndroidBuildSupporter.History.asset` and logs of failed builds in `Library/ThanhDV.AndroidBuildSupporter/Logs`, both on this machine only: the team shares builds through Drive and Discord.

## License

MIT.
