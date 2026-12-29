---
name: rimworld-modding
description: Use when writing, reviewing, or debugging RimWorld 1.7+ mods with the rimcp_v3 MCP knowledge base. Covers game/Mod DLL and raw-source search/read (including nested types), XML Defs/effective Defs, static and cross-assembly references, and choosing between RimWorld/UnityStubs APIs and direct Waylith engine APIs (hybrid mode).
---

# RimWorld Modding with rimcp_v3 (Hybrid Waylith Knowledge Base)

## When to use this skill

Use this skill whenever you are asked to write, modify, explain, or debug a RimWorld 1.7+ mod, or to inspect RimWorld / Waylith engine code. The rimcp_v3 MCP server is the source of truth for available C# types/members, XML Defs/Patches, effective Def values, and static references.

## Ground rules

1. **Never invent signatures, refs, Def fields, or engine APIs.** Search first, then call `rim_read_source` for the complete type/XML.
2. **Read the complete source** for a type before writing code against it. A search hit is only an entry point; member refs return the full containing type source.
3. **Default to the game API surface** (`game.assembly-csharp` + `game.unity-stubs`). Direct Waylith engine access is opt-in and only for engine-level features (see the decision tree below).
4. **Distinguish static evidence from runtime behavior.** `rim_effective_def` is a static Def/patch/inheritance view, not a running game. Unsupported patch operations or issues are reported explicitly; do not pretend they were applied.
5. **Cite what you used** in your answer: stable refs, source ids and XML file paths from tool results.
6. **Mod code lives under the mod's source id**: Mod DLL types have refs `cs:<AssemblyName>!<TypeName>` (nested types use `Outer/Inner`), and shipped raw `.cs` files use `src:<modSourceId>!<relPath>` with kind `CsSourceFile`. Search the mod source explicitly when a workspace disables it.
7. **"原生引擎 / 原生 / native engine / 原生绘制" normally means Waylith.** In this project, 原生引擎、底层引擎、原生绘制、原生 2D 批量绘制、native rendering 等说法默认映射到 `game.waylith`（以及宿主 `game.rimworld-host` 的引擎集成示例），不是 `UnityStubs` / `UnityEngine` 兼容层。只有用户明确说“Unity API / 普通游戏 UI / Verse”时才走兼容层；不确定时先按 Waylith 引擎层查源码，并在回答中说明你采用的路由。

## Tool surface (MCP)

| Tool | Use |
|---|---|
| `rim_status` | Check catalog state: game version, counts, layered/overlay info, workspace, indexed sources. Call when unsure what database you are on. |
| `rim_sources` | List indexed sources, selection basis (LoadFolders), XML counts, warnings, workspace info. Use it to see which `source` ids exist. |
| `rim_search(query, kind?, limit?, source?)` | Find symbols/Defs/Patches. `kind`: `csharp`, `xml`, `type`, `field`, `property`, `method`, `def`, `patch`. Returns refs; call `rim_read_source` with a ref. |
| `rim_read_source(reference)` | Read **complete** source. C# members return the full containing type decompiled source; XML Def/Patch returns the complete block. |
| `rim_effective_def(defType, name)` | Static effective Def for the current workspace load order: supporting XML patches + `ParentName` inheritance, parent chain, patch records, origins, issues/unsupported operations. |
| `rim_uses(reference, limit?)` | Direct static outgoing references (calls/fields/types) made by a symbol. Not transitive. |
| `rim_used_by(reference, limit?)` | Direct static incoming references. Not transitive. |
| `rim_inheritors(reference, direction?, limit?)` | `down` = direct subclasses; `up` = direct base classes/interfaces. Static metadata. |

Notes:

