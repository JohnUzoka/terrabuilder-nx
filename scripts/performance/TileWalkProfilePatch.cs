using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class ViewAndPacingPatch
{
    static MethodReference PatchTileWalkProfile(ModuleDefinition game, ModuleDefinition fna)
    {
        var profile = new TypeDefinition("FNA.NX", "TileWalkProfile",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            fna.TypeSystem.Object);
        fna.Types.Add(profile);
        var runtime = InjectRuntime(fna, profile, typeof(TileWalkProfileTemplate));
        MethodReference Probe(ModuleDefinition module, string suffix) => module == fna
            ? runtime["_NXPerfTile" + suffix] : module.ImportReference(runtime["_NXPerfTile" + suffix]);
        const string lighting = "Terraria.Lighting";
        const string loader = "Terraria.ModLoader.TileLoader";
        var drawing = game.GetType("Terraria.GameContent.Drawing.TileDrawing");
        var draw = Method(drawing, "Draw", "System.Void", "System.Boolean", "System.Boolean", "System.Boolean", "System.Int32");
        var single = drawing.Methods.Single(m => m.Name == "DrawSingleTile" && m.HasBody && m.Parameters.Count == 7);
        var data = Method(drawing, "GetTileDrawData", "System.Void", "System.Int32", "System.Int32", "Terraria.Tile",
            "System.UInt16", "System.Int16&", "System.Int16&", "System.Int32&", "System.Int32&", "System.Int32&",
            "System.Int32&", "System.Int32&", "System.Int32&", "Microsoft.Xna.Framework.Graphics.SpriteEffects&",
            "Microsoft.Xna.Framework.Graphics.Texture2D&", "Microsoft.Xna.Framework.Rectangle&", "Microsoft.Xna.Framework.Color&");
        var sliced = drawing.Methods.Single(m => m.Name == "DrawSingleTile_SlicedBlock" && m.HasBody);

        // The fallthrough of the layer filter begins one eligible iteration; all
        // exits from that iteration converge on the y-coordinate increment.
        var filter = Calls(draw, drawing.FullName, "IsTileDrawLayerSolid").Single().Next;
        var latch = Calls(draw, loader, "PostDraw").Single().Next;
        Require(filter.OpCode == OpCodes.Ldarg_1 &&
            (filter.Next.OpCode == OpCodes.Bne_Un || filter.Next.OpCode == OpCodes.Bne_Un_S) &&
            filter.Next.Operand == latch && latch.Next.OpCode == OpCodes.Ldc_I4_1 && latch.Next.Next.OpCode == OpCodes.Add &&
            draw.Body.ExceptionHandlers.Count == 0, "unsupported TileDrawing.Draw loop boundaries");
        var eligible = filter.Next;

        void TimeCalls(MethodDefinition caller, string owner, string name, int count, TileWalkProbe group)
        {
            var calls = Calls(caller, owner, name);
            Require(calls.Length == count, $"{caller.FullName}: expected {count} {owner}.{name} calls, found {calls.Length}");
            var time = new VariableDefinition(caller.Module.TypeSystem.Int64);
            caller.Body.Variables.Add(time);
            foreach (var call in calls)
            {
                Require(call.Previous?.OpCode.OpCodeType != OpCodeType.Prefix, "unsupported tile profile call prefix");
                // Keep branch targets and the original evaluation stack, including
                // receivers, byref arguments and any returned value.
                var original = Instruction.Create(call.OpCode, (MethodReference)call.Operand);
                call.OpCode = OpCodes.Call;
                call.Operand = Probe(caller.Module, "OpStart");
                InsertAfter(caller, call, Instruction.Create(OpCodes.Stloc, time), original,
                    Instruction.Create(OpCodes.Ldloc, time), Instruction.Create(OpCodes.Ldc_I4, (int)group),
                    Instruction.Create(OpCodes.Call, Probe(caller.Module, "OpEnd")));
            }
            WidenBranches(caller);
        }

        void TimeEnqueue(MethodDefinition method, TileWalkProbe group)
        {
            var body = method.Body;
            var returns = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
            Require(method.ReturnType.MetadataType == MetadataType.Void && returns.Length != 0 &&
                !body.Instructions.Any(i => i.OpCode == OpCodes.Tail || i.OpCode == OpCodes.Jmp),
                "unsupported tile enqueue method: " + method.FullName);
            var time = new VariableDefinition(method.Module.TypeSystem.Int64);
            body.Variables.Add(time);
            var il = body.GetILProcessor();
            var first = body.Instructions[0];
            il.InsertBefore(first, Instruction.Create(OpCodes.Call, Probe(method.Module, "OpStart")));
            il.InsertBefore(first, Instruction.Create(OpCodes.Stloc, time));
            foreach (var ret in returns)
            {
                ret.OpCode = OpCodes.Ldloc;
                ret.Operand = time;
                InsertAfter(method, ret, Instruction.Create(OpCodes.Ldc_I4, (int)group),
                    Instruction.Create(OpCodes.Call, Probe(method.Module, "OpEnd")), Instruction.Create(OpCodes.Ret));
            }
            WidenBranches(method);
        }

        TimeCalls(draw, drawing.FullName, "DrawTile_LiquidBehindTile", 1, TileWalkProbe.Liquid);
        TimeCalls(draw, loader, "PreDraw", 1, TileWalkProbe.PreDraw);
        TimeCalls(draw, loader, "PostDraw", 1, TileWalkProbe.PostDraw);
        TimeCalls(single, lighting, "GetColor", 2, TileWalkProbe.CenterLight);
        TimeCalls(single, drawing.FullName, "GetTileDrawData", 1, TileWalkProbe.DrawData);
        TimeCalls(single, drawing.FullName, "GetTileDrawTexture", 4, TileWalkProbe.Texture);
        TimeCalls(single, drawing.FullName, "DrawTiles_GetLightOverride", 1, TileWalkProbe.LightOverride);
        TimeCalls(single, drawing.FullName, "GetFinalLight", 1, TileWalkProbe.FinalLight);
        TimeCalls(single, loader, "DrawEffects", 1, TileWalkProbe.DrawEffects);
        TimeCalls(data, lighting, "GetColor", 1, TileWalkProbe.FrameCenterLight);
        TimeCalls(data, loader, "SetSpriteEffects", 1, TileWalkProbe.DrawDataHooks);
        TimeCalls(data, loader, "SetDrawPositions", 1, TileWalkProbe.DrawDataHooks);
        TimeCalls(data, loader, "SetAnimationFrame", 1, TileWalkProbe.DrawDataHooks);
        TimeCalls(sliced, lighting, "GetColor4Slice", 1, TileWalkProbe.SliceLight);
        TimeCalls(sliced, drawing.FullName, "GetFinalLight", 2, TileWalkProbe.FinalLight);
        TimeCalls(sliced, lighting, "GetColor9Slice", 1, TileWalkProbe.SliceLight);
        TimeEnqueue(game.GetType("Terraria.Graphics.TileBatch").Methods.Single(m => m.Name == "InternalDraw" && m.HasBody), TileWalkProbe.TileEnqueue);
        TimeEnqueue(fna.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatch").Methods.Single(m => m.Name == "PushSprite" && m.HasBody), TileWalkProbe.SpriteEnqueue);

        var pass = new VariableDefinition(game.TypeSystem.Int32);
        var selected = new VariableDefinition(game.TypeSystem.Boolean);
        var completed = new VariableDefinition(game.TypeSystem.Boolean);
        foreach (var local in new[] { pass, selected, completed }) draw.Body.Variables.Add(local);
        var drawIl = draw.Body.GetILProcessor();
        var firstDraw = draw.Body.Instructions[0];
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Ldarg_1));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Call, Probe(game, "PassEnter")));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Stloc, pass));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Ldc_I4_0));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Stloc, selected));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Ldc_I4_0));
        drawIl.InsertBefore(firstDraw, Instruction.Create(OpCodes.Stloc, completed));
        var drawEligible = eligible.Next;
        InsertAfter(draw, eligible, Instruction.Create(OpCodes.Ldloc, pass), Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Bne_Un, drawEligible), Instruction.Create(OpCodes.Call, Probe(game, "Select")),
            Instruction.Create(OpCodes.Stloc, selected));

        var advance = Instruction.Create(latch.OpCode, (VariableDefinition)latch.Operand);
        latch.OpCode = OpCodes.Ldloc;
        latch.Operand = selected;
        InsertAfter(draw, latch, Instruction.Create(OpCodes.Brfalse, advance), Instruction.Create(OpCodes.Call, Probe(game, "Finish")),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stloc, selected), advance);

        var returnFromDraw = Instruction.Create(OpCodes.Ret);
        var finalize = Instruction.Create(OpCodes.Ldloc, pass);
        var endFinally = Instruction.Create(OpCodes.Endfinally);
        var returnsFromDraw = draw.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
        Require(returnsFromDraw.Length != 0, "TileDrawing.Draw has no normal return");
        foreach (var ret in returnsFromDraw)
        {
            ret.OpCode = OpCodes.Ldc_I4_1;
            InsertAfter(draw, ret, Instruction.Create(OpCodes.Stloc, completed), Instruction.Create(OpCodes.Leave, returnFromDraw));
        }
        foreach (var instruction in new[] { finalize, Instruction.Create(OpCodes.Brfalse, endFinally),
            Instruction.Create(OpCodes.Ldloc, completed), Instruction.Create(OpCodes.Call, Probe(game, "PassExit")),
            endFinally, returnFromDraw }) drawIl.Append(instruction);
        draw.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = firstDraw, TryEnd = finalize, HandlerStart = finalize, HandlerEnd = returnFromDraw,
        });
        Console.WriteLine("FIX Fargo tile walk: opt-in 1-in-128 timing; draw data, lighting, hooks and batch enqueue");
        return Probe(game, "Configure");
    }
}
