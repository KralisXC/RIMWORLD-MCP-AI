# Hybrid Waylith reference for the skill

## Why hybrid (evidence summary)

Current RimWorld 1.7 installs use Ludeon's Waylith engine on the BRUTAL framework and a patched .NET 10 runtime (`10.0.15-waylithclr.dev`). Static analysis of the installed assemblies (1.7.5041 rev1065):

- `Assembly-CSharp.dll` has 9,267 top-level types (9,198 public).
- `Assembly-CSharp.dll` calls `UnityStubs` ~26,987 times (183 type refs) and directly calls `Waylith` ~419 times (72 type refs; profiler, texture/shader, engine window/application).
- `UnityStubs.dll` has 708 types (643 public). It implements UnityEngine APIs by calling `Waylith` (~948 calls) and `Waylith.UnityCompat` (`UnityWorld`, 75 calls). It also has ~252 `StubWarner.LogStub` sites, so it is a real but incomplete Unity API implementation.
- `Waylith.dll` has 492 types (392 public): engine core; `Waylith.Windowing.dll` 881 (307 public); `RimWorld.dll` host 47 (30 public).
- Runtime config redirects `UnityEngine*`/`Unity.*` to `UnityStubs` and enables `WaylithClr.*` switches (field injection, patchable `Assembly-CSharp`, lax binding, etc.). Legacy mods keep working through that redirect.
- Host `RimWorldWaylith.Program` creates `EngineApplicationOptions` and calls `EngineApplication.Run(options, Bootstrap.Initialize)`; `Bootstrap` constructs `new UnityRuntime(app.Runtime)`, registers rendering features with `app.FrameRenderer.AddFeature(...)`, installs Prepatcher compatibility and starts the Unity-style scenes.

Conclusion: direct Waylith access is technically feasible and useful for engine-level features, but replacing UnityStubs/RimWorld's managed API layer for normal mods is not appropriate.

## Catalog sources added by `--include-engine`

| Source id | Assembly | Ref prefix example |
|---|---|---|
| `game.assembly-csharp` | `Assembly-CSharp.dll` | `cs:Assembly-CSharp!Verse.ThingDef` |
| `game.unity-stubs` | `UnityStubs.dll` | `cs:UnityStubs!UnityEngine.GameObject` |
| `game.waylith` | `Waylith.dll` | `cs:Waylith!Waylith.EngineApplication` |
| `game.waylith-unitycompat` | `Waylith.UnityCompat.dll` | `cs:Waylith.UnityCompat!Waylith.UnityCompat.UnityWorld` |
| `game.waylith-windowing` | `Waylith.Windowing.dll` | `cs:Waylith.Windowing!...` |
| `game.rimworld-host` | `RimWorld.dll` | `cs:RimWorld!RimWorldWaylith.Bootstrap` (includes internal host types) |
| `game.waylith-injection` | `Waylith.Injection.dll` | `cs:Waylith.Injection!...` |
| `game.waylith-prepatchercompat` | `RimWorldWaylith.PrepatcherCompat.dll` | `cs:RimWorldWaylith.PrepatcherCompat!...` |
| Mod source ids (e.g. `Some.Author.Mod`) | `Assemblies/*.dll` + `Source/**/*.cs` for selected mods, when built with `--include-mod-code` | `cs:<AssemblyName>!Ns.Type` (nested `Ns.Outer/Inner`) / raw `src:<modSourceId>!Source/File.cs` (`CsSourceFile`) |

All engine sources have `kind = game_engine`. They are indexed as **public top-level types and public members** (the host source also includes internal top-level types such as `Bootstrap`/`Program` as reference samples). Full type source is decompiled on demand and cached; `hydrate --from-dll <path>` can batch-warm any indexed assembly; `pack --include-engine` hydrates game + engine assemblies.

Workspace behavior: `activeMods` controls XML mod sources, while first-party code sources (`game.assembly-csharp` and all indexed `game_engine` sources) remain searchable even with a workspace. An explicit `source` on `rim_search` overrides the workspace filter.

Graph behavior: with `--include-cross-graph`, static edges (`uses`/`used_by`/`inheritors`) are built in one merged pass across all indexed code assemblies (game + engine + Mod DLLs), including `inherits/implements/calls/references`. Without it, edges are per-assembly only. `rim_status`/`rim_sources` and actual results indicate which catalog was built.

Mod code behavior (phase 12, opt-in):

