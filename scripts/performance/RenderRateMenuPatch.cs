using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class ViewAndPacingPatch
{
    const string RenderRateKey = "NxRenderRate";
    const string PreferencesName = "Terraria.IO.Preferences";
    const string IngameOptionsName = "Terraria.IngameOptions";
    const int TitleVideoMenuMode = 1111;

    static void PatchRenderRatePreferences(ModuleDefinition module, TypeDefinition main, Dictionary<string, MethodDefinition> runtime,
        MethodDefinition save)
    {
        var configuration = main.Fields.Single(f => f.Name == "Configuration" && f.IsStatic && f.FieldType.FullName == PreferencesName);
        var preferences = module.GetType(PreferencesName);
        var get = new GenericInstanceMethod(preferences.Methods.Single(m => m.Name == "Get" && m.HasGenericParameters &&
            m.Parameters.Count == 2 && m.Parameters[1].ParameterType is GenericParameter));
        get.GenericArguments.Add(module.TypeSystem.Int32);
        var put = Method(preferences, "Put", "System.Void", "System.String", "System.Object");
        var selected = main.Fields.Single(f => f.Name == "_NXPerfSelectedRenderFps");

        // Read immediately after Configuration.Load: LoadSettings can call SaveSettings
        // before Initialize finishes. That save clears and rebuilds Configuration.
        var load = Method(main, "LoadSettings", "System.Void");
        var loaded = Calls(load, PreferencesName, "Load").Single().Next;
        Require(loaded.OpCode == OpCodes.Pop, "unexpected native config load result");
        InsertAfter(load, loaded,
            Instruction.Create(OpCodes.Ldsfld, configuration), Instruction.Create(OpCodes.Ldstr, RenderRateKey),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Callvirt, get),
            Instruction.Create(OpCodes.Call, runtime["_NXPerfReadRenderRate"]));

        var saveCall = Calls(save, PreferencesName, "Save").Single();
        var saveConfig = saveCall.Previous.Previous;
        Require(saveCall.Previous.OpCode == OpCodes.Ldc_I4_1 && IsFieldAccess(saveConfig, OpCodes.Ldsfld, main.FullName, configuration.Name),
            "unexpected native config save receiver");
        // Rewrite the entry instruction so every branch to the save sees the new key.
        // Leave it absent until explicitly selected, keeping performance.txt's fallback live.
        saveConfig.Operand = selected;
        var loadConfiguration = Instruction.Create(OpCodes.Ldsfld, configuration);
        InsertAfter(save, saveConfig,
            Instruction.Create(OpCodes.Brfalse, loadConfiguration), Instruction.Create(OpCodes.Ldsfld, configuration),
            Instruction.Create(OpCodes.Ldstr, RenderRateKey), Instruction.Create(OpCodes.Ldsfld, selected),
            Instruction.Create(OpCodes.Box, module.TypeSystem.Int32), Instruction.Create(OpCodes.Callvirt, put), loadConfiguration);
        WidenBranches(load);
        WidenBranches(save);
    }

    static void PatchRenderRateMenu(ModuleDefinition module, MethodDefinition label, MethodDefinition cycle)
    {
        var options = module.GetType(IngameOptionsName);
        var draw = Method(options, "Draw", "System.Void", "Terraria.Main", "Microsoft.Xna.Framework.Graphics.SpriteBatch");
        var instructions = draw.Body.Instructions;
        var drawRightSide = Calls(draw, IngameOptionsName, "DrawRightSide");
        var category = instructions.Single(i => i.OpCode == OpCodes.Switch &&
            IsFieldAccess(i.Previous.Previous.Previous, OpCodes.Ldsfld, IngameOptionsName, "category"));
        var categories = (Instruction[])category.Operand;
        Require(categories.Length == 4, "unexpected in-game settings category count");
        // Category 2 is Video. Its slot count controls spacing and the stock gamepad link loop.
        var count = categories[2];
        Require(count.OpCode == OpCodes.Ldc_I4_S && (sbyte)count.Operand == (module.Assembly.Name.Name == "Terraria" ? 14 : 12) &&
            count.Next.OpCode == OpCodes.Stloc_S, "unexpected in-game Video slot count");
        count.Operand = (sbyte)((sbyte)count.Operand + 1);

        var frameSkipRead = instructions.Single(i => IsFieldAccess(i, OpCodes.Ldsfld, "Terraria.Main", "FrameSkipMode"));
        var optionText = frameSkipRead.Next.Next.Next;
        var frameSkipCycle = Calls(draw, "Terraria.Main", "CycleFrameSkipMode").Single();
        var frameSkipDraw = drawRightSide.Last(i => instructions.IndexOf(i) < instructions.IndexOf(frameSkipCycle));
        var hoverBranch = frameSkipDraw.Next;
        var hoverIndex = hoverBranch.Next;
        var hoverStore = hoverIndex.Next;
        var click = hoverStore.Next;
        var clickBranch = click.Next;
        var increment = frameSkipCycle.Next;
        var storeIndex = increment.Next.Next.Next;
        var lightRow = storeIndex.Next;
        Require(IsCall(optionText, "Terraria.Localization.LocalizedText", "get_Value") &&
            hoverBranch.OpCode == OpCodes.Brfalse_S && hoverBranch.Operand == increment &&
            hoverIndex.OpCode == OpCodes.Ldloc_S && IsFieldAccess(hoverStore, OpCodes.Stsfld, IngameOptionsName, "rightHover") &&
            click.OpCode == OpCodes.Ldloc_S && ((VariableDefinition)click.Operand).VariableType.MetadataType == MetadataType.Boolean &&
            clickBranch.OpCode == OpCodes.Brfalse_S && clickBranch.Operand == increment && clickBranch.Next == frameSkipCycle &&
            increment.OpCode == OpCodes.Ldloc_S && increment.Operand == hoverIndex.Operand &&
            increment.Next.OpCode == OpCodes.Ldc_I4_1 && increment.Next.Next.OpCode == OpCodes.Add &&
            storeIndex.OpCode == OpCodes.Stloc_S && storeIndex.Operand == increment.Operand &&
            lightRow.OpCode == OpCodes.Ldarg_1 && lightRow.Next.OpCode == OpCodes.Ldstr && (string)lightRow.Next.Operand == "UI.LightMode_",
            "unexpected in-game Frame Skip row shape");

        // Reuse the stock row arguments, mouse/touch hit testing, hover state and click
        // signal (gamepad Confirm is also routed to this signal by PlayerInput).
        var il = draw.Body.GetILProcessor();
        var next = Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)increment.Operand);
        il.InsertBefore(lightRow, Instruction.Create(OpCodes.Ldarg_1));
        il.InsertBefore(lightRow, Instruction.Create(OpCodes.Call, label));
        for (var i = optionText.Next; i != hoverBranch; i = i.Next)
        {
            Require(i.OpCode.FlowControl is FlowControl.Next or FlowControl.Call, "unexpected branch in right-row draw arguments");
            var copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = i.OpCode;
            copy.Operand = i.Operand;
            il.InsertBefore(lightRow, copy);
        }
        foreach (var instruction in new[] {
            Instruction.Create(OpCodes.Brfalse, next), Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)hoverIndex.Operand),
            Instruction.Create(OpCodes.Stsfld, (FieldReference)hoverStore.Operand),
            Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)click.Operand), Instruction.Create(OpCodes.Brfalse, next),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, cycle),
            next, Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Stloc_S, (VariableDefinition)storeIndex.Operand),
        }) il.InsertBefore(lightRow, instruction);
        WidenBranches(draw);
    }

    static void PatchTitleRenderRateMenu(TypeDefinition main, MethodDefinition label, MethodDefinition cycle)
    {
        var draw = Method(main, "DrawMenu", "System.Void", "Microsoft.Xna.Framework.GameTime");
        var stockCycle = Calls(draw, main.FullName, "CycleFrameSkipMode").Single();
        var read = draw.Body.Instructions.Single(i => IsFieldAccess(i, OpCodes.Ldsfld, main.FullName, "FrameSkipMode"));
        var row = read.Previous.Previous.Previous.Previous;
        var index = row.Next;
        var storeText = read.Next.Next.Next.Next;
        var select = storeText.Next;
        var branch = select.Next.Next.Next;
        var increment = stockCycle.Next;
        var storeIndex = increment.Next.Next.Next;
        var nextRow = storeIndex.Next;
        Require(row.OpCode == OpCodes.Ldloc_S && index.OpCode == OpCodes.Ldloc_S &&
            storeText.OpCode == OpCodes.Stelem_Ref && select.OpCode == OpCodes.Ldarg_0 &&
            IsFieldAccess(select.Next, OpCodes.Ldfld, main.FullName, "selectedMenu") &&
            select.Next.Next.Operand == index.Operand && branch.OpCode == OpCodes.Bne_Un_S &&
            branch.Operand == increment && increment.Operand == index.Operand &&
            increment.Next.OpCode == OpCodes.Ldc_I4_1 && increment.Next.Next.OpCode == OpCodes.Add &&
            storeIndex.OpCode == OpCodes.Stloc_S && storeIndex.Operand == index.Operand &&
            nextRow.OpCode == OpCodes.Ldloc_S && nextRow.Operand == row.Operand &&
            nextRow.Next.Next.OpCode == OpCodes.Ldstr && (string)nextRow.Next.Next.Operand == "UI.LightMode_",
            "unexpected title Video Frame Skip row");

        // Video's later rows, its Back row and the row count (num5) all follow the running row
        // index, so one more increment moves them down together. tModLoader (1.4.4 base) has one
        // increment fewer: as in stock 1.4.4, its Back row overwrites the Effects row's slot.
        var instructions = draw.Body.Instructions;
        var guard = instructions.Single(i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == TitleVideoMenuMode &&
            IsFieldAccess(i.Previous, OpCodes.Ldsfld, main.FullName, "menuMode") && i.Next.OpCode == OpCodes.Bne_Un);
        var start = instructions.IndexOf(guard);
        var end = instructions.IndexOf((Instruction)guard.Next.Operand);
        var block = instructions.Skip(start).Take(end - start).ToArray();
        bool IsIncrement(Instruction i, object local) => i.OpCode == OpCodes.Ldloc_S && i.Operand == local &&
            i.Next.OpCode == OpCodes.Ldc_I4_1 && i.Next.Next.OpCode == OpCodes.Add && i.Next.Next.Next.OpCode == OpCodes.Stloc_S;
        var increments = block.Count(i => IsIncrement(i, index.Operand) && i.Next.Next.Next.Operand == index.Operand);
        var back = block.Single(i => i.OpCode == OpCodes.Ldloc_S && i.Operand == index.Operand &&
            i.Next.OpCode == OpCodes.Stloc_S && i.Next.Operand != index.Operand).Next;
        var backRow = back.Next.Next;
        var maxItems = Method(main, ".cctor", "System.Void").Body.Instructions
            .Single(i => IsFieldAccess(i, OpCodes.Stsfld, main.FullName, "maxMenuItems")).Previous;
        Require(start < instructions.IndexOf(row) && instructions.IndexOf(nextRow) < end &&
            increments == (main.Module.Assembly.Name.Name == "Terraria" ? 10 : 9) &&
            back.Next.OpCode == OpCodes.Ldloc_S && back.Next.Operand == back.Operand && backRow.OpCode == OpCodes.Stloc_S &&
            block.Any(i => IsIncrement(i, backRow.Operand) && i.Next.Next.Next.Operand != backRow.Operand) &&
            maxItems.OpCode == OpCodes.Ldc_I4_S && increments + 2 <= (sbyte)maxItems.Operand,
            "unexpected title Video row count");

        var advance = Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)index.Operand);
        var il = draw.Body.GetILProcessor();
        void Insert(Instruction i) => il.InsertBefore(nextRow, i);
        Insert(Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)row.Operand));
        Insert(Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)index.Operand));
        Insert(Instruction.Create(OpCodes.Call, label));
        Insert(Instruction.Create(OpCodes.Stelem_Ref));
        Insert(Instruction.Create(OpCodes.Ldarg_0));
        Insert(Instruction.Create(OpCodes.Ldfld, (FieldReference)select.Next.Operand));
        Insert(Instruction.Create(OpCodes.Ldloc_S, (VariableDefinition)index.Operand));
        Insert(Instruction.Create(OpCodes.Bne_Un, advance));
        for (var i = branch.Next; i != stockCycle; i = i.Next)
        {
            Require(i.OpCode.FlowControl is FlowControl.Next or FlowControl.Call, "unexpected title Video activation");
            var copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = i.OpCode;
            copy.Operand = i.Operand;
            Insert(copy);
        }
        Insert(Instruction.Create(OpCodes.Ldarg_0));
        Insert(Instruction.Create(OpCodes.Call, cycle));
        Insert(advance);
        Insert(Instruction.Create(OpCodes.Ldc_I4_1));
        Insert(Instruction.Create(OpCodes.Add));
        Insert(Instruction.Create(OpCodes.Stloc_S, (VariableDefinition)index.Operand));
        WidenBranches(draw);
    }

    static bool IsFieldAccess(Instruction instruction, OpCode opcode, string type, string name) =>
        instruction.OpCode == opcode && instruction.Operand is FieldReference field && field.DeclaringType.FullName == type && field.Name == name;

    static void InsertAfter(MethodDefinition method, Instruction anchor, params Instruction[] instructions)
    {
        var il = method.Body.GetILProcessor();
        foreach (var instruction in instructions)
        {
            il.InsertAfter(anchor, instruction);
            anchor = instruction;
        }
    }
}
