# ZeffLens

Check plugin performance, memory, and what sticks around after a reload. Open with `/zefflens` or from the title screen menu.

- **Performance** scans plugins for managed work or allocations and compares frame times.
- **Memory** tracks RAM and commit. Capture the managed heap to see object sizes by plugin load.
- **Reloads** compares old and new loads. **Contexts** shows which old loads are still around.
- **Atk Addons** times callbacks. **Resources** lists hooks and KamiToolKit entries.

Use the export button in a view for its results, or `/zefflens export` for the whole report.

## Install

1. Open `/xlsettings` and add `https://raw.githubusercontent.com/Zeffuro/MyDalamudPlugins/main/repo.json` under **Custom Plugin Repositories**. If you have NativeMeters from this feed, it’s already there.
2. Install **ZeffLens** from the Plugin Installer.

## Build

Run `dotnet build ZeffLens.sln -c Release -p:Platform=x64`. Keep `profiler/` beside `ZeffLens.dll`. The helper uses x64 .NET 10.