- `--include-mod-code` collects, for each resolved local/workshop mod, `<selectedFolder>/Assemblies/*.dll` (top-level DLLs only; duplicate assembly names keep the first indexed copy) and `<selectedFolder>/Source/**/*.cs` (raw source, excluding obj/bin/.git).
- Indexed Mod DLL symbols use the mod's existing source id (so workspace enable/disable and search filtering follow the mod). Mod assembly refs use the actual assembly name, e.g. `cs:TestModCode!TestModCode.TestOuter/Inner`.
- Raw `.cs` files become `CsSourceFile` symbols with ref `src:<modSourceId>!<relPath>`; full file content is stored/searchable and `rim_read_source` returns `contentKind: "mod_source_file"` (not AST-level types).
- `--include-nested` adds nested types recursively for every indexed code assembly; refs use metadata style `Outer/Inner`, and nested members use `cs:Asm!Ns.Outer/Inner#method:...`.
- `meta.code_assemblies` records each assembly's source id/path/kind. `SourceReader` and `hydrate --from-dll` use it to pick the right DLL and resolve decompiler dependencies from game/mod directories. `hydrate --from-dll <ModAssembly.dll>` works for indexed mod assemblies and reports mode `mod_assembly_dll`; `pack --include-mod-code` also hydrates indexed mod assemblies and reports `modCodeHydration`/`modCodeHydratedTypes`.
- Cross-assembly edge pass resolves only assemblies present in the catalog; framework/unindexed dependencies are skipped. It is static IL/evidence only and does not model virtual dispatch at runtime.

## Direct Waylith API entry points (verified from source)

- `Waylith.EngineApplication`: `Instance`, `Options`, `GraphicsDevice`, `RenderContext`, `FrameRenderer`, `Runtime`, `InvokeOnApplicationThread`, `WaitForRenderThreadIdle`, `Quit`.
- `Waylith.Time`: `DeltaTime`, `Elapsed`, `FrameCount`, `RealtimeSinceStartup`, `OverrideDeltaTime`; `Waylith.EngineWindow`: display/size/dpi/vsync/monitors.
- `Waylith.Rendering.FrameRenderer`: `AddFeature(IRenderFeature)`, `InsertFeature`, `RemoveFeature`, `RenderToMainThread`, `RenderThreadFrameStarting`.
- `Waylith.Rendering.IRenderFeature`: `IsActive`, `Passes`, `CaptureFrame(in FrameTiming)`, `OnRenderTargetRebuilt`.
- `Waylith.Rendering.IRenderPass`: `PassId`, `Attachment`, `PreBackbuffer`, `Record(in FrameContext, object?)`, `OnRenderTargetRebuilt`.
- `Waylith.Rendering.RenderPassRegistry.Register(name)` / `GetName(id)`; `LayerPassRouter.RegisterLayerMask` / `SetDefault` (fixed-size internal storage, use sparingly).
- Engine-level graphics: `Waylith.Rendering.MeshDrawSubmission`, `Texture2D`, `GpuTextureService`, `Shader`, `ShaderRegistry`, `Material`; `Waylith.Graphics.Meshes` & `Textures`.
- Diagnostics/profiling: `Waylith.Profiling.FrameProfiler`, `VramProfiler`, `Waylith.Diagnostics.*`.
- `Waylith.Jobs`, `Waylith.Audio`, `Waylith.Assets` for specialized engine work.
- Host ImGui samples (`game.rimworld-host`, namespace `RimWorldWaylith.Imgui`): `ImGuiHost` (`BeginFrame`/`EndFrame`/`Render`), `ImGuiRenderFeature` (engine `IRenderFeature`), `ImguiDispatch`, `ImGuiDrawSnapshot`, `StandaloneDrawList`, `ImGuiVulkanRenderer`. These are host/internal sample types, not a stable public Mod API; search `rim_search(query="ImGuiHost ImGuiRenderFeature", source="game.rimworld-host")` and read full definitions before use.
- Native 2D/batch rendering entry points seen in this version include `Waylith.Rendering.MeshBatchRenderer`, `RenderTextureBatch`, `RenderTextureDrawFeature`, `MeshDrawSubmission`; host ImGui has `StandaloneDrawList`. Treat “原生 2D 批量绘制 / native 2D batch / no Unity” as direct Waylith, not `UnityEngine`/`Verse.DrawBatch`; verify the current signatures with MCP before coding.

Host integration example (search/read it via MCP in `game.rimworld-host`):

- `cs:RimWorld!RimWorldWaylith.Bootstrap` — `Initialize`, `ConfigureFrameRenderer`, `RegisterResources`, `ConfigureLayerPassRouting`.
- `cs:RimWorld!RimWorldWaylith.Rendering.MapRenderFeature` / `WorldRenderFeature` / `CameraCaptureFeature` / `ScreenCaptureFeature`.

## Direct engine mod project constraints

