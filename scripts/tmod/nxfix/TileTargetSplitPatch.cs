using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

// Two-draw tileTarget refresh. Main.DoDraw refreshes tileTarget (Main.RenderTiles) on the renderCount 3
// draw of each four-draw lighting cycle. On a Switch Lite at stock clocks (Fargo's Souls traversal,
// 2026-12-01) one refresh took 18 ms (median; p90 22 ms) and 39% of them pushed their frame past the
// 50 ms vblank: the regular stutter while moving.
//
// The scheduled refresh now draws the top half of the tile rows into a second target
// (NxPerformance.TileTargetSplit) and the next draw draws the bottom half from the same camera
// (Main.screenPosition is set to it for that RenderTiles call), then the targets swap and sceneTilePos
// moves to that camera. Until then the game keeps drawing the previous complete tileTarget.
// The solid pass also fills caches that DoDraw_Tiles_Solid draws every frame (display dolls, hat racks,
// TileCounterType.CustomSolid special points). TileDrawing.NxSwapSolidCaches swaps those with a spare
// set around each half, so the halves fill the spare set and frames in between keep the previous
// complete one; after the bottom half the spare set becomes the live one.
// Tile cracks and the placement preview are drawn over the whole target after the row walk; they are
// skipped on the top half (TileTargetSplit.Slice == 1), so the bottom half draws them once, after every
// row exists, instead of twice over the top half.
// renderNow and out-of-range refreshes cancel a pending split and render in full as before;
// drawToScreen, tile_cache=true and tile_split=false in performance.txt keep the single-draw refresh.
static class TileTargetSplitPatch
{
    public static void Apply(ModuleDefinition module, ModuleDefinition helper)
    {
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var drawing = module.GetType("Terraria.GameContent.Drawing.TileDrawing") ?? throw new InvalidOperationException("TileDrawing not found");
        var split = helper.GetType("NxPerformance.TileTargetSplit") ?? throw new InvalidOperationException("NxPerformance.TileTargetSplit not found");
        MethodReference Split(string name) => module.ImportReference(split.Methods.Single(m => m.Name == name));
        FieldReference SplitField(string name) => module.ImportReference(split.Fields.Single(f => f.Name == name));
        FieldDefinition Field(TypeDefinition type, string name) => type.Fields.SingleOrDefault(f => f.Name == name)
            ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
        var slice = SplitField("Slice");
        var pending = SplitField("Pending");
        var camera = SplitField("Camera");

        var renderTiles = main.Methods.Single(m => m.Name == "RenderTiles" && m.HasBody && !m.IsStatic && m.Parameters.Count == 0);
        var doDraw = main.Methods.Single(m => m.Name == "DoDraw" && m.HasBody);
        var draw = drawing.Methods.Single(m => m.Name == "Draw" && m.HasBody && m.Parameters.Count == 4);
        var preDraw = drawing.Methods.Single(m => m.Name == "PreDrawTiles" && m.HasBody && m.Parameters.Count == 3);
        var clearCached = drawing.Methods.Single(m => m.Name == "ClearCachedTileDraws" && m.HasBody && m.Parameters.Count == 1);
        var blackForTiles = main.Methods.SingleOrDefault(m => m.Name == "NxRenderBlackForTiles")
            ?? throw new InvalidOperationException("apply LightingCyclePatch first");
        var tileTarget = Field(main, "tileTarget");
        var tilesRenderer = Field(main, "TilesRenderer");
        var screenPosition = Field(main, "screenPosition");
        var sceneTilePos = Field(main, "sceneTilePos");
        var offScreenRange = Field(main, "offScreenRange");
        var drawToScreen = Field(main, "drawToScreen");
        var renderNow = Field(main, "renderNow");
        var tileSplit = Field(main, "_NXPerfTileSplit");
        var tileCache = Field(main, "_NXPerfTileCache");
        Require(!tileTarget.IsStatic && !tilesRenderer.IsStatic && screenPosition.IsStatic && sceneTilePos.IsStatic
            && offScreenRange.IsStatic && drawToScreen.IsStatic && renderNow.IsStatic && tileSplit.IsStatic && tileCache.IsStatic,
            "unexpected Main field kinds");
        Require(!main.Methods.Any(m => m.Name == "NxTilesScheduled"), "tile target split already applied");
        var vector2 = screenPosition.FieldType;
        FieldReference Axis(string name) => doDraw.Body.Instructions.Select(i => i.Operand).OfType<FieldReference>()
            .First(f => f.Name == name && f.DeclaringType.FullName == vector2.FullName);
        var x = Axis("X");
        var y = Axis("Y");

        // ---- TileDrawing: spare solid-pass caches and NxSwapSolidCaches -------------------------
        var dolls = Field(drawing, "_displayDollTileEntityPositions");
        var hats = Field(drawing, "_hatRackTileEntityPositions");
        var positions = Field(drawing, "_specialPositions");
        var counts = Field(drawing, "_specialsCount");
        Require(dolls.FieldType.FullName == hats.FieldType.FullName && positions.FieldType is ArrayType { ElementType: ArrayType }
            && counts.FieldType.FullName == "System.Int32[]", "unexpected TileDrawing cache field types");
        int customSolid = Convert.ToInt32(drawing.NestedTypes.Single(t => t.Name == "TileCounterType")
            .Fields.Single(f => f.Name == "CustomSolid").Constant);
        var pointArray = (ArrayType)((ArrayType)positions.FieldType).ElementType;
        var dictionaryCtor = drawing.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody)
            .SelectMany(m => m.Body.Instructions).Where(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference r
                && r.DeclaringType.FullName == dolls.FieldType.FullName && r.Parameters.Count == 0)
            .Select(i => (MethodReference)i.Operand).FirstOrDefault()
            ?? throw new InvalidOperationException("TileDrawing constructor does not create its entity position dictionaries");

