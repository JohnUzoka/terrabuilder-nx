using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Cache only map icon tint. RequestTeleportation and its authoritative range check
// remain untouched. Tint can lag a range/tile change by up to 30 game updates.
static class VanillaPylonMapPatch
{
    const uint RefreshUpdates = 30;

    public static void Apply(ModuleDefinition module)
    {
        var layer = module.GetType("Terraria.Map.TeleportPylonsMapLayer")
            ?? throw new InvalidOperationException("Terraria.Map.TeleportPylonsMapLayer not found");
        var draw = layer.Methods.Single(m => m.Name == "Draw" && m.HasBody);
        if (draw.IsStatic || !IsVoid(draw.ReturnType) || draw.Parameters.Count != 2
            || draw.Parameters[0].ParameterType.FullName != "Terraria.Map.MapOverlayDrawContext&"
            || draw.Parameters[1].ParameterType.FullName != "System.String&")
            throw new InvalidOperationException("unexpected TeleportPylonsMapLayer.Draw signature");
        var code = draw.Body.Instructions;
        var calls = code.Where(i => i.Operand is MethodReference
            { Name: "IsPlayerNearAPylon", DeclaringType.FullName: "Terraria.GameContent.TeleportPylonsSystem" }).ToList();
        if (calls.Count != 1 || calls[0].OpCode != OpCodes.Call || code.IndexOf(calls[0]) != 26
            || calls[0].Previous?.OpCode != OpCodes.Call
            || calls[0].Previous?.Operand is not MethodReference { Name: "get_LocalPlayer", DeclaringType.FullName: "Terraria.Main" }
            || draw.Body.ExceptionHandlers.Count != 0)
            throw new InvalidOperationException("TeleportPylonsMapLayer.Draw: expected vanilla IsPlayerNearAPylon(Main.LocalPlayer) call");
        // In 1.4.5.8 this result selects White versus Gray*0.5 in local 6;
        // that color is subsequently passed to DrawClamped/Draw, not click handling.
        if (code[23].Operand is not MethodReference { Name: "get_White", DeclaringType.FullName: "Microsoft.Xna.Framework.Color" }
            || code[24].OpCode != OpCodes.Stloc_S || code[24].Operand is not VariableDefinition tint || tint.Index != 6
            || code[27].OpCode.Code is not (Code.Brtrue or Code.Brtrue_S) || code[27].Operand != code[32]
            || code[28].Operand is not MethodReference { Name: "get_Gray", DeclaringType.FullName: "Microsoft.Xna.Framework.Color" }
            || code[29].OpCode != OpCodes.Ldc_R4 || (float)code[29].Operand != 0.5f
            || code[30].Operand is not MethodReference { Name: "op_Multiply", DeclaringType.FullName: "Microsoft.Xna.Framework.Color" }
            || code[31].OpCode != OpCodes.Stloc_S || code[31].Operand != tint
            || code.Where(i => i.OpCode == OpCodes.Ldloc_S && i.Operand == tint).Count() != 2
            || !code.Any(i => i.Operand is MethodReference { Name: "RequestTeleportation", DeclaringType.FullName: "Terraria.GameContent.TeleportPylonsSystem" }))
            throw new InvalidOperationException("unexpected pylon range result consumer: expected map tint only");
        var nearPylon = (MethodReference)calls[0].Operand;
        if (nearPylon.ReturnType.MetadataType != MetadataType.Boolean || nearPylon.HasThis || nearPylon.Parameters.Count != 1
            || nearPylon.Parameters[0].ParameterType.FullName != "Terraria.Player")
            throw new InvalidOperationException("unexpected IsPlayerNearAPylon signature: " + nearPylon.FullName);
        var player = nearPylon.Parameters[0].ParameterType;
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var updateCount = main.Methods.Single(m => m.Name == "get_GameUpdateCount" && m.IsStatic);
        if (updateCount.HasParameters || updateCount.ReturnType.MetadataType != MetadataType.UInt32)
            throw new InvalidOperationException("unexpected Main.GameUpdateCount signature");
        if (layer.Methods.Any(m => m.Name == "VanillaIsPlayerNearAPylonCached"))
            throw new InvalidOperationException("TeleportPylonsMapLayer already patched");
        var cached = AddStaticField(layer, "_vanillaNearPylon", module.TypeSystem.Boolean);
        var valid = AddStaticField(layer, "_vanillaNearPylonValid", module.TypeSystem.Boolean);
        var walkedAt = AddStaticField(layer, "_vanillaNearPylonUpdate", module.TypeSystem.UInt32);
        var walkedFor = AddStaticField(layer, "_vanillaNearPylonPlayer", player);
        var helper = new MethodDefinition("VanillaIsPlayerNearAPylonCached",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        helper.Parameters.Add(new ParameterDefinition("player", ParameterAttributes.None, player));
        var now = new VariableDefinition(module.TypeSystem.UInt32);
        helper.Body.Variables.Add(now);
        helper.Body.InitLocals = true;
        var il = helper.Body.GetILProcessor();
        var walk = il.Create(OpCodes.Ldarg_0);
        var done = il.Create(OpCodes.Ldsfld, cached);
        foreach (var instruction in new[]
        {
            il.Create(OpCodes.Call, updateCount), il.Create(OpCodes.Stloc, now),
            il.Create(OpCodes.Ldsfld, valid), il.Create(OpCodes.Brfalse, walk),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldsfld, walkedFor), il.Create(OpCodes.Bne_Un, walk),
            il.Create(OpCodes.Ldloc, now), il.Create(OpCodes.Ldsfld, walkedAt), il.Create(OpCodes.Sub),
            il.Create(OpCodes.Ldc_I4, (int)RefreshUpdates), il.Create(OpCodes.Blt_Un, done),
            walk, il.Create(OpCodes.Call, nearPylon), il.Create(OpCodes.Stsfld, cached),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Stsfld, walkedFor),
            il.Create(OpCodes.Ldloc, now), il.Create(OpCodes.Stsfld, walkedAt),
            il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Stsfld, valid),
            done, il.Create(OpCodes.Ret),
        })
            il.Append(instruction);
        layer.Methods.Add(helper);
        VerifyPatched(helper, true, "");
        calls[0].Operand = helper;
        VerifyPatched(draw, true, "");
        Console.WriteLine($"FIX vanilla pylon map tint: cache range check for {RefreshUpdates} updates; teleport validation unchanged");
    }

    static FieldDefinition AddStaticField(TypeDefinition type, string name, TypeReference fieldType)
    {
        if (type.Fields.Any(f => f.Name == name))
            throw new InvalidOperationException(type.FullName + " already has " + name);
        var field = new FieldDefinition(name, FieldAttributes.Private | FieldAttributes.Static, fieldType);
        type.Fields.Add(field);
        return field;
    }
}