- Target `net10.0`.
- Minimum references for engine/core APIs: `Waylith.dll`, `Brutal.Vulkan.dll`, `Brutal.Vulkan.Abstractions.dll`, `Brutal.Core.Numerics.dll`; add `Waylith.Windowing.dll` only if you really need windowing types. All exist in the RimWorld game root; use `<Private>false</Private>`/copy-local false so you do not redistribute game assemblies.
- A compile-only probe referencing `Waylith.dll` + those BRUTAL DLLs compiled `RenderPassRegistry.Register/GetName` + `EngineApplication.Instance?.RenderContext?.GetExtent()` with 0 errors on .NET 10.
- A direct-engine mod does **not** need a UnityEngine reference for engine-only code. A normal gameplay mod still uses RimWorld/UnityStubs references as appropriate.
- Never start another `EngineApplication` from a mod, never replace the host window/input loop; the game owns the loop, render thread and shutdown.
- Validate `EngineApplication.Instance != null`; mods load inside the running host, but headless/unit-test contexts may not have a renderer.
- Install features only once; remove and dispose them on unload/shutdown. Keep render callbacks resilient to mod unload.
- Test after every game update; Waylith APIs are public but not a documented stable Mod API.

## CLI setup / rebuild for a hybrid catalog

```powershell
# One-command hybrid pack: fresh base + hydration of game and all engine assemblies.
# With --overlay the base stays unhydrated and all type-source hydration goes to local.db.
RimcpV3.Probe.exe pack `
  --db E:\path\hybrid_base.db --overlay E:\path\hybrid_local.db `
  --game "E:\SteamLibrary\steamapps\common\RimWorld" `
  --include-engine --include-mod-code --include-nested --include-cross-graph `
  --out E:\path\hybrid_pack.json

# Or build first (metadata only, fast) and hydrate chosen DLLs later:
RimcpV3.Probe.exe build --db hybrid.db --game "E:\SteamLibrary\steamapps\common\RimWorld" --include-engine
RimcpV3.Probe.exe hydrate --db hybrid.db --from-dll "E:\SteamLibrary\steamapps\common\RimWorld\Waylith.dll"
RimcpV3.Probe.exe hydrate --db hybrid.db --from-dll "E:\SteamLibrary\steamapps\common\RimWorld\UnityStubs.dll"

# MCP server using base + optional overlay + workspace.
RimcpV3.Probe.exe mcp --db hybrid_base.db --overlay hybrid_local.db --workspace E:\path\workspace.json
```

- `--include-engine` currently adds 7 engine sources (Waylith, Waylith.UnityCompat, Waylith.Windowing, UnityStubs, RimWorld host, Waylith.Injection, RimWorldWaylith.PrepatcherCompat). Without it, existing catalogs behave exactly as before.
- `--include-mod-code`, `--include-nested`, `--include-cross-graph` are also opt-in. Full hybrid+mod code pack is heavier (more symbols/edges, hydration of mod DLL types); if a catalog lacks these, the skill should say which flags are missing rather than guessing.
- `hydrate --from-dll` on an engine DLL requires the catalog to have been built with `--include-engine` (it matches the catalog source by assembly name; otherwise it reports an assembly-name mismatch).
- Engine hydration mode is `game_engine_dll`; game hydration remains `game_assembly_dll`.
- If the current catalog does not list `game.waylith` etc. in `rim_sources`, tell the user the base pack was built without `--include-engine` and needs a rebuild/re-pack.
- Current game version during development was `1.7.5041 rev1065`; after a game update rebuild/re-pack and verify engine API signatures again.

## Useful search recipes

```text
rim_search(query="FrameRenderer AddFeature", source="game.waylith", kind="method")
rim_search(query="IRenderFeature render feature", source="game.waylith", kind="type")
rim_read_source(reference="cs:Waylith!Waylith.Rendering.FrameRenderer")
rim_search(query="MapRenderFeature ConfigureFrameRenderer", source="game.rimworld-host")
rim_read_source(reference="cs:RimWorld!RimWorldWaylith.Bootstrap")
rim_search(query="UnityEngine.Application persistentDataPath", source="game.unity-stubs")
rim_read_source(reference="cs:UnityStubs!UnityEngine.Application")
rim_search(query="UnityWorld InitializeGameObject", source="game.waylith-unitycompat")
rim_read_source(reference="cs:Waylith.UnityCompat!Waylith.UnityCompat.UnityWorld")

# Mod DLL nested type + raw source
rim_search(query="TestOuter Inner", source="<mod package id>")
rim_read_source(reference="cs:TestModCode!TestModCode.TestOuter/Inner")
rim_search(query="RIMCP_RAW_SOURCE_UNIQUE_MARKER")
rim_read_source(reference="src:<mod package id>!Source/TestSource.cs")
```

For normal mod work, omit `source` (workspace picks enabled mods + all first-party code sources) or use `source="game.assembly-csharp"` when you specifically want game logic.
