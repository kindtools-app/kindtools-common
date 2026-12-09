# Kindtools Common

Shared code of the Kindtools Windows apps (Quick Pair, Volume Leveler, …). Each app includes this repository as a
git submodule in `external/kindtools-common` and references the projects it needs:

| Project | Target | Contents |
|---|---|---|
| `Kindtools.Common` | `net10.0` | `KindtoolsLinks`, `AppEdition`, `IStartupRegistration`, update check (`Updates/UpdateChecker`), data folder (`Storage/DataLocation`), `Storage/AtomicFile`, `Logging/FileLog` |
| `Kindtools.Common.Windows` | `net10.0-windows10.0.19041.0` | `PackageInfo` (MSIX), `Startup/RunKeyStartupRegistration`, `Startup/PackagedStartupRegistration`, `SingleInstance`, `Shell` |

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

License: PolyForm Strict 1.0.0 (see LICENSE), like the apps.