        FieldDefinition Spare(string name, TypeReference type)
        {
            var field = new FieldDefinition(name, FieldAttributes.Private, type);
            drawing.Fields.Add(field);
            return field;
        }
        var spareDolls = Spare("_nxSpareDisplayDolls", dolls.FieldType);
        var spareHats = Spare("_nxSpareHatRacks", hats.FieldType);
        var spareCustom = Spare("_nxSpareCustomSolid", pointArray);
        var spareCustomCount = Spare("_nxSpareCustomSolidCount", module.TypeSystem.Int32);

        var swap = new MethodDefinition("NxSwapSolidCaches", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        drawing.Methods.Add(swap);
        {
            var dictionary = new VariableDefinition(dolls.FieldType);
            var array = new VariableDefinition(pointArray);
            var count = new VariableDefinition(module.TypeSystem.Int32);
            foreach (var v in new[] { dictionary, array, count }) swap.Body.Variables.Add(v);
            var il = swap.Body.GetILProcessor();
            var ready = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spareDolls); il.Emit(OpCodes.Brtrue, ready);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, dictionaryCtor); il.Emit(OpCodes.Stfld, spareDolls);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, dictionaryCtor); il.Emit(OpCodes.Stfld, spareHats);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, positions); il.Emit(OpCodes.Ldc_I4, customSolid); il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Newarr, pointArray.ElementType);
            il.Emit(OpCodes.Stfld, spareCustom);
            il.Append(ready);
            foreach (var (live, spare) in new[] { (dolls, spareDolls), (hats, spareHats) })
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, live); il.Emit(OpCodes.Stloc, dictionary);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spare); il.Emit(OpCodes.Stfld, live);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, dictionary); il.Emit(OpCodes.Stfld, spare);
            }
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, positions); il.Emit(OpCodes.Ldc_I4, customSolid); il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, array);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, positions); il.Emit(OpCodes.Ldc_I4, customSolid);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spareCustom); il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, array); il.Emit(OpCodes.Stfld, spareCustom);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, counts); il.Emit(OpCodes.Ldc_I4, customSolid); il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Stloc, count);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, counts); il.Emit(OpCodes.Ldc_I4, customSolid);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spareCustomCount); il.Emit(OpCodes.Stelem_I4);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, count); il.Emit(OpCodes.Stfld, spareCustomCount);
            il.Emit(OpCodes.Ret);
        }

        // Wrappers that skip a call during the bottom half (TileTargetSplit.SecondHalf).
        var secondHalf = module.ImportReference(split.Properties.Single(p => p.Name == "SecondHalf").GetMethod);
        MethodDefinition SkipOnSecondHalf(TypeDefinition owner, string name, MethodReference target, MethodAttributes access)
        {
            var wrapper = new MethodDefinition(name, access | MethodAttributes.HideBySig, module.TypeSystem.Void);
            foreach (var p in target.Parameters) wrapper.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            owner.Methods.Add(wrapper);
            var il = wrapper.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Call, secondHalf);
            il.Emit(OpCodes.Brtrue, ret);
            il.Emit(OpCodes.Ldarg_0);
            for (int i = 0; i < target.Parameters.Count; i++) il.Emit(OpCodes.Ldarg, wrapper.Parameters[i]);
            il.Emit(OpCodes.Call, target);
            il.Append(ret);
            return wrapper;
        }
        var preDrawSliced = SkipOnSecondHalf(drawing, "NxPreDrawTiles", preDraw, MethodAttributes.Public);
        var clearSliced = SkipOnSecondHalf(drawing, "NxClearCachedTileDraws", clearCached, MethodAttributes.Private);
        var blackSliced = SkipOnSecondHalf(main, "NxRenderBlackForTilesSliced", blackForTiles, MethodAttributes.Private);

        // Static wrappers that skip a call during the top half; an instance callee's receiver is argument 0.
        MethodDefinition SkipOnFirstHalf(string name, MethodReference callee, OpCode callOpCode)
        {
            var wrapper = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            if (callee.HasThis)
                wrapper.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, callee.DeclaringType));
            foreach (var p in callee.Parameters) wrapper.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            drawing.Methods.Add(wrapper);
            var il = wrapper.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, slice); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Beq, ret);
            foreach (var p in wrapper.Parameters) il.Emit(OpCodes.Ldarg, p);
            il.Emit(callOpCode, callee);
            il.Append(ret);
            return wrapper;
        }
        MethodDefinition cracksSliced, previewSliced;

        // ---- TileDrawing.Draw: rows of the current half; keep the top half's entity caches --------
        {
            var area = draw.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "GetScreenDrawArea" });
            var lastY = area.Previous;
            var firstY = lastY.Previous;
            Require(firstY.OpCode.Code is Code.Ldloca or Code.Ldloca_S && lastY.OpCode.Code is Code.Ldloca or Code.Ldloca_S,
                "TileDrawing.Draw: unexpected GetScreenDrawArea arguments");
            WidenShortBranches(draw.Body);
            var il = draw.Body.GetILProcessor();
            var clamp = Split("ClampRows");
            il.InsertAfter(area, il.Create(OpCodes.Call, clamp));
            il.InsertAfter(area, il.Create(OpCodes.Ldloca, (VariableDefinition)lastY.Operand));
            il.InsertAfter(area, il.Create(OpCodes.Ldloca, (VariableDefinition)firstY.Operand));
            var clears = draw.Body.Instructions.Where(i => i.Operand == clearCached).ToList();
            Require(clears.Count == 1 && clears[0].OpCode == OpCodes.Call, "TileDrawing.Draw: expected one ClearCachedTileDraws call");
            clears[0].Operand = clearSliced;
            var cracks = draw.Body.Instructions.Where(i => i.Operand is MethodReference { Name: "DrawTileCracks", DeclaringType.FullName: "Terraria.Main" }).ToList();
            var previews = draw.Body.Instructions.Where(i => i.Operand is MethodReference { Name: "DrawPreview", DeclaringType.FullName: "Terraria.TileObject" }).ToList();
            Require(cracks.Count == 2 && cracks.All(c => c.OpCode == OpCodes.Callvirt && c.Operand == cracks[0].Operand)
                && previews.Count == 1 && previews[0].OpCode == OpCodes.Call && !((MethodReference)previews[0].Operand).HasThis,
                "TileDrawing.Draw: expected two Main.DrawTileCracks calls and one TileObject.DrawPreview call");
            cracksSliced = SkipOnFirstHalf("NxDrawTileCracks", (MethodReference)cracks[0].Operand, OpCodes.Callvirt);
            foreach (var c in cracks) { c.OpCode = OpCodes.Call; c.Operand = cracksSliced; }
            previewSliced = SkipOnFirstHalf("NxDrawPreview", (MethodReference)previews[0].Operand, OpCodes.Call);
            previews[0].Operand = previewSliced;
        }

        // ---- Main.RenderTiles: target, clear, black and PreDrawTiles of the current half -----------
        {
            WidenShortBranches(renderTiles.Body);
            var targets = renderTiles.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand == tileTarget).ToList();
            var clears = renderTiles.Body.Instructions.Where(i => i.Operand is MethodReference { Name: "Clear", DeclaringType.Name: "GraphicsDevice" }).ToList();
            var blacks = renderTiles.Body.Instructions.Where(i => i.Operand == blackForTiles).ToList();
            var preDraws = renderTiles.Body.Instructions.Where(i => i.Operand == preDraw).ToList();
            Require(targets.Count == 1 && clears.Count == 1 && clears[0].OpCode == OpCodes.Callvirt && blacks.Count == 1 && preDraws.Count == 1,
                "Main.RenderTiles: unexpected target, clear, RenderBlack or PreDrawTiles calls");
            renderTiles.Body.GetILProcessor().InsertAfter(targets[0], Instruction.Create(OpCodes.Call, Split("Target")));
            clears[0].OpCode = OpCodes.Call;
            clears[0].Operand = Split("Clear");
            blacks[0].Operand = blackSliced;
            preDraws[0].Operand = preDrawSliced;
        }

        // ---- Main helpers ---------------------------------------------------------------------------
        // static bool NxTileSplitAllowed() => _NXPerfTileSplit && !_NXPerfTileCache && !drawToScreen;
        var allowed = new MethodDefinition("NxTileSplitAllowed", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        main.Methods.Add(allowed);
        {
            var il = allowed.Body.GetILProcessor();
            var no = il.Create(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldsfld, tileSplit); il.Emit(OpCodes.Brfalse, no);
            il.Emit(OpCodes.Ldsfld, tileCache); il.Emit(OpCodes.Brtrue, no);
            il.Emit(OpCodes.Ldsfld, drawToScreen); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ret);
            il.Append(no); il.Emit(OpCodes.Ret);
        }

        // Runs RenderTiles for one half inside try/finally { TileTargetSplit.Slice = 0; [extra] }.
        void RenderHalf(ILProcessor il, MethodDefinition method, int half, bool swapBack, Action<ILProcessor> restore)
        {
            var after = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldc_I4, half); il.Emit(OpCodes.Stsfld, slice);
            var tryStart = il.Create(OpCodes.Ldarg_0);
            il.Append(tryStart); il.Emit(OpCodes.Ldfld, tilesRenderer); il.Emit(OpCodes.Callvirt, swap);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, renderTiles);
            if (swapBack) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, tilesRenderer); il.Emit(OpCodes.Callvirt, swap); }
            il.Emit(OpCodes.Leave, after);
            var handlerStart = il.Create(OpCodes.Ldc_I4_0);
            il.Append(handlerStart); il.Emit(OpCodes.Stsfld, slice);
            restore?.Invoke(il);
            il.Emit(OpCodes.Endfinally);
            il.Append(after);
            method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            { TryStart = tryStart, TryEnd = handlerStart, HandlerStart = handlerStart, HandlerEnd = after });
        }

        // bool NxTilesScheduled(): the scheduled refresh; false when only the top half was drawn.
        var scheduled = new MethodDefinition("NxTilesScheduled", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        main.Methods.Add(scheduled);
        {
            var il = scheduled.Body.GetILProcessor();
            var full = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, allowed); il.Emit(OpCodes.Brfalse, full);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, tileTarget); il.Emit(OpCodes.Ldsfld, screenPosition);
            il.Emit(OpCodes.Call, Split("Begin")); il.Emit(OpCodes.Brfalse, full);
            RenderHalf(il, scheduled, 1, swapBack: true, restore: null);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stsfld, pending);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);
            il.Append(full); il.Emit(OpCodes.Call, renderTiles);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);
        }

        // void NxTilesContinue(): the bottom half on the draw after the top half, then the swap.
        var resume = new MethodDefinition("NxTilesContinue", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        main.Methods.Add(resume);
        {
            var saved = new VariableDefinition(vector2);
            resume.Body.Variables.Add(saved);
            var il = resume.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, pending); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stsfld, pending);
            il.Emit(OpCodes.Call, allowed); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, tileTarget); il.Emit(OpCodes.Call, Split("CanFinish")); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldsfld, screenPosition); il.Emit(OpCodes.Stloc, saved);
            il.Emit(OpCodes.Ldsfld, camera); il.Emit(OpCodes.Stsfld, screenPosition);
            RenderHalf(il, resume, 2, swapBack: false, restore: p => { p.Emit(OpCodes.Ldloc, saved); p.Emit(OpCodes.Stsfld, screenPosition); });
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, tileTarget);
            il.Emit(OpCodes.Call, Split("Swap")); il.Emit(OpCodes.Stfld, tileTarget);
            foreach (var axis in new[] { x, y })
            {
                il.Emit(OpCodes.Ldsflda, sceneTilePos);
                il.Emit(OpCodes.Ldsflda, camera); il.Emit(OpCodes.Ldfld, axis);
                il.Emit(OpCodes.Ldsfld, offScreenRange); il.Emit(OpCodes.Conv_R4); il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Stfld, axis);
            }
            il.Append(ret);
        }

        // ---- Main.DoDraw: schedule, continue and cancel ----------------------------------------------
        WidenShortBranches(doDraw.Body);
        var body = doDraw.Body;
        var doIl = body.GetILProcessor();
        void InsertBeforeRetarget(Instruction at, params Instruction[] code)
        {
            foreach (var i in body.Instructions.ToList())
            {
                if (i.Operand == at) i.Operand = code[0];
                else if (i.Operand is Instruction[] many) for (int k = 0; k < many.Length; k++) if (many[k] == at) many[k] = code[0];
            }
            foreach (var h in body.ExceptionHandlers)
            {
                Require(h.TryStart != at && h.HandlerStart != at && h.TryEnd != at && h.HandlerEnd != at, "Main.DoDraw: exception region at a patch point");
            }
            foreach (var i in code) doIl.InsertBefore(at, i);
        }
        var calls = body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand == renderTiles).ToList();
        Require(calls.Count == 3 && calls.All(c => c.Previous.OpCode == OpCodes.Ldarg_0), $"Main.DoDraw: {calls.Count} RenderTiles calls, expected 3");
        bool IsScheduled(Instruction call) => call.Previous.Previous is { OpCode.FlowControl: FlowControl.Cond_Branch } b
            && b.Previous?.OpCode == OpCodes.Ldc_I4_3;
        bool IsRenderNow(Instruction call) => call.Previous.Previous is { OpCode.Code: Code.Call, Operand: MethodReference { Name: "LightTiles" } };
        var scheduledCall = calls.Single(IsScheduled);
        var nowCall = calls.Single(IsRenderNow);
        var forcedCall = calls.Single(c => c != scheduledCall && c != nowCall);

        // Scheduled: if (!NxTilesScheduled()) skip the sceneTilePos update that follows.
        var skip = scheduledCall.Next;
        for (int i = 0; i < 14; i++, skip = skip?.Next)
            Require(skip != null && !(i is 0 or 7 && !(skip.OpCode == OpCodes.Ldsflda && skip.Operand == sceneTilePos))
                && !(i is 6 or 13 && skip.OpCode != OpCodes.Stfld), "Main.DoDraw: scheduled RenderTiles not followed by the sceneTilePos update");
        scheduledCall.Operand = scheduled;
        doIl.InsertAfter(scheduledCall, Instruction.Create(OpCodes.Brfalse, skip!));

        // Cancel a pending split before the renderNow and out-of-range full refreshes.
        foreach (var call in new[] { nowCall, forcedCall })
            InsertBeforeRetarget(call.Previous, Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, pending));

        // Continue: first thing in the scheduled branch (not renderNow), every draw.
        var nowRead = body.Instructions.Single(i => i.OpCode == OpCodes.Ldsfld && i.Operand == renderNow
            && i.Next.OpCode.FlowControl == FlowControl.Cond_Branch && i.Next.OpCode.Code is Code.Brfalse or Code.Brfalse_S);
        var elseStart = (Instruction)nowRead.Next.Operand;
        InsertBeforeRetarget(elseStart, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, resume));

        var problems = new List<string>();
        foreach (var method in new[] { swap, preDrawSliced, clearSliced, blackSliced, cracksSliced, previewSliced, allowed, scheduled, resume, draw, renderTiles, doDraw })
        {
            if (UnderflowingPops(method, problems).Count != 0 || problems.Count != 0)
                throw new InvalidOperationException($"{method.FullName}: stack check failed: " + string.Join("; ", problems));
            VerifyPatched(method, true, "");
        }
        Console.WriteLine("FIX Main.RenderTiles: scheduled tileTarget refresh split over two draws (top half, then bottom half and swap)");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
