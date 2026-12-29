using System.Diagnostics.CodeAnalysis;
using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Keep a conservative lower bound on the lowest inactive vanilla dust slot. Every active write
// is intercepted, all object-replacement/index-initialization sites reset the bound, and the
// original NewDust walk/random draws remain unchanged apart from skipping proven-active slots.
static class VanillaDustSlotPatch
{
    public static void Apply(ModuleDefinition module)
    {
        var dust = module.GetType("Terraria.Dust") ?? throw new InvalidOperationException("Terraria.Dust not found");
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var active = dust.Fields.Single(f => f.Name == "active" && !f.IsStatic && f.FieldType.MetadataType == MetadataType.Boolean);
        var dustIndex = dust.Fields.Single(f => f.Name == "dustIndex" && !f.IsStatic && f.FieldType.MetadataType == MetadataType.Int32);
        if (dust.Methods.Any(m => m.Name is "NxSetActive" or "NxNewDust" or "NxSetDustIndex"))
            throw new InvalidOperationException("Terraria.Dust already has slot helpers");
        var allMethods = AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
        if (allMethods.Any(m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldflda
            && (IsField(i.Operand, active) || IsField(i.Operand, dustIndex)))))
            throw new InvalidOperationException("unexpected writable address of Dust.active/dustIndex");
        if (dust.Fields.Any(f => f.Name == "_nxFirstFree"))
            throw new InvalidOperationException("Terraria.Dust already has _nxFirstFree");
        var firstFree = new FieldDefinition("_nxFirstFree", FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Int32);
        dust.Fields.Add(firstFree);