- With a workspace configured, `rim_search` defaults to enabled mod sources **plus always-on first-party code sources**: `game.assembly-csharp`, `game.unity-stubs`, `game.waylith`, `game.waylith-unitycompat`, `game.waylith-windowing`, `game.rimworld-host`, `game.waylith-injection`, `game.waylith-prepatchercompat`.
- Passing an explicit `source` to `rim_search` overrides the workspace filter (useful to inspect a disabled source or an engine source directly).
- If a search returns nothing: try fewer/other tokens, `kind="csharp"` or `kind="xml"`, or check `rim_sources` for the correct source id. Do not guess a ref.
- Graph tools (`rim_uses`/`rim_used_by`/`rim_inheritors`) cover whatever edges the catalog was built with: with `--include-cross-graph` they include intra- and cross-assembly edges among indexed code assemblies (game, engine, Mod DLLs); without it they are per-assembly only. `rim_status`/`rim_sources` metadata and actual query results tell you which you have.
- Nested types are included when the catalog was built with `--include-nested` (phase 12+). Their refs use the metadata-style slash: `cs:MyMod!MyNs.Outer/Inner`; reading a nested type returns its decompiled source.
- Raw Mod source files (`src:<modSourceId>!Source/...`) are searchable full text, not AST-parsed type symbols. Use them as author source evidence and use Mod DLL type refs for signatures/members.

## Source map (hybrid mode)

Only present when the catalog was built with `--include-engine` (or `pack --include-engine`). If these sources are missing from `rim_sources`, tell the user to rebuild/pack with `--include-engine` or use the CLI.

| source id | Assembly | What it is | How to use it |
|---|---|---|---|
| `game.assembly-csharp` | `Assembly-CSharp.dll` | RimWorld/Verse/LudeonTK gameplay logic | Primary source for Def classes, `ThingComp`, `MapComponent`, Harmony targets, UI/game behavior. |
| `game.unity-stubs` | `UnityStubs.dll` | Managed reimplementation of `UnityEngine.*` APIs used by RimWorld/mods | Default surface for `GameObject`, `Component`, `MonoBehaviour`, `Texture2D`, `Mesh`, `Material`, `GUI`, `Time`, `Input`, etc. Inspect to understand exactly what a UnityEngine call does. |
| `game.waylith` | `Waylith.dll` | Waylith engine core (application, window, time, rendering, graphics, input, jobs, audio, profiling) | Direct use **only** for engine-level features: custom render features/passes, GPU resources, shaders, profiling/VRAM, jobs. |
| `game.waylith-unitycompat` | `Waylith.UnityCompat.dll` | `UnityWorld`/`UnityRuntime` object/component/lifecycle implementation | Read-only understanding of how GameObject/Behaviour/scenes/coroutines are emulated. Do not bypass it for normal MonoBehaviours/UI. |
| `game.waylith-windowing` | `Waylith.Windowing.dll` | Platform/window backends | Usually host infrastructure; avoid taking over window/input lifecycle in a normal mod. |
| `game.rimworld-host` | `RimWorld.dll` | Host bootstrap (`RimWorldWaylith.Bootstrap`, `Program`) and rendering integration samples (`MapRenderFeature`, `WorldRenderFeature`, imgui, screen capture) | Reference for how Ludeon itself uses Waylith directly. Not a stable public mod API. |
| `game.waylith-injection` | `Waylith.Injection.dll` | Runtime field injection / patch infrastructure | Internal plumbing; do not call directly from ordinary mods. |
| `game.waylith-prepatchercompat` | `RimWorldWaylith.PrepatcherCompat.dll` | Prepatcher/Harmony compatibility bridge | Host plumbing; use ordinary Harmony/Prepatcher APIs, not this. |
| Mod XML sources (`Ludeon.*`, local/workshop package ids) | `Defs/`, `Patches/` | Complete XML Defs/Patches | Use `rim_search` + `rim_read_source` + `rim_effective_def`. |
| Mod source ids (package id, e.g. `Some.Author.Mod`) | Mod `Assemblies/*.dll` + `Source/**/*.cs` | Indexed Mod C# types (incl. nested when built with `--include-nested`) and raw source files | Search `source="<mod source id>"`; read DLL type refs or `src:<modSourceId>!Source/...`; only present when built with `--include-mod-code`. |

