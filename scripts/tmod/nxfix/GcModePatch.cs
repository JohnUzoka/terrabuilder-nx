using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

// Play-time GC soft limit, managed side (native side: launcher/gc_mode.c).
// Main._NXGcPlay(bool) is an internal call that raises SGen's soft heap limit while a world is being
// played and restores the configured one otherwise. Main.DoUpdate asks for play mode when
// Main.gameMenu is false and no save is running; world loading and world generation run on the menu.
// WorldFile.SaveWorld(bool, bool) and Player.SavePlayer(PlayerFileData, bool), which every world and
// player save goes through (autosave, save and quit, server and command saves), switch to the safe
// limit on entry and count themselves in Main._nxGcSaving for their duration (try/finally), so a save's
// allocation burst never runs under the raised limit.
static class GcModePatch
{
    public static void Apply(ModuleDefinition module)
    {
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        Require(!main.Methods.Any(m => m.Name == "_NXGcPlay"), "GC mode patch already applied");
        var gameMenu = main.Fields.Single(f => f.Name == "gameMenu" && f.IsStatic && f.FieldType.MetadataType == MetadataType.Boolean);
        var doUpdate = main.Methods.Single(m => m.Name == "DoUpdate" && m.HasBody && m.Parameters.Count == 1);
        var increment = module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(r =>
            r.FullName == "System.Int32 System.Threading.Interlocked::Increment(System.Int32&)")
            ?? throw new InvalidOperationException("tModLoader.dll has no Interlocked.Increment(ref int) reference");
        var decrement = new MethodReference("Decrement", increment.ReturnType, increment.DeclaringType) { HasThis = false };
        decrement.Parameters.Add(new ParameterDefinition(increment.Parameters[0].ParameterType));

        var play = new MethodDefinition("_NXGcPlay", MethodAttributes.Private | MethodAttributes.Static,
            module.TypeSystem.Void) { ImplAttributes = MethodImplAttributes.InternalCall };
        play.Parameters.Add(new ParameterDefinition("playing", ParameterAttributes.None, module.TypeSystem.Boolean));
        main.Methods.Add(play);
        var playing = new FieldDefinition("_nxGcPlaying", FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Boolean);
        var saving = new FieldDefinition("_nxGcSaving", FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Int32);
        main.Fields.Add(playing);
        main.Fields.Add(saving);

        MethodDefinition Helper(string name, Action<ILProcessor> emit)
        {
            var method = new MethodDefinition(name, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            main.Methods.Add(method);
            emit(method.Body.GetILProcessor());
            return method;
        }
        // NxGcTick (start of DoUpdate): bool want = !gameMenu && _nxGcSaving == 0;
        // if (want != _nxGcPlaying) { _nxGcPlaying = want; _NXGcPlay(want); }
        var tick = Helper("NxGcTick", il =>
        {
            var want = new VariableDefinition(module.TypeSystem.Boolean);
            il.Body.Variables.Add(want);
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, gameMenu); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Ldsfld, saving); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, want);
            il.Emit(OpCodes.Ldloc, want); il.Emit(OpCodes.Ldsfld, playing); il.Emit(OpCodes.Beq, ret);
            il.Emit(OpCodes.Ldloc, want); il.Emit(OpCodes.Stsfld, playing);
            il.Emit(OpCodes.Ldloc, want); il.Emit(OpCodes.Call, play);
            il.Append(ret);
        });
        // NxGcSaveBegin: Interlocked.Increment(ref _nxGcSaving); _nxGcPlaying = false; _NXGcPlay(false);
        var begin = Helper("NxGcSaveBegin", il =>
        {
            il.Emit(OpCodes.Ldsflda, saving); il.Emit(OpCodes.Call, increment); il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stsfld, playing);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Call, play);
            il.Emit(OpCodes.Ret);
        });
        // NxGcSaveEnd: Interlocked.Decrement(ref _nxGcSaving); the next DoUpdate restores play mode.
        var end = Helper("NxGcSaveEnd", il =>
        {
            il.Emit(OpCodes.Ldsflda, saving); il.Emit(OpCodes.Call, decrement); il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        });

        {
            var il = doUpdate.Body.GetILProcessor();
            il.InsertBefore(doUpdate.Body.Instructions[0], il.Create(OpCodes.Call, tick));
        }

        MethodDefinition Save(string type, string name, string firstParameter)
        {
            var owner = module.GetType(type) ?? throw new InvalidOperationException(type + " not found");
            return owner.Methods.Single(m => m.Name == name && m.HasBody && m.Parameters.Count == 2
                && m.Parameters[0].ParameterType.FullName == firstParameter && m.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean);
        }
        var saves = new[] { Save("Terraria.IO.WorldFile", "SaveWorld", "System.Boolean"),
            Save("Terraria.Player", "SavePlayer", "Terraria.IO.PlayerFileData") };
        foreach (var method in saves)
        {
            // Wrap the body: NxGcSaveBegin(); try { body, each ret -> leave } finally { NxGcSaveEnd(); }
            var body = method.Body;
            Require(method.ReturnType.MetadataType == MetadataType.Void, $"{method.FullName}: expected void");
            WidenShortBranches(body);
            var returns = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
            Require(returns.Count > 0 && returns.All(r => !body.ExceptionHandlers.Any(h =>
                Inside(body, r, h.TryStart, h.TryEnd) || Inside(body, r, h.HandlerStart, h.HandlerEnd))),
                $"{method.FullName}: a ret inside a protected region");
            var il = body.GetILProcessor();
            var first = body.Instructions[0];
            var done = il.Create(OpCodes.Ret);
            var handler = il.Create(OpCodes.Call, end);
            foreach (var r in returns) { r.OpCode = OpCodes.Leave; r.Operand = done; }
            il.InsertBefore(first, il.Create(OpCodes.Call, begin));
            il.Append(handler);
            il.Append(il.Create(OpCodes.Endfinally));
            il.Append(done);
            body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            { TryStart = first, TryEnd = handler, HandlerStart = handler, HandlerEnd = done });
        }

        var problems = new List<string>();
        foreach (var method in new[] { tick, begin, end, doUpdate }.Concat(saves))
        {
            if (UnderflowingPops(method, problems).Count != 0 || problems.Count != 0)
                throw new InvalidOperationException($"{method.FullName}: stack check failed: " + string.Join("; ", problems));
            VerifyPatched(method, true, "");
        }
        Console.WriteLine("FIX GC mode: raised soft heap limit in play, configured limit on menus, loading and saves");
    }

    static bool Inside(MethodBody body, Instruction i, Instruction start, Instruction end)
    {
        int at = body.Instructions.IndexOf(i);
        return at >= body.Instructions.IndexOf(start) && (end == null || at < body.Instructions.IndexOf(end));
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