        // internal static void NxSetActive(Dust dust, bool value)
        // { dust.active = value; if (!value && (uint)dust.dustIndex < (uint)_nxFirstFree) _nxFirstFree = dust.dustIndex; }
        // Internal, not private: Main.DrawDust and Main.DrawCapture call it (Mono throws MethodAccessException otherwise).
        var setActive = new MethodDefinition("NxSetActive",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        setActive.Parameters.Add(new ParameterDefinition("dust", ParameterAttributes.None, dust));
        setActive.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, module.TypeSystem.Boolean));
        var s = setActive.Body.GetILProcessor();
        var done = s.Create(OpCodes.Ret);
        foreach (var instruction in new[]
        {
            s.Create(OpCodes.Ldarg_0), s.Create(OpCodes.Ldarg_1), s.Create(OpCodes.Stfld, active),
            s.Create(OpCodes.Ldarg_1), s.Create(OpCodes.Brtrue, done),
            s.Create(OpCodes.Ldarg_0), s.Create(OpCodes.Ldfld, dustIndex),
            s.Create(OpCodes.Ldsfld, firstFree), s.Create(OpCodes.Bge_Un, done),
            s.Create(OpCodes.Ldarg_0), s.Create(OpCodes.Ldfld, dustIndex), s.Create(OpCodes.Stsfld, firstFree),
            done,
        })
            s.Append(instruction);
        dust.Methods.Add(setActive);
        VerifyPatched(setActive, true, "");

        PatchNewDust(dust, main, active, firstFree);

        // Guard every 1.4.5.8 write, including UI-only dust and snapshot restoration. UI dust is
        // outside Main.dust, so it can only conservatively lower the bound, never raise it.
        var types = AllTypes(module.Types).ToDictionary(t => t.FullName);
        var writers = new[]
        {
            (dust, "NewDust", 3), (dust, "UpdateDust", 8), (dust, "CloneDust", 1),
            (main, "DrawDust", 2), (main, "DrawCapture", 1),
            (types["Terraria.DelegateMethods/Mount"], "BatDashDust", 1),
            (types["Terraria.DelegateMethods/Mount"], "PixieDashDust", 1),
            (types["Terraria.Testing.StateSnapshot/<>c"], "<.cctor>b__2_9", 1),
            (types["Terraria.GameContent.UI.UIDust"], "NewDust", 1),
            (types["Terraria.GameContent.UI.UIDust"], "CloneDust", 1),
            (types["Terraria.GameContent.UI.UIDust"], "UpdateDust", 2),
            (types["Terraria.GameContent.UI.UIDust"], "DrawDust", 1),
        };
        foreach (var (type, name, expected) in writers)
        {
            var methods = type.Methods.Where(m => m.Name == name && m.HasBody).ToList();
            var stores = methods.SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode == OpCodes.Stfld && IsField(i.Operand, active)).ToList();
            if (stores.Count != expected)
                throw new InvalidOperationException($"{type.Name}.{name}: {stores.Count} Dust.active writes, expected {expected}");
            foreach (var store in stores)
            {
                store.OpCode = OpCodes.Call;
                store.Operand = setActive;
            }
            foreach (var method in methods)
                VerifyPatched(method, true, "");
        }
        var unexpected = AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody
            && m != setActive
            && m.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && IsField(i.Operand, active))).Select(m => m.FullName).ToList();
        if (unexpected.Count > 0)
            throw new InvalidOperationException("unpatched Dust.active writes: " + string.Join(", ", unexpected));

        // In 1.4.5.8 NoPooling can replace a Main.dust element inside NewDust itself. Reset at
        // every guarded constructor call, not just world initialization. Replacing the opcode
        // preserves any branch/EH target and any array/index values already on the stack.
        var construct = new MethodDefinition("NxNewDust",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, dust);
        dust.Methods.Add(construct);
        var ctor = dust.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
        var constructIl = construct.Body.GetILProcessor();
        constructIl.Emit(OpCodes.Ldc_I4_0); constructIl.Emit(OpCodes.Stsfld, firstFree);
        constructIl.Emit(OpCodes.Newobj, ctor); constructIl.Emit(OpCodes.Ret);
        VerifyPatched(construct, true, "");
        var constructors = allMethods.SelectMany(m => m.Body.Instructions.Select(i => (Method: m, Instruction: i)))
            .Where(s => s.Instruction.OpCode == OpCodes.Newobj && s.Instruction.Operand is MethodReference c
                && c.DeclaringType.FullName == dust.FullName).ToList();
        var expectedConstructors = new[]
        {
            "Terraria.Projectile::HandleMovement", "Terraria.Dust::NewDust", "Terraria.Main::Initialize_Entities",
            "Terraria.Main::UpdateWorld_Dust", "Terraria.WorldGen::clearWorld", "Terraria.GameContent.UI.UIDust::Clear",
        };
        if (!constructors.Select(s => s.Method.DeclaringType.FullName + "::" + s.Method.Name).OrderBy(n => n)
            .SequenceEqual(expectedConstructors.OrderBy(n => n)) || constructors.Any(s => s.Instruction.Operand != ctor))
            throw new InvalidOperationException("unexpected Dust construction sites/signatures");
        foreach (var site in constructors)
        {
            site.Instruction.OpCode = OpCodes.Call;
            site.Instruction.Operand = construct;
            VerifyPatched(site.Method, true, "");
        }

        var setIndex = new MethodDefinition("NxSetDustIndex",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        setIndex.Parameters.Add(new ParameterDefinition("dust", ParameterAttributes.None, dust));
        setIndex.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, module.TypeSystem.Int32));
        dust.Methods.Add(setIndex);
        var indexIl = setIndex.Body.GetILProcessor();
        indexIl.Emit(OpCodes.Ldarg_0); indexIl.Emit(OpCodes.Ldarg_1); indexIl.Emit(OpCodes.Stfld, dustIndex);
        indexIl.Emit(OpCodes.Ldc_I4_0); indexIl.Emit(OpCodes.Stsfld, firstFree); indexIl.Emit(OpCodes.Ret);
        VerifyPatched(setIndex, true, "");
        var indexStores = allMethods.SelectMany(m => m.Body.Instructions.Select(i => (Method: m, Instruction: i)))
            .Where(s => s.Instruction.OpCode == OpCodes.Stfld && IsField(s.Instruction.Operand, dustIndex)).ToList();
        var expectedIndexWriters = new[] { "Terraria.Main::Initialize_Entities", "Terraria.Main::UpdateWorld_Dust", "Terraria.WorldGen::clearWorld" };
        if (!indexStores.Select(s => s.Method.DeclaringType.FullName + "::" + s.Method.Name).OrderBy(n => n)
            .SequenceEqual(expectedIndexWriters.OrderBy(n => n)))
            throw new InvalidOperationException("unexpected Dust.dustIndex writers");
        foreach (var site in indexStores)
        {
            site.Instruction.OpCode = OpCodes.Call;
            site.Instruction.Operand = setIndex;
            VerifyPatched(site.Method, true, "");
        }
        var arrayWrites = allMethods.SelectMany(m => m.Body.Instructions.Select(i => (Method: m, Instruction: i)))
            .Where(s => s.Instruction.OpCode == OpCodes.Stsfld && s.Instruction.Operand is FieldReference f
                && f.Name == "dust" && f.DeclaringType.FullName == main.FullName).ToList();
        if (arrayWrites.Count != 1 || arrayWrites[0].Method.DeclaringType != main || arrayWrites[0].Method.Name != ".cctor"
            || allMethods.Any(m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsflda
                && i.Operand is FieldReference f && f.Name == "dust" && f.DeclaringType.FullName == main.FullName)))
            throw new InvalidOperationException("unexpected Main.dust array replacement/address");

        // Retain the original patch's conservative per-update reset.
        var update = dust.Methods.Single(m => m.Name == "UpdateDust" && m.HasBody);
        var body = update.Body;
        if (body.ExceptionHandlers.Any(h => h.TryEnd == null || h.HandlerEnd == null))
            throw new InvalidOperationException("Dust.UpdateDust: an exception handler runs to the end of the method");
        WidenShortBranches(body);
        var il = body.GetILProcessor();
        var reset = il.Create(OpCodes.Ldc_I4_0);
        var rets = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        if (rets.Count == 0)
            throw new InvalidOperationException("Dust.UpdateDust has no ret");
        foreach (var ret in rets)
        {
            ret.OpCode = OpCodes.Br;
            ret.Operand = reset;
        }
        il.Append(reset);
        il.Append(il.Create(OpCodes.Stsfld, firstFree));
        il.Append(il.Create(OpCodes.Ret));
        VerifyPatched(update, true, "");
        Console.WriteLine($"FIX Dust.NewDust: same lowest free slot using Dust._nxFirstFree; 23 active writes, 6 construction sites and 3 index writes covered; UpdateDust resets at its {rets.Count} returns");
    }

    static void PatchNewDust(TypeDefinition dust, TypeDefinition main, FieldDefinition active, FieldDefinition firstFree)
    {
        var newDust = dust.Methods.Single(m => m.Name == "NewDust" && m.HasBody && m.IsStatic
            && m.ReturnType.FullName == "System.Int32" && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(new[]
            {
                "Microsoft.Xna.Framework.Vector2", "System.Int32", "System.Int32", "System.Int32", "System.Single",
                "System.Single", "System.Int32", "Microsoft.Xna.Framework.Color", "System.Single",
            }));
        var body = newDust.Body;
        var reads = body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld && IsField(i.Operand, active)).ToList();
        if (reads.Count != 1)
            throw new InvalidOperationException($"Dust.NewDust: {reads.Count} Dust.active reads, expected 1");
        // Loop body: ldsfld Main.dust; ldloc i; ldelem.ref; stloc d; ldloc d; ldfld active; brtrue next
        var check = reads[0];
        var skip = check.Next;
        var loadDust = check.Previous;
        var storeDust = loadDust?.Previous;
        var element = storeDust?.Previous;
        var loadIndex = element?.Previous;
        var loadArray = loadIndex?.Previous;
        if (skip?.OpCode.Code is not (Code.Brtrue or Code.Brtrue_S) || element?.OpCode != OpCodes.Ldelem_Ref
            || loadArray?.Operand is not FieldReference { Name: "dust" } arrayField || arrayField.DeclaringType.FullName != main.FullName
            || !IsLocalLoad(loadIndex, out var index) || !IsLocalStore(storeDust, out var dustLocal) || !IsLocalLoad(loadDust, out var dustLoaded)
            || dustLocal != dustLoaded)
            throw new InvalidOperationException("Dust.NewDust: unexpected slot loop shape at " + check);
        var inits = body.Instructions.Where(i => IsLocalStore(i, out var v) && v == index && i.Previous?.OpCode == OpCodes.Ldc_I4_0).ToList();
        var writes = body.Instructions.Count(i => IsLocalStore(i, out var v) && v == index);
        if (inits.Count != 1 || writes != 2)
            throw new InvalidOperationException($"Dust.NewDust: slot index has {inits.Count} zero inits and {writes} writes, expected 1 and 2");
        var free = skip.Next;
        if (body.Instructions.Any(i => i.Operand == free || i.Operand is Instruction[] targets && targets.Contains(free))
            || body.ExceptionHandlers.Any(h => h.TryStart == free || h.HandlerStart == free))
            throw new InvalidOperationException("Dust.NewDust: the free-slot path is a branch target");

        WidenShortBranches(body);
        var init = inits[0].Previous;
        init.OpCode = OpCodes.Ldsfld; // i = _nxFirstFree instead of 0
        init.Operand = firstFree;
        var il = body.GetILProcessor();
        il.InsertBefore(free, il.Create(OpCodes.Ldloc, index));
        il.InsertBefore(free, il.Create(OpCodes.Stsfld, firstFree)); // every slot below i is active
        VerifyPatched(newDust, true, "");
    }

    static bool IsField(object operand, FieldDefinition field) =>
        operand is FieldReference f && f.Name == field.Name && f.DeclaringType.FullName == field.DeclaringType.FullName;

    static bool IsLocalLoad(Instruction? i, [NotNullWhen(true)] out VariableDefinition? variable)
    {
        variable = i?.OpCode.Code is Code.Ldloc or Code.Ldloc_S ? (VariableDefinition)i.Operand : null;
        return variable != null;
    }


    static bool IsLocalStore(Instruction? i, [NotNullWhen(true)] out VariableDefinition? variable)
    {
        variable = i?.OpCode.Code is Code.Stloc or Code.Stloc_S ? (VariableDefinition)i.Operand : null;
        return variable != null;
    }
}
