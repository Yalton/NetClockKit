# NetClockKit

Shared conventions (`base`, `game-kit`), git authority, and the verify command are declared in `.fleet.json` and auto-loaded by the global `SessionStart` hook.

- See [README.md](README.md) for architecture, setup, API, and porting caveats.
- Run the paired demo smoke gate (`cd ../NetClockKit.demo && dotnet build && godot --headless --path . -- --smoke`) and the umbrella `tools/verify-library.sh` before landing.
