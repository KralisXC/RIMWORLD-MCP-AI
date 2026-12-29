using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length == 0) { Usage(); return 1; }
try
{
    return args[0].ToLowerInvariant() switch
    {
        "summary" => Summary(args.Skip(1).ToArray()),
        "refs" => Refs(args.Skip(1).ToArray()),
        "decompile" => DecompileType(args.Skip(1).ToArray()),
        "types" => ListTypes(args.Skip(1).ToArray()),
        "calls" => Calls(args.Skip(1).ToArray()),
        _ => Unknown(args[0]),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine("ERROR: " + ex.Message);
    return 2;
}

static int Unknown(string cmd) { Console.Error.WriteLine("Unknown command: " + cmd); Usage(); return 1; }
static void Usage()
{
    Console.Error.WriteLine("Usage: WaylithProbe summary <dll> [dll...]");
    Console.Error.WriteLine("       WaylithProbe refs <dll>");
    Console.Error.WriteLine("       WaylithProbe types <dll> [namespacePrefix]");
    Console.Error.WriteLine("       WaylithProbe decompile <dll> <typeFullName> [outfile]");
    Console.Error.WriteLine("       WaylithProbe calls <dll> <targetAssemblyScope> [maxRows]");
}

static int Summary(string[] a)
{
    if (a.Length == 0) return Unknown("summary");
    foreach (string p in a)
    {
        using var asm = AssemblyDefinition.ReadAssembly(Path.GetFullPath(p), new ReaderParameters { ReadSymbols = false });
        var mod = asm.MainModule;
        var types = mod.Types.ToList();
        int publicTypes = types.Count(t => t.IsPublic || t.IsNestedPublic);
        var ns = types.Where(t => !string.IsNullOrEmpty(t.Namespace))
            .GroupBy(t => t.Namespace).OrderByDescending(g => g.Count()).Select(g => new { ns = g.Key, count = g.Count() }).ToList();
        var attrs = asm.CustomAttributes.Select(x => x.AttributeType.FullName).ToList();
        string tfm = "";
        var tfa = asm.CustomAttributes.FirstOrDefault(x => x.AttributeType.Name == "TargetFrameworkAttribute");
        if (tfa != null && tfa.ConstructorArguments.Count > 0) tfm = tfa.ConstructorArguments[0].Value?.ToString() ?? "";
        var result = new
        {
            path = Path.GetFullPath(p),
            assembly = asm.Name.Name,
            version = asm.Name.Version.ToString(),
            runtime = mod.RuntimeVersion,
            targetFramework = tfm,
            moduleKind = mod.Kind.ToString(),
            entryPoint = mod.EntryPoint?.FullName,
            types = types.Count,
            publicOrNestedPublicTypes = publicTypes,
            namespaces = ns,
            references = asm.MainModule.AssemblyReferences.Select(r => new { r.Name, r.Version, r.PublicKeyToken }).ToList(),
            customAttributes = attrs,
        };
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }
    return 0;
}

static int Refs(string[] a)
{
    if (a.Length != 1) return Unknown("refs");
    using var asm = AssemblyDefinition.ReadAssembly(Path.GetFullPath(a[0]), new ReaderParameters { ReadSymbols = false });
    var mod = asm.MainModule;
    var scopeByTypeRef = new Dictionary<string, long>(StringComparer.Ordinal);
    var typeRefByScope = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    foreach (var tr in mod.GetTypeReferences())
    {
        string scope = tr.Scope?.Name ?? "(null)";
        scopeByTypeRef[scope] = scopeByTypeRef.GetValueOrDefault(scope) + 1;
        if (!typeRefByScope.TryGetValue(scope, out var list)) typeRefByScope[scope] = list = new List<string>();
        if (list.Count < 80) list.Add(tr.FullName);
    }

    // Count IL call/newobj/field/type operands by target assembly scope.
    var opByScope = new Dictionary<string, long>(StringComparer.Ordinal);
    var opTargets = new Dictionary<string, long>(StringComparer.Ordinal);
    var callByScope = new Dictionary<string, long>(StringComparer.Ordinal);
    string ScopeOf(MemberReference mr)
    {
        if (mr is MethodReference m) return m.DeclaringType?.Scope?.Name ?? "(null)";
        if (mr is FieldReference f) return f.DeclaringType?.Scope?.Name ?? "(null)";
        if (mr is TypeReference t) return t.Scope?.Name ?? "(null)";
        return "(unknown)";
    }
    foreach (var t in mod.GetTypes())
    {
        foreach (var m in t.Methods)
        {
            if (!m.HasBody) continue;
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.Operand is MemberReference mr)
                {
                    string scope = ScopeOf(mr);
                    bool isCall = ins.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn;
                    if (isCall)
                    {
                        callByScope[scope] = callByScope.GetValueOrDefault(scope) + 1;
                        string key = (mr.DeclaringType?.FullName ?? "?") + "::" + mr.Name;
                        opTargets[key] = opTargets.GetValueOrDefault(key) + 1;
                    }
                }
            }
        }
    }
    var result = new
    {
        assembly = asm.Name.Name,
        references = asm.MainModule.AssemblyReferences.Select(r => r.Name).ToList(),
        typeRefsByScope = scopeByTypeRef.OrderByDescending(kv => kv.Value).Select(kv => new { scope = kv.Key, count = kv.Value }),
        callsByScope = callByScope.OrderByDescending(kv => kv.Value).Select(kv => new { scope = kv.Key, count = kv.Value }),
        sampleTypeRefs = typeRefByScope.ToDictionary(kv => kv.Key, kv => kv.Value),
        topCallTargets = opTargets.OrderByDescending(kv => kv.Value).Take(120).Select(kv => new { target = kv.Key, count = kv.Value }),
    };
    Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

