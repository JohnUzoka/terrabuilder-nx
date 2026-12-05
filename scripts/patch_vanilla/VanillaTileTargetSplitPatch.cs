using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Two-draw tileTarget refresh (vanilla port of scripts/tmod/nxfix/TileTargetSplitPatch.cs). The
// solid tile layer is refreshed on the renderCount 3 draw of each four-draw lighting cycle; on a
// Switch Lite at stock clocks one refresh took 18 ms (median; p90 22 ms, tModLoader traversal
// profile, 2026-12-01) and pushed 39% of its frames past the 50 ms vblank.
//
// The scheduled refresh now draws the top half of the tile rows into a second target
// (NxPerformance.TileTargetSplit) and the next draw draws the bottom half from the same camera
// (Main.screenPosition is set to it for that refresh), then the targets swap. Until then the game
// keeps drawing the previous complete tileTarget at its old position.
// The solid pass also fills the display doll and hat rack caches that DoDraw_Tiles_Solid draws
// every frame (PostDrawTiles(true)). TileDrawing.NxSwapSolidCaches swaps those with a spare set
// around each half, so the halves fill the spare set and frames in between keep the previous
// complete one; after the bottom half the spare set becomes the live one.
// renderNow and out-of-range refreshes cancel a pending split and render in full as before, and a
// scheduled refresh whose current target is already out of range renders in full (otherwise the
// out-of-range check that follows it in the same draw would redo the whole layer after the top half);
// drawToScreen, tile_cache=true and tile_split=false in performance.txt keep the single-draw refresh.
//
// 1.4.5.8 differences from tModLoader's 1.4.4 base:
// - Main.RenderToTargets refreshes every layer through WorldSceneLayerTarget.UpdateContent, which
//   binds, clears and positions the layer's private target and recentres screenPosition around
//   Main.Camera (itself screenPosition + screen size / 2). The target swap, clear and position
//   hooks therefore live in UpdateContent; the top half leaves the layer's position unchanged, as
//   tModLoader's patch skips the sceneTilePos update. There is no sceneTilePos.
// - The renderCount 3 site is shared with renderNow (`renderNow || renderCount == 3`), so the
//   scheduled helper checks renderNow itself. NxTilesContinue runs at the top of RenderToTargets
//   on draws without renderNow; it reuses the scheduled site's RenderTiles delegate.
// - TileDrawing.Draw has no PreDrawTiles and RenderBlack is a no-op (TileDrawingBase.DrawOwnBlacks
//   draws blacks per tile in the row walk), so nothing outside the row walk needs skipping on the
//   bottom half except ClearCachedTileDraws(true). The solid pass has no CustomSolid special points
//   (tModLoader-only); 1.4.5.8 tree/grass/vine points come from the non-solid pass.
// - Tile cracks and the placement preview are drawn over the whole target after the row walk;
//   they are drawn on the bottom half only (after every row exists), not twice.
static class VanillaTileTargetSplitPatch
{
    public static void Apply(ModuleDefinition module, ModuleDefinition helper)
    {
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var drawing = module.GetType("Terraria.GameContent.Drawing.TileDrawing") ?? throw new InvalidOperationException("TileDrawing not found");
        var layer = module.GetType("Terraria.Graphics.WorldSceneLayerTarget") ?? throw new InvalidOperationException("WorldSceneLayerTarget not found");
        var split = helper.GetType("NxPerformance.TileTargetSplit") ?? throw new InvalidOperationException("NxPerformance.TileTargetSplit not found");
        MethodReference Split(string name) => module.ImportReference(split.Methods.Single(m => m.Name == name));
        FieldReference SplitField(string name) => module.ImportReference(split.Fields.Single(f => f.Name == name));
        FieldDefinition Field(TypeDefinition type, string name) => type.Fields.SingleOrDefault(f => f.Name == name)
            ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
        var slice = SplitField("Slice");
        var pending = SplitField("Pending");
        var camera = SplitField("Camera");

        var renderTiles = main.Methods.Single(m => m.Name == "RenderTiles" && m.HasBody && !m.IsStatic && m.Parameters.Count == 0);
        var renderToTargets = main.Methods.Single(m => m.Name == "RenderToTargets" && m.HasBody && !m.IsStatic && m.Parameters.Count == 0);
        var draw = drawing.Methods.Single(m => m.Name == "Draw" && m.HasBody && m.Parameters.Count == 3);
        var clearCached = drawing.Methods.Single(m => m.Name == "ClearCachedTileDraws" && m.HasBody && m.Parameters.Count == 1);
        var postDraw = drawing.Methods.Single(m => m.Name == "PostDrawTiles" && m.HasBody && m.Parameters.Count == 1);
        var updateContent = layer.Methods.Single(m => m.Name == "UpdateContent" && m.HasBody && !m.IsStatic && m.Parameters.Count == 1);
        var offscreen = layer.Methods.Single(m => m.Name == "get_IsPartiallyOffscreen" && m.HasBody && !m.IsStatic && m.Parameters.Count == 0
            && m.ReturnType.MetadataType == MetadataType.Boolean);
        Require(IsVoid(renderTiles.ReturnType) && IsVoid(renderToTargets.ReturnType) && IsVoid(updateContent.ReturnType)
            && updateContent.Parameters[0].ParameterType.FullName == "System.Action", "unexpected RenderTiles/RenderToTargets/UpdateContent signatures");
        var instance = Field(main, "instance");
        var tileTarget = Field(main, "tileTarget");
        var tilesRenderer = Field(main, "TilesRenderer");
        var screenPosition = Field(main, "screenPosition");
        var drawToScreen = Field(main, "drawToScreen");
        var render = Field(main, "render");
        var renderNow = Field(main, "renderNow");
        var tileSplit = Field(main, "_NXPerfTileSplit");
        var tileCache = Field(main, "_NXPerfTileCache");
        var target = Field(layer, "_target");
        var position = Field(layer, "_position");
        Require(instance.IsStatic && tileTarget.IsStatic && tileTarget.FieldType.FullName == layer.FullName && !tilesRenderer.IsStatic
            && screenPosition.IsStatic && drawToScreen.IsStatic && render.IsStatic && renderNow.IsStatic && tileSplit.IsStatic && tileCache.IsStatic
            && !target.IsStatic && target.FieldType.FullName == "Microsoft.Xna.Framework.Graphics.RenderTarget2D"
            && !position.IsStatic && position.FieldType.FullName == screenPosition.FieldType.FullName,
            "unexpected Main/WorldSceneLayerTarget field kinds");
        Require(!main.Methods.Any(m => m.Name == "NxTilesScheduled"), "tile target split already applied");
        var vector2 = screenPosition.FieldType;
        var action = updateContent.Parameters[0].ParameterType;

        // ---- WorldSceneLayerTarget: second target while splitting, position kept by the top half --
        {
            var code = updateContent.Body.Instructions;
            var targetReads = code.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand == target).ToList();
            var bindReads = targetReads.Where(i => i.Next?.Operand is not MethodReference { Name: "get_Width" or "get_Height" }).ToList();
            var clears = code.Where(i => i.Operand is MethodReference { Name: "Clear", DeclaringType.Name: "GraphicsDevice" }).ToList();
            var positionStores = code.Where(i => i.Operand == position).ToList();
            Require(targetReads.Count == 3 && bindReads.Count == 1 && clears.Count == 1 && clears[0].OpCode == OpCodes.Callvirt
                && positionStores.Count == 1 && positionStores[0].OpCode == OpCodes.Stfld
                && code.Count(i => i.Operand is MethodReference { Name: "SetRenderTarget" }) == 1
                && updateContent.Body.ExceptionHandlers.Count == 0,
                "WorldSceneLayerTarget.UpdateContent: unexpected target bind, clear or position store");
            var bind = bindReads[0];
            var bindCall = bind.Next;
            while (bindCall != null && bindCall.Operand is not MethodReference { Name: "SetRenderTarget" }) bindCall = bindCall.Next;
            Require(bindCall != null && bindCall.OpCode == OpCodes.Callvirt && code.IndexOf(bindCall) - code.IndexOf(bind) <= 3,
                "WorldSceneLayerTarget.UpdateContent: _target read does not feed SetRenderTarget");

            // void NxSetPosition(Vector2 value) { if (TileTargetSplit.Slice != 1) _position = value; }
            var setPosition = new MethodDefinition("NxSetPosition", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
            setPosition.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, vector2));
            layer.Methods.Add(setPosition);
            var il = setPosition.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, slice); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Beq, ret);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stfld, position);
            il.Append(ret);

            updateContent.Body.GetILProcessor().InsertAfter(bind, Instruction.Create(OpCodes.Call, Split("Target")));
            clears[0].OpCode = OpCodes.Call;
            clears[0].Operand = Split("Clear");
            positionStores[0].OpCode = OpCodes.Call;
            positionStores[0].Operand = setPosition;
            VerifyPatched(setPosition, true, "");
            VerifyPatched(updateContent, true, "");
        }
        // public RenderTarget2D NxTarget() => _target;
        var layerTarget = new MethodDefinition("NxTarget", MethodAttributes.Public | MethodAttributes.HideBySig, target.FieldType);
        layer.Methods.Add(layerTarget);
        {
            var il = layerTarget.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, target); il.Emit(OpCodes.Ret);
        }
        // public void NxSwapTarget() { _target = TileTargetSplit.Swap(_target); }
        var layerSwap = new MethodDefinition("NxSwapTarget", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        layer.Methods.Add(layerSwap);
        {
            var il = layerSwap.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, target);
            il.Emit(OpCodes.Call, Split("Swap")); il.Emit(OpCodes.Stfld, target); il.Emit(OpCodes.Ret);
        }

        // ---- TileDrawing: spare solid-pass caches and NxSwapSolidCaches -------------------------
        var dolls = Field(drawing, "_displayDollTileEntityPositions");
        var hats = Field(drawing, "_hatRackTileEntityPositions");
        Require(dolls.FieldType.FullName == hats.FieldType.FullName && !dolls.IsStatic && !hats.IsStatic, "unexpected TileDrawing cache field types");
        // 1.4.5.8: ClearCachedTileDraws(true) resets exactly these two; PostDrawTiles(true) draws exactly them.
        Require(clearCached.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldfld).Select(i => i.Operand).SequenceEqual(new object[] { dolls, hats })
            && clearCached.Body.Instructions.Count(i => i.Operand is MethodReference { Name: "ClearSpecialBlockCounts" }) == 1,
            "TileDrawing.ClearCachedTileDraws: unexpected solid-pass caches");
        Require(postDraw.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Where(m => m.Name.StartsWith("DrawEntities_"))
            .Select(m => m.Name).OrderBy(n => n).SequenceEqual(new[] { "DrawEntities_DisplayDolls", "DrawEntities_HatRacks" }),
            "TileDrawing.PostDrawTiles: unexpected solid-pass entity draws");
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

        var swap = new MethodDefinition("NxSwapSolidCaches", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        drawing.Methods.Add(swap);
        {
            var dictionary = new VariableDefinition(dolls.FieldType);
            swap.Body.Variables.Add(dictionary);
            var il = swap.Body.GetILProcessor();
            var ready = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spareDolls); il.Emit(OpCodes.Brtrue, ready);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, dictionaryCtor); il.Emit(OpCodes.Stfld, spareDolls);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, dictionaryCtor); il.Emit(OpCodes.Stfld, spareHats);
            il.Append(ready);
            foreach (var (live, spare) in new[] { (dolls, spareDolls), (hats, spareHats) })
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, live); il.Emit(OpCodes.Stloc, dictionary);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, spare); il.Emit(OpCodes.Stfld, live);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, dictionary); il.Emit(OpCodes.Stfld, spare);
            }
            il.Emit(OpCodes.Ret);
        }

        var wrappers = new List<MethodDefinition> { swap };
        // Wrappers that skip a call during one half: instance calls keep their receiver as argument 0.
        MethodDefinition SkipOnSlice(string name, MethodReference callee, OpCode callOpCode, int skippedSlice, bool isStatic)
        {
            var wrapper = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.HideBySig | (isStatic ? MethodAttributes.Static : 0),
                module.TypeSystem.Void);
            if (isStatic && callee.HasThis)
                wrapper.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, callee.DeclaringType));
            foreach (var p in callee.Parameters) wrapper.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            drawing.Methods.Add(wrapper);
            wrappers.Add(wrapper);
            var il = wrapper.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, slice); il.Emit(OpCodes.Ldc_I4, skippedSlice); il.Emit(OpCodes.Beq, ret);
            if (!isStatic) il.Emit(OpCodes.Ldarg_0);
            foreach (var p in wrapper.Parameters) il.Emit(OpCodes.Ldarg, p);
            il.Emit(callOpCode, callee);
            il.Append(ret);
            return wrapper;
        }

        // ---- TileDrawing.Draw: rows of the current half; keep the top half's entity caches --------
        {
            var body = draw.Body;
            var areas = body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "GetScreenDrawArea" }).ToList();
            Require(areas.Count == 1, "TileDrawing.Draw: expected one GetScreenDrawArea call");
            var area = areas[0];
            var lastY = area.Previous;
            var firstY = lastY.Previous;
            Require(firstY.OpCode.Code is Code.Ldloca or Code.Ldloca_S && lastY.OpCode.Code is Code.Ldloca or Code.Ldloca_S
                && ((MethodReference)area.Operand).Parameters.Count == 6,
                "TileDrawing.Draw: unexpected GetScreenDrawArea arguments");
            var clears = body.Instructions.Where(i => i.Operand == clearCached).ToList();
            var cracks = body.Instructions.Where(i => i.Operand is MethodReference { Name: "DrawTileCracks", DeclaringType.FullName: "Terraria.Main" }).ToList();
            var previews = body.Instructions.Where(i => i.Operand is MethodReference { Name: "DrawPreview", DeclaringType.FullName: "Terraria.TileObject" }).ToList();
            Require(clears.Count == 1 && clears[0].OpCode == OpCodes.Call, "TileDrawing.Draw: expected one ClearCachedTileDraws call");
            Require(cracks.Count == 2 && cracks.All(c => c.OpCode == OpCodes.Callvirt && cracks[0].Operand == c.Operand)
                && previews.Count == 1 && previews[0].OpCode == OpCodes.Call && !((MethodReference)previews[0].Operand).HasThis,
                "TileDrawing.Draw: expected two Main.DrawTileCracks calls and one TileObject.DrawPreview call");
            WidenShortBranches(body);
            var il = body.GetILProcessor();
            il.InsertAfter(area, il.Create(OpCodes.Call, Split("ClampRows")));
            il.InsertAfter(area, il.Create(OpCodes.Ldloca, (VariableDefinition)lastY.Operand));
            il.InsertAfter(area, il.Create(OpCodes.Ldloca, (VariableDefinition)firstY.Operand));
            clears[0].Operand = SkipOnSlice("NxClearCachedTileDraws", clearCached, OpCodes.Call, 2, isStatic: false);
            var cracksSliced = SkipOnSlice("NxDrawTileCracks", (MethodReference)cracks[0].Operand, OpCodes.Callvirt, 1, isStatic: true);
            foreach (var c in cracks) { c.OpCode = OpCodes.Call; c.Operand = cracksSliced; }
            previews[0].Operand = SkipOnSlice("NxDrawPreview", (MethodReference)previews[0].Operand, OpCodes.Call, 1, isStatic: true);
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

        // The scheduled site's RenderTiles delegate, reused by the bottom half.
        var splitRender = new FieldDefinition("_nxTileSplitRender", FieldAttributes.Private | FieldAttributes.Static, action);
        main.Fields.Add(splitRender);

        // static void NxTilesFull(WorldSceneLayerTarget target, Action render): cancel, then the full refresh.
        var full = new MethodDefinition("NxTilesFull", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        full.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, tileTarget.FieldType));
        full.Parameters.Add(new ParameterDefinition("render", ParameterAttributes.None, action));
        main.Methods.Add(full);
        {
            var il = full.Body.GetILProcessor();
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stsfld, pending);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, updateContent);
            il.Emit(OpCodes.Ret);
        }

        // Runs target.UpdateContent(render) for one half inside try/finally { TileTargetSplit.Slice = 0; [extra] }.
        void RenderHalf(ILProcessor il, MethodDefinition method, int half, bool swapBack, Action<ILProcessor> loadTarget,
            Action<ILProcessor> loadRender, Action<ILProcessor>? restore)
        {
            var after = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldc_I4, half); il.Emit(OpCodes.Stsfld, slice);
            var tryStart = il.Create(OpCodes.Ldsfld, instance);
            il.Append(tryStart); il.Emit(OpCodes.Ldfld, tilesRenderer); il.Emit(OpCodes.Callvirt, swap);
            loadTarget(il); loadRender(il); il.Emit(OpCodes.Callvirt, updateContent);
            if (swapBack) { il.Emit(OpCodes.Ldsfld, instance); il.Emit(OpCodes.Ldfld, tilesRenderer); il.Emit(OpCodes.Callvirt, swap); }
            il.Emit(OpCodes.Leave, after);
            var handlerStart = il.Create(OpCodes.Ldc_I4_0);
            il.Append(handlerStart); il.Emit(OpCodes.Stsfld, slice);
            restore?.Invoke(il);
            il.Emit(OpCodes.Endfinally);
            il.Append(after);
            method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            { TryStart = tryStart, TryEnd = handlerStart, HandlerStart = handlerStart, HandlerEnd = after });
        }

        // static void NxTilesScheduled(WorldSceneLayerTarget target, Action render): the
        // `renderNow || renderCount == 3` refresh; the top half only when splitting.
        var scheduled = new MethodDefinition("NxTilesScheduled", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        scheduled.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, tileTarget.FieldType));
        scheduled.Parameters.Add(new ParameterDefinition("render", ParameterAttributes.None, action));
        main.Methods.Add(scheduled);
        {
            var il = scheduled.Body.GetILProcessor();
            var fullRefresh = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, renderNow); il.Emit(OpCodes.Brtrue, fullRefresh);
            il.Emit(OpCodes.Call, allowed); il.Emit(OpCodes.Brfalse, fullRefresh);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Callvirt, offscreen); il.Emit(OpCodes.Brtrue, fullRefresh);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, layerTarget); il.Emit(OpCodes.Ldsfld, screenPosition);
            il.Emit(OpCodes.Call, Split("Begin")); il.Emit(OpCodes.Brfalse, fullRefresh);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Stsfld, splitRender);
            RenderHalf(il, scheduled, 1, swapBack: true, p => p.Emit(OpCodes.Ldarg_0), p => p.Emit(OpCodes.Ldarg_1), restore: null);
            il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stsfld, pending);
            il.Emit(OpCodes.Ret);
            il.Append(fullRefresh); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, full);
            il.Emit(OpCodes.Ret);
        }

        // static void NxTilesContinue(): the bottom half on the draw after the top half, then the swap.
        var resume = new MethodDefinition("NxTilesContinue", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        main.Methods.Add(resume);
        {
            var saved = new VariableDefinition(vector2);
            resume.Body.Variables.Add(saved);
            var il = resume.Body.GetILProcessor();
            var ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, pending); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stsfld, pending);
            il.Emit(OpCodes.Call, allowed); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldsfld, tileTarget); il.Emit(OpCodes.Call, layerTarget); il.Emit(OpCodes.Call, Split("CanFinish")); il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldsfld, screenPosition); il.Emit(OpCodes.Stloc, saved);
            il.Emit(OpCodes.Ldsfld, camera); il.Emit(OpCodes.Stsfld, screenPosition);
            RenderHalf(il, resume, 2, swapBack: false, p => p.Emit(OpCodes.Ldsfld, tileTarget), p => p.Emit(OpCodes.Ldsfld, splitRender),
                restore: p => { p.Emit(OpCodes.Ldloc, saved); p.Emit(OpCodes.Stsfld, screenPosition); });
            il.Emit(OpCodes.Ldsfld, tileTarget); il.Emit(OpCodes.Call, layerSwap);
            il.Append(ret);
        }

        // ---- Main.RenderToTargets: continue, schedule and cancel ------------------------------------
        {
            var body = renderToTargets.Body;
            var code = body.Instructions;
            Require(body.ExceptionHandlers.Count == 0 && code[0].OpCode == OpCodes.Ldsfld && code[0].Operand == render
                && code[1].OpCode.Code is Code.Brtrue or Code.Brtrue_S && code[2].OpCode == OpCodes.Ret && code[1].Operand == code[3]
                && code[3].OpCode == OpCodes.Ldsfld && code[3].Operand == renderNow,
                "Main.RenderToTargets: expected `if (!render) return;` then the renderNow check");
            bool IsTileRefresh(Instruction call) => call.OpCode == OpCodes.Callvirt && call.Operand == updateContent
                && call.Previous is { OpCode.Code: Code.Newobj } ctor && ctor.Previous is { OpCode.Code: Code.Ldftn, Operand: MethodReference fn }
                && fn.Resolve() == renderTiles && ctor.Previous.Previous?.OpCode == OpCodes.Ldarg_0
                && ctor.Previous.Previous.Previous is { OpCode.Code: Code.Ldsfld } load && load.Operand == tileTarget;
            var refreshes = code.Where(IsTileRefresh).ToList();
            Require(refreshes.Count == 2, $"Main.RenderToTargets: {refreshes.Count} tileTarget refreshes, expected 2");
            Instruction LoadOf(Instruction call) => call.Previous.Previous.Previous.Previous;
            // Scheduled: follows wallTarget's refresh in the `renderNow || renderCount == 3` branch.
            var scheduledCall = refreshes.Single(c => LoadOf(c).Previous is { OpCode.Code: Code.Callvirt } p && p.Operand == updateContent);
            // Out of range: `if (tileTarget.IsPartiallyOffscreen) tileTarget.UpdateContent(RenderTiles)`.
            var forcedCall = refreshes.Single(c => c != scheduledCall && LoadOf(c).Previous is { OpCode.FlowControl: FlowControl.Cond_Branch } b
                && b.Previous?.Operand is MethodReference { Name: "get_IsPartiallyOffscreen" });
            scheduledCall.OpCode = OpCodes.Call;
            scheduledCall.Operand = scheduled;
            forcedCall.OpCode = OpCodes.Call;
            forcedCall.Operand = full;

            // Continue: if (!renderNow) NxTilesContinue(); before the layer refreshes of every rendered draw.
            WidenShortBranches(body);
            var il = body.GetILProcessor();
            var anchor = code[3];
            var start = Instruction.Create(OpCodes.Ldsfld, renderNow);
            foreach (var i in code)
                if (i.Operand == anchor) i.Operand = start;
            il.InsertBefore(anchor, start);
            il.InsertBefore(anchor, Instruction.Create(OpCodes.Brtrue, anchor));
            il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, resume));
        }

        var problems = new List<string>();
        foreach (var method in wrappers.Concat(new[]
                 { layerTarget, layerSwap, allowed, full, scheduled, resume, draw, renderToTargets }))
        {
            if (UnderflowingPops(method, problems).Count != 0 || problems.Count != 0)
                throw new InvalidOperationException($"{method.FullName}: stack check failed: " + string.Join("; ", problems));
            VerifyPatched(method, true, "");
        }
        Console.WriteLine("FIX Main.RenderToTargets: scheduled tileTarget refresh split over two draws (top half, then bottom half and swap)");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
