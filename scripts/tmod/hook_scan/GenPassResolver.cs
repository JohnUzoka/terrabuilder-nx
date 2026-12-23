using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace HookScan;

// Terraria's own gen-pass hook wrappers — WorldGen.ModifyPass(PassLegacy, Manipulator) and
// WorldGen.DetourPass(PassLegacy, GenPassDetour) — build the ILHook/Hook at runtime from the PassLegacy
// argument, so the registration target never appears as a MethodBase the MethodBaseResolver can read.
// The PassLegacy objects come from WorldGen.VanillaGenPasses[name], whose methods were registered by
// WorldGen.AddGenPasses as ldstr "Name"; ldftn <generated method>; AddGenerationPass. Statically pairing
// those gives the pass name -> target method map, which the scanner applies to the wrapper sites.
public class GenPassResolver
{
    private readonly Dictionary<string, MethodDefinition> _passes =
        new(StringComparer.OrdinalIgnoreCase);

    public GenPassResolver(AssemblyDefinition tmlAsm)
    {
        var worldGen = tmlAsm.MainModule.GetType("Terraria.WorldGen");
        var add = worldGen?.Methods.FirstOrDefault(m => m.Name == "AddGenPasses");
        if (add is not { HasBody: true })
            return;

        // Walk the instruction stream; every ldstr is a candidate pass name, and the next
        // ldftn/newobj before the next ldstr is its method (the cached-delegate idiom wraps the
        // ldftn in a dup/brtrue/pop/stsfld dance, which this linear walk passes through).
        string pendingName = null;
        foreach (var inst in add.Body.Instructions)
        {
            if (inst.OpCode == OpCodes.Ldstr && inst.Operand is string s)
            {
                pendingName = s;
            }
            else if (inst.OpCode == OpCodes.Ldftn && inst.Operand is MethodReference mr && pendingName != null)
            {
                var def = mr.Resolve();
                if (def != null)
                    _passes[pendingName] = def;
                pendingName = null;
            }
        }
    }

    public bool TryResolve(string passName, out MethodDefinition method) =>
        _passes.TryGetValue(passName, out method);

    public string Describe() => $"[GenPassResolver] mapped {_passes.Count} vanilla gen passes";
}