static int ListTypes(string[] a)
{
    if (a.Length < 1) return Unknown("types");
    string prefix = a.Length > 1 ? a[1] : "";
    using var asm = AssemblyDefinition.ReadAssembly(Path.GetFullPath(a[0]), new ReaderParameters { ReadSymbols = false });
    foreach (var t in asm.MainModule.Types.OrderBy(t => t.FullName, StringComparer.Ordinal))
    {
        if (prefix.Length > 0 && !t.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
        string kind = t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : "class";
        Console.WriteLine($"{t.FullName}\t{kind}\tbase={(t.BaseType?.FullName ?? "")}\tpublic={(t.IsPublic || t.IsNestedPublic)}\tmethods={t.Methods.Count}\tfields={t.Fields.Count}");
    }
    return 0;
}

static int DecompileType(string[] a)
{
    if (a.Length < 2) return Unknown("decompile");
    string dll = Path.GetFullPath(a[0]);
    string typeName = a[1];
    var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
    var decompiler = new CSharpDecompiler(dll, settings);
    string source = decompiler.DecompileTypeAsString(new FullTypeName(typeName));
    if (a.Length >= 3)
    {
        File.WriteAllText(Path.GetFullPath(a[2]), source);
        Console.WriteLine($"wrote {Path.GetFullPath(a[2])} ({source.Length} chars)");
    }
    else Console.WriteLine(source);
    return 0;
}

static int Calls(string[] a)
{
    if (a.Length < 2) return Unknown("calls");
    string scopeFilter = a[1];
    int maxRows = a.Length > 2 && int.TryParse(a[2], out int n) ? n : 200;
    using var asm = AssemblyDefinition.ReadAssembly(Path.GetFullPath(a[0]), new ReaderParameters { ReadSymbols = false });
    var targets = new Dictionary<string, (long Count, HashSet<string> Callers)>(StringComparer.Ordinal);
    foreach (var t in asm.MainModule.GetTypes())
    {
        foreach (var m in t.Methods)
        {
            if (!m.HasBody) continue;
            if (string.IsNullOrEmpty(m.Name) || m.Name.StartsWith("<", StringComparison.Ordinal)) continue;
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.Operand is not MemberReference mr) continue;
                string scope = mr.DeclaringType?.Scope?.Name ?? "";
                if (!scope.Equals(scopeFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (ins.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj or Code.Ldftn or Code.Ldvirtftn)) continue;
                string key = (mr.DeclaringType?.FullName ?? "?") + "::" + mr.Name;
                if (!targets.TryGetValue(key, out var entry)) targets[key] = entry = (0, new HashSet<string>(StringComparer.Ordinal));
                entry.Count++;
                if (entry.Callers.Count < 8) entry.Callers.Add(t.FullName + "." + m.Name);
                targets[key] = entry;
            }
        }
    }
    foreach (var kv in targets.OrderByDescending(kv => kv.Value.Count).Take(maxRows))
        Console.WriteLine($"{kv.Value.Count}\t{kv.Key}\tcallers={string.Join(";", kv.Value.Callers)}");
    Console.Error.WriteLine($"total targets={targets.Count}, total matching calls={targets.Values.Sum(v => v.Count)}");
    return 0;
}