## Standard workflow

### 1. Gameplay code or XML behavior

1. Check `rim_status` / `rim_sources` if the catalog state is unknown.
2. Search: `rim_search(query="ThingDef stackLimit", source="game.assembly-csharp", kind="field")` (or omit `source` when the workspace is correct).
3. Read the full target: `rim_read_source(reference="cs:Assembly-CSharp!Verse.ThingDef#field:stackLimit")`.
4. If the change concerns a Def or XML patch, search the Def/Patch, read the patch XML, then run `rim_effective_def(defType="ThingDef", name="<defName>")`.
5. For Mod DLL/raw-source code, search with the mod's package source id (or omit source); read nested types via their `cs:<AssemblyName>!Ns.Outer/Inner` ref and raw files via `src:<modSourceId>!Source/...`. With `--include-cross-graph` catalogs, `rim_uses`/`rim_used_by` can link Mod code to the game APIs it calls.
6. Check impacts: `rim_used_by` for the field/method, `rim_inheritors(direction="down")` for subclasses, and read any relevant game code before editing.
6. For Mod XML patches, only conclude a patch is applied when `rim_effective_def` shows a matching patch record/field. Treat `unsupported_op`/issues as unsupported; inspect the raw patch XML.

### 2. Direct Waylith engine feature

1. Search the engine source explicitly: `rim_search(query="FrameRenderer AddFeature render feature", source="game.waylith")` → read `cs:Waylith!Waylith.Rendering.FrameRenderer`, `cs:Waylith!Waylith.Rendering.IRenderFeature`, `cs:Waylith!Waylith.Rendering.IRenderPass`.
2. Check usage examples in the host: `rim_search(query="MapRenderFeature WorldRenderFeature ConfigureFrameRenderer", source="game.rimworld-host")` → read `cs:RimWorld!RimWorldWaylith.Rendering.MapRenderFeature`, `cs:RimWorld!RimWorldWaylith.Bootstrap`.
3. For `EngineApplication.Instance`, read `cs:Waylith!Waylith.EngineApplication`; for texture/shader/profiler APIs read the exact engine types you plan to use.
4. Only then write a **small isolated adapter**. Verify every signature with `rim_read_source`; do not copy private/internal host details as public API.

### 3. Understanding a UnityEngine call

Search `source="game.unity-stubs"` (e.g. `rim_search(query="UnityEngine.Application persistentDataPath", source="game.unity-stubs")`) and read the full type. This tells you whether it maps to Waylith, to `UnityWorld`, or logs a stub warning.

### 4. Engine-level UI / Waylith host ImGui

If the user explicitly asks for **Waylith / 引擎层 UI / ImGui / standalone engine overlay** (not an ordinary RimWorld window), do not stop at `Verse.Window`:

1. Search the host samples: `rim_search(query="ImGuiHost ImGuiRenderFeature ImguiDispatch", source="game.rimworld-host")`.
2. Read the complete definitions before writing code: `cs:RimWorld!RimWorldWaylith.Imgui.ImGuiHost`, `ImGuiRenderFeature`, `ImguiDispatch`, `ImGuiDrawSnapshot`, `StandaloneDrawList`, plus the required `game.waylith` types (`EngineApplication`, `FrameRenderer`, `FrameContext`) and `cs:RimWorld!RimWorldWaylith.Bootstrap`.
3. Host ImGui types live under `RimWorldWaylith.Imgui` in `RimWorld.dll` and are **host/internal sample APIs**, not a stable public mod contract. Keep them behind a thin adapter, clean up features/handles on unload, and respect the render/main-thread rules above.
4. If "build UI" means normal in-game windows/widgets/dialogs, use `Verse.Window` / `Dialog_*` / `Widgets` from `game.assembly-csharp` + `game.unity-stubs` instead.

### 5. Native 2D batch drawing / "原生 2D 批量绘制"

