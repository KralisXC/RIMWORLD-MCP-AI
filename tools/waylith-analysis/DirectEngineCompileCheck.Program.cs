using Waylith;
using Waylith.Rendering;

// Compile-only probe: does a net10 mod-style project resolve the public Waylith
// engine surface directly without any UnityEngine/UnityStubs reference?
byte passId = RenderPassRegistry.Register("RimcpDirectEngineProbe");
string passName = RenderPassRegistry.GetName(passId);
var app = EngineApplication.Instance;
int? width = app?.RenderContext?.GetExtent().Width;
Console.WriteLine($"compiled direct Waylith reference: pass={passName} width={width}");
