using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Only disposal bookkeeping is throttled; sound playback and ActiveSound updates are not.
// A stopped instance remains tracked for up to seven additional game updates.
static class VanillaSoundCollectorPatch
{
    const int Period = 8;

    public static void Apply(ModuleDefinition module)
    {
        var collector = module.GetType("Terraria.Audio.SoundInstanceGarbageCollector")
            ?? throw new InvalidOperationException("Terraria.Audio.SoundInstanceGarbageCollector not found");
        var update = collector.Methods.Single(m => m.Name == "Update" && m.HasBody);
        if (!update.IsStatic || update.HasParameters || !IsVoid(update.ReturnType))
            throw new InvalidOperationException("unexpected SoundInstanceGarbageCollector.Update signature: " + update.FullName);
        var activeSounds = collector.Fields.Single(f => f.Name == "_activeSounds" && f.IsStatic && f.IsPrivate);
        var body = update.Body;
        var code = body.Instructions;
        var rets = code.Where(i => i.OpCode == OpCodes.Ret).ToList();
        if (code.Count != 41 || code[0].OpCode != OpCodes.Ldc_I4_0 || code[1].OpCode != OpCodes.Stloc_0
            || code[2].OpCode.Code is not (Code.Br or Code.Br_S)
            || rets.Count != 1 || rets[0] != code[^1] || body.ExceptionHandlers.Count != 0
            || code.Count(i => i.Operand is MethodReference { Name: "get_State", DeclaringType.FullName: "Microsoft.Xna.Framework.Audio.SoundEffectInstance" }) != 1
            || code.Count(i => i.Operand is MethodReference { Name: "Dispose", DeclaringType.FullName: "Microsoft.Xna.Framework.Audio.SoundEffectInstance" }) != 1
            || code.Count(i => i.Operand is FieldReference f && f.FullName == activeSounds.FullName) != 6)
            throw new InvalidOperationException("unexpected SoundInstanceGarbageCollector.Update shape");
        var first = code[0];
        if (code.Any(i => i.Operand == first || i.Operand is Instruction[] targets && targets.Contains(first)))
            throw new InvalidOperationException("SoundInstanceGarbageCollector.Update branches into its prologue");
        // A new consumer of this private list may depend on immediate removal.
        foreach (var method in AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody))
            if (method.Body.Instructions.Any(i => i.Operand is FieldReference f && f.FullName == activeSounds.FullName)
                && (method.DeclaringType != collector || method.Name is not ("Track" or "Update" or ".cctor")))
                throw new InvalidOperationException("unexpected active sound list consumer: " + method.FullName);
        if (collector.Fields.Any(f => f.Name == "_vanillaCollectorCalls"))
            throw new InvalidOperationException("SoundInstanceGarbageCollector already patched");
        var calls = new FieldDefinition("_vanillaCollectorCalls", FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Int32);
        collector.Fields.Add(calls);
        WidenShortBranches(body);
        var il = body.GetILProcessor();
        foreach (var instruction in new[]
        {
            il.Create(OpCodes.Ldsfld, calls), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Add),
            il.Create(OpCodes.Dup), il.Create(OpCodes.Stsfld, calls),
            il.Create(OpCodes.Ldc_I4, Period - 1), il.Create(OpCodes.And),
            il.Create(OpCodes.Brtrue, rets[0]),
        })
            il.InsertBefore(first, instruction);
        VerifyPatched(update, true, "");
        Console.WriteLine($"FIX vanilla SoundInstanceGarbageCollector.Update: state checks and disposal every {Period} updates");
    }
}