When the user says **原生 2D 批量绘制 / native 2D batching / raw/native engine drawing / 不走 Unity / 绕过 UnityStubs**, treat this as a direct Waylith engine task, not a UnityStubs task:

1. Search the engine and host sources explicitly: `rim_search(query="MeshBatchRenderer RenderTextureBatch MeshDrawSubmission", source="game.waylith")` and `rim_search(query="ImGui DrawList StandaloneDrawList", source="game.rimworld-host")`.
2. Read the complete current definitions before coding. Likely entry points in this version include `Waylith.Rendering.MeshBatchRenderer`, `RenderTextureBatch`, `RenderTextureDrawFeature`, `MeshDrawSubmission`, `Waylith.Rendering.FrameRenderer`/`IRenderFeature`/`IRenderPass`, and host ImGui `StandaloneDrawList`/`ImGuiDrawSnapshot`. Do not assume any of these signatures; verify by full source read.
3. Do **not** substitute `UnityEngine.Graphics`/`GL`/sprite batching or `Verse.DrawBatch` unless the user actually asks for RimWorld's in-game drawing helper. State explicitly in the answer that the chosen path is Waylith native drawing and which engine types it uses.
4. Native drawing is render-thread/frame-lifecycle sensitive: keep resources and callbacks owned by a thin adapter, respect `EngineApplication` thread boundaries, and remove/dispose features on unload.

## Hybrid decision tree: game API vs direct Waylith

Use **RimWorld/UnityStubs** when the task is:

- gameplay logic, `ThingComp`, `MapComponent`, `WorldComponent`, `GameComponent`, `JobDriver`, `WorkGiver`, `Designator`, UI/windows/widgets, Defs/XML, Harmony patches, save/load, localization, textures loaded through `ContentFinder`/UnityEngine types, or anything interacting with `Verse`/`RimWorld` objects.

Use **direct Waylith** only when the task explicitly needs engine capabilities, for example:

- custom render pass / post-processing / screen-space or GPU effect not expressible through UnityEngine materials;
- advanced GPU texture/mesh/shader resource control;
- engine profiling/VRAM/memory diagnostics or custom instrumentation;
- specialized engine Jobs/parallel work (with correct lifecycle).

If unsure, use the game API; search whether Ludeon's `RimWorldWaylith.*` host already does something similar before attempting direct engine code.

## Direct Waylith integration constraints

- **Toolchain:** Waylith/UnityStubs are .NET 10 assemblies. A direct-engine mod project should target `net10.0` and reference `Waylith.dll` plus the needed BRUTAL dependencies (at minimum `Brutal.Vulkan.dll`, `Brutal.Vulkan.Abstractions.dll`, `Brutal.Core.Numerics.dll` for rendering-related APIs). Gameplay mods that reference UnityEngine-style APIs should reference `UnityStubs.dll` and the game assemblies as usual. Game root has **no** `UnityEngine*.dll`; legacy mods' UnityEngine references are redirected at runtime.
- **Lifecycle:** access `EngineApplication.Instance` only when non-null (mod assemblies load inside a running engine). Never call `EngineApplication.Run` or `StartWithoutLoop` from a mod. Let the host own the main loop, window, input and shutdown.
- **Threads:** respect main-thread vs render-thread boundaries. Use `EngineApplication.InvokeOnApplicationThread`, `WaitForRenderThreadIdle`, or `FrameRenderer.RenderToMainThread` as appropriate. Do not touch GPU/render state from arbitrary threads.
- **Cleanup:** keep a reference to any `IRenderFeature` / `IRenderPass` / GPU resource you add; remove it (`FrameRenderer.RemoveFeature`) and dispose it on Mod unload/shutdown/exit. Never leave render-thread callbacks pointing at unloaded mod code.
- **Registry limits:** `RenderPassRegistry.Register(name)` gives a byte pass id. `LayerPassRouter` has a fixed internal registration array in the current engine; do not register unbounded layer routes from a mod—prefer one named pass/feature owned by your mod.
- **Stability:** Waylith APIs are shipped as public managed types but are not documented as a versioned mod contract. Guard with version checks and test after game updates; keep direct calls in a thin adapter so gameplay code stays on stable RimWorld/UnityStubs APIs.
- **Resource ownership:** do not mix raw Waylith GPU resource lifetimes with `UnityStubs` Texture/Mesh/Material objects without an explicit owner; the game manages its own allocations.

