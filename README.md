# Kindtools Common

Shared code of the Kindtools Windows apps (Quick Pair, Volume Leveler, …). Each app includes this repository as a
git submodule in `external/kindtools-common` and references the projects it needs:

| Project | Target | Contents |
|---|---|---|
| `Kindtools.Common` | `net10.0` | `KindtoolsLinks`, `AppEdition`, `IStartupRegistration`, update check (`Updates/UpdateChecker`), data folder (`Storage/DataLocation`), `Storage/AtomicFile`, `Logging/FileLog` |
| `Kindtools.Common.Windows` | `net10.0-windows10.0.19041.0` | `PackageInfo` (MSIX), `Startup/RunKeyStartupRegistration`, `Startup/PackagedStartupRegistration`, `SingleInstance`, `Shell`, `SecurePipes` |

`Kindtools.Common/Interop` holds the local pipe protocol between the apps (v1: Volume Leveler's read-only status for
Quick Pair); `SecurePipes` adds the Windows checks (current user and session only, no network, verified server exe).

Rules:

- Nothing app-specific here: names, registry values, event names, texts and repository names are passed in by the app.
- Texts stay in each app; the startup classes ask for keys `Error_Startup`, `Startup_TaskMissing`, `Startup_ByPolicy`
  and `Startup_DisabledByUser`.
- A change here is a change for every app: run `dotnet test tests/Kindtools.Common.Tests`, then update the submodule
  in each app and run its tests.

```
git submodule update --init          # after cloning an app
git submodule update --remote        # take the latest common code into an app
```

## Naming (all Kindtools apps)

Full name **"Kindtools <App>"** where Windows lists the app among others or where it introduces itself:

- Store listing, MSIX `DisplayName` (Start menu, Settings → Apps), startup task (Task Manager → Startup apps);
- exe `AssemblyTitle` / `Product` (file properties, "Open with", notification-area settings);
- About window heading and the version line in Settings ("Kindtools Quick Pair 1.5.0");
- the first mention of another Kindtools app in a setting ("Show apps from Kindtools Volume Leveler").

Short name **"<App>"** everywhere inside the app: window titles, tray tooltip, tray menu, balloons, errors, hints and
links to the other app ("Open Volume Leveler"). Never shorten further ("Leveler") in user-visible text.

Technical ids never change, even after a rename, or users lose settings: exe name, Run value, StartupTask id, mutex and
event names, data folder, environment variable (`DeviceTray`, `DEVICETRAY_DATA`, `VolumeLeveler`, …).

License: PolyForm Strict 1.0.0 (see LICENSE), like the apps.
