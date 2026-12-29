# AI Skill: `rimworld-modding`

`rimworld-modding/SKILL.md` is a self-contained Agent Skill for AI clients using the rimcp_v3 knowledge base to write RimWorld 1.7+ mods in hybrid mode (RimWorld/UnityStubs APIs by default, direct Waylith engine APIs only for engine-level work).

## Install / load

- **Agent supporting SKILL.md skills:** copy or link the `rimworld-modding` folder into the client's skills directory (or point the client at this folder). Keep `SKILL.md` and `references/hybrid-waylith.md` together.
- **Agent without a skills loader:** include `rimworld-modding/SKILL.md` (and the reference when doing rendering/engine work) in the agent's project instructions/context.
- The skill expects the `rim_search`, `rim_read_source`, `rim_sources`, `rim_status`, `rim_effective_def`, `rim_uses`, `rim_used_by`, `rim_inheritors` MCP tools to be available. If the client cannot attach MCP tools, use the CLI equivalents listed below with `--out` and read the JSON.

## Build a hybrid catalog (once, and after game updates)

```powershell
# base pack (unhydrated) + local overlay (hydrated type source); --include-engine adds Waylith/UnityStubs/RimWorld host sources.
.\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe pack `
  --db .\data\rimworld_base.db `
  --overlay .\data\rimworld_local.db `
  --game "<RimWorld目录>" `
  --workshop "<创意工坊目录>" `
  --include-engine --include-mod-code --include-nested --include-cross-graph `
  --out .\data\hybrid_pack.json
```

- This is the "clean machine" path: no dnSpy tree needed. On the i7-1065G7 machine a full hybrid `pack ... --overlay` with engine, mod code, nested types and cross-assembly graph took about 4 minutes (244 s, peak ~880 MB, 9 sources in the minimal fixture, 112,937 symbols, 296,978 edges).
- Later game updates: run `apply-base --db ... --new-base <new pack> --overlay ...` to keep your overlay/local mod updates; then re-hydrate from the new game DLLs (`pack --include-engine` already does both).
- `--include-engine` adds sources: `game.waylith`, `game.waylith-unitycompat`, `game.waylith-windowing`, `game.unity-stubs`, `game.rimworld-host`, `game.waylith-injection`, `game.waylith-prepatchercompat`. Without it, rimcp_v3 behaves like before (no engine sources).
- `--include-mod-code` indexes selected local/workshop mods' `Assemblies/*.dll` and `Source/**/*.cs`; `--include-nested` adds nested types; `--include-cross-graph` merges intra- and cross-assembly static edges across all indexed code assemblies. All flags are optional and change counts/build time.
- A local `mods --serve` command shows the original game, DLC and Mods, local changes, format checks and About preview images. The root `rimcp.cmd` launches the live dashboard; the page can edit/save game and Mod directories, fully rebuild one source or all, and delete a Mod's index. A separate `DLL 版本` page tracks official engine/game DLL versions and SHA-256 fingerprints, with a top warning when they differ from the local baseline. History is local and manual only. It is a CLI tool, not an MCP tool.

## MCP server

```powershell
.\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe mcp --db .\data\rimworld_base.db --overlay .\data\rimworld_local.db --workspace .\examples\workspace.current.json
```

- `activeMods` in the workspace controls XML mod sources; first-party code sources (game logic + engine sources) stay searchable under any workspace.
- Passing `source` to `rim_search` overrides the workspace filter and lets you inspect a disabled/extra source.

## CLI fallback (if MCP tools are not attached)

```powershell
$exe = ".\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe"
& $exe search    --db <base> --overlay <local> --workspace <ws> --query "FrameRenderer AddFeature" --source game.waylith --limit 10 --out result.json
& $exe read      --db <base> --overlay <local> --ref "cs:Waylith!Waylith.Rendering.FrameRenderer" --out source.json
& $exe effective --db <base> --overlay <local> --workspace <ws> --def-type ThingDef --name Door --out effective.json
& $exe sources   --db <base> --overlay <local> --out sources.json
```

## Skill contents

- `rimworld-modding/SKILL.md` — usage rules, MCP tool table, source map, workflows, hybrid decision tree (including engine-level ImGui UI and native 2D batch drawing), direct Waylith constraints, official-engine update workflow, anti-patterns.
- `rimworld-modding/references/hybrid-waylith.md` — evidence counts, engine API entry points, source IDs/ref formats, net10 compile constraints, CLI rebuild commands and query recipes.
