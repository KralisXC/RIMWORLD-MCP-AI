namespace RimcpV3.Probe;

/// <summary>One first-party assembly that can be indexed as an independent code source.</summary>
public sealed record EngineAssemblySpec(
    string AssemblyName,
    string SourceId,
    string Role,
    string Guidance,
    bool IncludeNonPublicTypes = false);

/// <summary>Runtime lookup record stored in meta.code_assemblies.</summary>
public sealed record CodeAssemblyInfo(string Assembly, string SourceId, string Path, string Kind);

public static class EngineAssemblies
{
    // DisplayName is derived from the assembly file name so hydration/source lookup
    // can match an assembly to its source row reliably.
    public static IReadOnlyList<EngineAssemblySpec> All { get; } = new[]
    {
        new EngineAssemblySpec(
            "Waylith", "game.waylith",
            "Waylith engine core: application, window, time, rendering, graphics, input, jobs, audio, profiling",
            "Direct use is appropriate only for engine-level features (custom render feature/pass, GPU resources, shader/profiler/jobs). Not a gameplay API."),
        new EngineAssemblySpec(
            "Waylith.UnityCompat", "game.waylith-unitycompat",
            "UnityCompat: UnityWorld/UnityRuntime managed object and lifecycle implementation",
            "Read to understand how RimWorld's Unity-style objects are emulated; do not bypass it for normal MonoBehaviours/UI."),
        new EngineAssemblySpec(
            "Waylith.Windowing", "game.waylith-windowing",
            "Waylith windowing/platform backends",
            "Mostly host/platform infrastructure; rarely needed by mods. Do not take over the main window/input loop."),
        new EngineAssemblySpec(
            "UnityStubs", "game.unity-stubs",
            "Managed reimplementation of UnityEngine APIs used by RimWorld and mods",
            "Default surface for gameplay/UI/object code and for existing mods' UnityEngine references. Prefer this unless direct engine access is specifically required."),
        new EngineAssemblySpec(
            "RimWorld", "game.rimworld-host",
            "RimWorld host/bootstrap and rendering integration (RimWorldWaylith.*)",
            "Reference examples for direct Waylith integration (Bootstrap, MapRenderFeature, WorldRenderFeature); not a stable public mod API.",
            IncludeNonPublicTypes: true),
        new EngineAssemblySpec(
            "Waylith.Injection", "game.waylith-injection",
            "Runtime field injection / patch infrastructure (Waylith.Injection.*)",
            "Internal patching infrastructure; do not call directly from ordinary mods."),
        new EngineAssemblySpec(
            "RimWorldWaylith.PrepatcherCompat", "game.waylith-prepatchercompat",
            "Prepatcher/Harmony compatibility bridge",
            "Host compatibility plumbing; mods should use normal Harmony/Prepatcher APIs, not this bridge directly."),
    };

    public static string FileName(EngineAssemblySpec spec) => spec.AssemblyName + ".dll";
    public static string DllPath(string gameDir, EngineAssemblySpec spec) => Path.Combine(gameDir, FileName(spec));
}