### When the official game / Waylith engine updates

Waylith is shipped inside the RimWorld install, not as a separate package. After Steam/game files update, the MCP catalog still points at the previous DLLs/XML until rebuilt:

1. Update the game through Steam and confirm the game root contains the new `Waylith.dll`, `Waylith.*.dll`, `UnityStubs.dll`, `RimWorld.dll`, `Assembly-CSharp.dll` and `Data/`.
2. Start the dashboard and click **全量重建** (or run `pack --db ... --overlay ... --game <new game dir> --include-engine --include-mod-code --include-nested --include-cross-graph`). This reindexes all engine/DLC/Mod sources from the new DLLs, clears old per-source overlay replacements/type cache and rehydrates the new types.
3. Verify with `rim_status`/`rim_sources` and read key changed Waylith types; if the MCP process still serves old data, reconnect/restart the MCP client.
4. Recheck mod code compiled against direct Waylith APIs; host/internal types such as `RimWorldWaylith.Imgui.*` are not stable public contracts.

Verified compile-only example (conceptual; adapt to your feature):

```csharp
using Waylith;
using Waylith.Rendering;

public static class MyEngineBridge
{
    private static IRenderFeature? _feature;

    public static void TryInstall(IRenderFeature feature)
    {
        var app = EngineApplication.Instance;
        if (app?.FrameRenderer is null) return; // engine not running / headless
        _feature = feature;
        app.FrameRenderer.AddFeature(feature);
    }

    public static void Uninstall()
    {
        var app = EngineApplication.Instance;
        if (app is not null && _feature is not null)
            app.FrameRenderer.RemoveFeature(_feature);
        _feature = null;
    }
}
```

Implement `IRenderFeature` (`IsActive`, `Passes`, `CaptureFrame`, `OnRenderTargetRebuilt`) and `IRenderPass` (`PassId`, `Attachment`, `PreBackbuffer`, `Record`, `OnRenderTargetRebuilt`) by reading their current definitions and a host sample. A mod using only `RenderPassRegistry.Register("MyMod_Name")` needs no UnityEngine reference (verified compile-only); rendering features need the appropriate BRUTAL references as above.

## Anti-patterns

- Do not bypass `UnityStubs` for normal Mod gameplay/UI/object code; `UnityWorld` + `UnityRuntime` are how RimWorld emulates MonoBehaviour/scene/coroutine behavior.
- Do not teach/use direct Waylith by default: `Assembly-CSharp` calls `UnityStubs` roughly 27k times vs ~420 direct Waylith calls; UnityStubs is the de facto managed game API and is also redirected for legacy mods.
- Do not use `game.waylith-injection` / `game.waylith-prepatchercompat` internals directly unless the user explicitly asks about patching infrastructure.
- Do not claim an XML patch was applied if `rim_effective_def` reports `unsupported_op`/issues; read the raw patch and state the limitation.
- Do not edit base pack files directly; local changes belong in `update-mod`/overlay (`--overlay`), and `apply-base` handles base replacement.
- Do not invent `source` ids or refs; obtain them from `rim_sources`/`rim_search`.
- Do not assume every catalog has Mod code, nested types, or cross-assembly edges: they require `--include-mod-code`, `--include-nested`, and `--include-cross-graph` respectively. If absent, tell the user which flag to rebuild with.

## Detailed reference

See `references/hybrid-waylith.md` in this skill folder for assembly/call evidence, available engine APIs, and direct-engine compile references. For MCP/CLI setup and catalog rebuild commands, see the repository skill README.
