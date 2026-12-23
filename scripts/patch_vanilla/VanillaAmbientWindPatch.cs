using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Replace per-tile 1-in-120000 visual cloud trials with a geometric waiting time.
// The success distribution is preserved, not the random stream or exact cloud tiles.
static class VanillaAmbientWindPatch
{
    const int Odds = 120000;

    public static void Apply(ModuleDefinition module)
    {
        var wind = module.GetType("Terraria.GameContent.AmbientWindSystem")
            ?? throw new InvalidOperationException("Terraria.GameContent.AmbientWindSystem not found");
        var test = wind.Methods.Single(m => m.Name == "TestAirCloud" && m.HasBody);
        var random = wind.Fields.Single(f => f.Name == "_random" && !f.IsStatic);
        var code = test.Body.Instructions;
        if (test.IsStatic || !IsVoid(test.ReturnType) || test.Parameters.Count != 2
            || test.Parameters.Any(p => p.ParameterType.MetadataType != MetadataType.Int32)
            || random.FieldType.FullName != "Terraria.Utilities.UnifiedRandom"
            || test.Body.ExceptionHandlers.Count != 0 || code.Count < 7
            || code[0].OpCode != OpCodes.Ldarg_0 || code[1].OpCode != OpCodes.Ldfld || code[1].Operand != random
            || code[2].OpCode != OpCodes.Ldc_I4 || (int)code[2].Operand != Odds
            || code[3].OpCode != OpCodes.Callvirt || code[3].Operand is not MethodReference
                { Name: "Next", HasThis: true, DeclaringType.FullName: "Terraria.Utilities.UnifiedRandom", Parameters.Count: 1 } next
            || next.Parameters[0].ParameterType.MetadataType != MetadataType.Int32 || next.ReturnType.MetadataType != MetadataType.Int32
            || code[4].OpCode.Code is not (Code.Brfalse or Code.Brfalse_S) || code[4].Operand != code[6]
            || code[5].OpCode != OpCodes.Ret)
            throw new InvalidOperationException("unexpected AmbientWindSystem.TestAirCloud prologue");
        var removed = code.Skip(1).Take(3).ToArray();
        if (code.Any(i => i.Operand is Instruction target && removed.Contains(target)
            || i.Operand is Instruction[] targets && targets.Any(removed.Contains)))
            throw new InvalidOperationException("AmbientWindSystem.TestAirCloud branches into random trial");
        var unifiedRandom = next.DeclaringType.Resolve() ?? throw new InvalidOperationException("UnifiedRandom does not resolve");
        var nextDouble = unifiedRandom.Methods.Single(m => m.Name == "NextDouble" && !m.HasParameters && !m.IsStatic);
        if (nextDouble.ReturnType.MetadataType != MetadataType.Double || !nextDouble.IsPublic)
            throw new InvalidOperationException("unexpected UnifiedRandom.NextDouble signature");
        // Reuse vanilla's framework reference instead of importing the patcher's host runtime.
        var log = AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>()
            .FirstOrDefault(r => r.Name == "Log" && r.DeclaringType.FullName == "System.Math" && !r.HasThis
                && r.ReturnType.MetadataType == MetadataType.Double && r.Parameters.Count == 1
                && r.Parameters[0].ParameterType.MetadataType == MetadataType.Double)
            ?? throw new InvalidOperationException("no System.Math.Log(double) reference to reuse");
        if (wind.Fields.Any(f => f.Name == "_vanillaAirCloudCountdown") || wind.Methods.Any(m => m.Name == "VanillaAirCloudTrial"))
            throw new InvalidOperationException("AmbientWindSystem already patched");
        var countdown = new FieldDefinition("_vanillaAirCloudCountdown", FieldAttributes.Private, module.TypeSystem.Int32);
        wind.Fields.Add(countdown);

        // A draw in [0,1) gives a waiting time >= 1. Decrement includes this trial.
        var trial = new MethodDefinition("VanillaAirCloudTrial", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        var il = trial.Body.GetILProcessor();
        var counting = il.Create(OpCodes.Ldarg_0);
        foreach (var instruction in new[]
        {
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, countdown), il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Bgt, counting),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_R8, 1.0),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, random), il.Create(OpCodes.Callvirt, nextDouble),
            il.Create(OpCodes.Sub), il.Create(OpCodes.Call, log),
            il.Create(OpCodes.Ldc_R8, Math.Log(1.0 - 1.0 / Odds)), il.Create(OpCodes.Div), il.Create(OpCodes.Conv_I4),
            il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Add), il.Create(OpCodes.Stfld, countdown),
            counting,
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, countdown), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Sub),
            il.Create(OpCodes.Stfld, countdown),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, countdown), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Ceq),
            il.Create(OpCodes.Ret),
        })
            il.Append(instruction);
        wind.Methods.Add(trial);
        VerifyPatched(trial, true, "");

        var proceed = (Instruction)code[4].Operand;
        var branch = code[4];
        var randomLoad = code[1];
        var odds = code[2];
        var draw = code[3];
        WidenShortBranches(test.Body);
        randomLoad.OpCode = OpCodes.Call;
        randomLoad.Operand = trial;
        test.Body.GetILProcessor().Remove(draw);
        test.Body.GetILProcessor().Remove(odds);
        branch.OpCode = OpCodes.Brtrue;
        branch.Operand = proceed;
        VerifyPatched(test, true, "");
        Console.WriteLine($"FIX vanilla AmbientWindSystem.TestAirCloud: geometric 1-in-{Odds} visual trial countdown (random stream changes)");
    }
}
