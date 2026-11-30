using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

static class SoundLimitPatch
{
    public static void Apply(ModuleDefinition module)
    {
        var play = module.GetType("Terraria.Audio.SoundPlayer").Methods.Single(m => m.Name == "Play_Inner" && m.HasBody);
        var code = play.Body.Instructions;
        bool IsCall(Instruction i, OpCode opcode, string type, string name, int arity) =>
            i.OpCode == opcode && i.Operand is MethodReference m && m.Name == name &&
            m.DeclaringType.FullName == "Terraria.Audio." + type && m.Parameters.Count == arity;

        int start = code.IndexOf(code.Single(i => IsCall(i, OpCodes.Callvirt, "ActiveSound", "get_IsPlaying", 0))) - 1;
        var region = code.Skip(start).Take(8).ToArray();
        if (start < 0 || region.Length != 8 || region[0].OpCode != OpCodes.Ldloc_S ||
            region[3].OpCode != OpCodes.Ldloca_S || region[4].OpCode != OpCodes.Ldloc_S || region[0].Operand != region[4].Operand ||
            !IsCall(region[5], OpCodes.Callvirt, "ActiveSound", "get_Style", 0) ||
            !IsCall(region[6], OpCodes.Call, "SoundStyle", "IsTheSameAs", 1) ||
            region[2].OpCode != OpCodes.Brfalse_S || region[7].OpCode != OpCodes.Brfalse_S ||
            region[2].Operand != region[7].Operand || region[7].Operand is not Instruction skip || region.Contains(skip))
            throw new InvalidOperationException("SoundPlayer.Play_Inner: unexpected sound instance limit predicates");

        var interior = region.Skip(1).ToHashSet();
        if (code.Any(i => i.Operand is Instruction target && interior.Contains(target) ||
                          i.Operand is Instruction[] targets && targets.Any(interior.Contains)) ||
            play.Body.ExceptionHandlers.Any(h => new[] { h.TryStart, h.TryEnd, h.HandlerStart, h.HandlerEnd, h.FilterStart }.Any(interior.Contains)))
            throw new InvalidOperationException("SoundPlayer.Play_Inner: branch or handler enters a limit predicate");

        // Compare the managed style first. Keep the live state check for matches, and
        // leave enumeration, counts, rerolls and the already-playing victim unchanged.
        int[] order = { 3, 4, 5, 6, 7, 0, 1, 2 };
        var reordered = order.Select(i => (region[i].OpCode, region[i].Operand)).ToArray();
        for (int i = 0; i < region.Length; i++)
        {
            region[i].OpCode = reordered[i].OpCode;
            region[i].Operand = reordered[i].Operand;
        }
        VerifyPatched(play, true, "");
        Console.WriteLine("FIX SoundPlayer.Play_Inner: query live playback state only for matching sound styles");
    }
}
