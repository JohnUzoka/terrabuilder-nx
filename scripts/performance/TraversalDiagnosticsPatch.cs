using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class ViewAndPacingPatch
{
    static void PatchTraversalDiagnostics(ModuleDefinition module, TypeDefinition main, Dictionary<string, MethodDefinition> runtime)
    {
        var camera = main.Fields.Single(f => f.IsStatic && f.Name == "screenPosition" &&
            f.FieldType.FullName == "Microsoft.Xna.Framework.Vector2");
        var report = new MethodDefinition("_NXPerfTraceAtCamera", MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Void);
        report.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int64));
        report.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        report.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        main.Methods.Add(report);
        report.Body.InitLocals = true;
        var ended = new VariableDefinition(module.TypeSystem.Int64);
        report.Body.Variables.Add(ended);
        var r = report.Body.GetILProcessor();
        var done = Instruction.Create(OpCodes.Ret);
        r.Emit(OpCodes.Ldarg_0);
        r.Emit(OpCodes.Call, runtime["_NXPerfTraceEnd"]);
        r.Emit(OpCodes.Stloc, ended);
        r.Emit(OpCodes.Ldloc, ended);
        r.Emit(OpCodes.Brfalse, done);
        r.Emit(OpCodes.Ldarg_0);
        r.Emit(OpCodes.Ldloc, ended);
        r.Emit(OpCodes.Ldarg_1);
        r.Emit(OpCodes.Ldarg_2);
        foreach (string component in new[] { "X", "Y" })
        {
            r.Emit(OpCodes.Ldsflda, camera);
            r.Emit(OpCodes.Ldfld, new FieldReference(component, module.TypeSystem.Single, camera.FieldType));
            r.Emit(OpCodes.Conv_I4);
        }
        r.Emit(OpCodes.Call, runtime["_NXPerfTraceLog"]);
        r.Append(done);

        void Time(MethodDefinition method, bool hasAssetId = false)
        {
            Require(!method.IsConstructor && !method.HasGenericParameters && method.ReturnType.MetadataType == MetadataType.Void,
                "unexpected traversal timing signature: " + method.FullName);
            var body = method.Body;
            var returns = body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
            Require(returns.Length != 0 && !body.Instructions.Any(i => i.OpCode == OpCodes.Tail || i.OpCode == OpCodes.Jmp),
                "unsupported traversal timing control flow: " + method.FullName);
            // Keep the original entry and exit instruction identities. Internal jumps to
            // the entry still skip the prologue; branches to ret still run the epilogue.
            WidenBranches(method);
            var start = new VariableDefinition(module.TypeSystem.Int64);
            body.Variables.Add(start);
            var il = body.GetILProcessor();
            var first = body.Instructions[0];
            il.InsertBefore(first, Instruction.Create(OpCodes.Call, runtime["_NXPerfTraceStart"]));
            il.InsertBefore(first, Instruction.Create(OpCodes.Stloc, start));
            foreach (var ret in returns)
            {
                ret.OpCode = OpCodes.Ldloc;
                ret.Operand = start;
                InsertAfter(method, ret, Instruction.Create(OpCodes.Ldstr, method.DeclaringType.Name + "." + method.Name),
                    hasAssetId ? Instruction.Create(OpCodes.Ldarg, method.Parameters[0]) : Instruction.Create(OpCodes.Ldc_I4_M1),
                    Instruction.Create(OpCodes.Call, report), Instruction.Create(OpCodes.Ret));
            }
        }

        // Time coarse callsites, not individual tiles. On vanilla, DrawTiles/DrawWalls
        // own the batches and WorldSceneLayerTarget owns the framebuffer; tModLoader
        // performs those operations inside RenderTiles/RenderTiles2/RenderWalls.
        void TimeCalls(MethodDefinition method, string owner, string name, int count, string phase, string lastPhase = "")
        {
            var calls = Calls(method, owner, name);
            Require(calls.Length == count, $"{method.FullName}: expected {count} {owner}.{name} calls, found {calls.Length}");
            WidenBranches(method);
            var start = new VariableDefinition(module.TypeSystem.Int64);
            method.Body.Variables.Add(start);
            for (int i = 0; i < calls.Length; ++i)
            {
                var call = calls[i];
                var callee = (MethodReference)call.Operand;
                Require(callee.ReturnType.MetadataType == MetadataType.Void &&
                    call.Previous?.OpCode.OpCodeType != OpCodeType.Prefix, "unsupported traversal call: " + callee.FullName);
                var original = Instruction.Create(call.OpCode, callee);
                // Preserve call anchor identity for incoming branches and handler boundaries.
                // The no-argument clock read leaves the existing receiver/arguments intact.
                call.OpCode = OpCodes.Call;
                call.Operand = runtime["_NXPerfTraceStart"];
                InsertAfter(method, call, Instruction.Create(OpCodes.Stloc, start), original,
                    Instruction.Create(OpCodes.Ldloc, start),
                    Instruction.Create(OpCodes.Ldstr, method.Name + "." + (i == count - 1 && lastPhase.Length != 0 ? lastPhase : phase)),
                    Instruction.Create(OpCodes.Ldc_I4_M1), Instruction.Create(OpCodes.Call, report));
            }
        }

        const string device = "Microsoft.Xna.Framework.Graphics.GraphicsDevice";
        if (module.Assembly.Name.Name == "Terraria")
        {
            var target = Method(module.GetType("Terraria.Graphics.WorldSceneLayerTarget"), "UpdateContent", "System.Void", "System.Action");
            TimeCalls(target, device, "SetRenderTarget", 1, "TargetBind");
            TimeCalls(target, device, "Clear", 1, "TargetClear");
            TimeCalls(target, device, "SetRenderTargets", 1, "TargetRestore");
            var tiles = Method(main, "DrawTiles", "System.Void", "System.Boolean", "System.Boolean", "System.Int32");
            var walls = Method(main, "DrawWalls", "System.Void", "System.Boolean");
            TimeCalls(tiles, "Terraria.GameContent.Drawing.TileDrawing", "Draw", 1, "TileWalk");
            TimeCalls(walls, "Terraria.GameContent.Drawing.WallDrawing", "DrawWalls", 1, "WallWalk");
            foreach (var draw in new[] { tiles, walls })
            {
                TimeCalls(draw, "Terraria.GameContent.Drawing.TileDrawingBase", "Begin", 1, "BatchBegin");
                TimeCalls(draw, "Terraria.GameContent.Drawing.TileDrawingBase", "End", 1, "BatchEnd");
            }
        }
        else
        {
            foreach (string name in new[] { "RenderTiles", "RenderTiles2", "RenderWalls" })
            {
                var pass = Method(main, name, "System.Void");
                TimeCalls(pass, device, "SetRenderTarget", 2, "TargetBind", "TargetRestore");
                TimeCalls(pass, device, "Clear", 1, "TargetClear");
                TimeCalls(pass, "Terraria.Graphics.TileBatch", "End", 1, "TileBatchEnd");
                TimeCalls(pass, "Microsoft.Xna.Framework.Graphics.SpriteBatch", "End", 1, "SpriteBatchEnd");
                if (name == "RenderWalls")
                    TimeCalls(pass, main.FullName, "DrawWalls", 2, "WallWalk");
                else
                {
                    TimeCalls(pass, "Terraria.GameContent.Drawing.TileDrawing", "PreDrawTiles", 1, "PreDrawTiles");
                    TimeCalls(pass, main.FullName, "DrawTiles", 1, "TileWalk");
                    TimeCalls(pass, main.FullName, "DrawTileEntities", 1, "TileEntities");
                }
            }
        }

        Time(Method(module.GetType("Terraria.WorldGen"), "SectionTileFrameWithCheck", "System.Void",
            "System.Int32", "System.Int32", "System.Int32", "System.Int32"));
        Time(Method(module.GetType("Terraria.WorldSections"), "NxPreframe", "System.Void"));
        foreach (string pass in new[] { "RenderTiles", "RenderTiles2", "RenderWalls",
            module.Assembly.Name.Name == "Terraria" ? "RenderBlacks" : "RenderBlack" })
            Time(Method(main, pass, "System.Void"));
        Time(Method(module.GetType("Terraria.Graphics.Light.LegacyLighting"), "PreRenderPhase", "System.Void"));
        Time(Method(module.GetType("Terraria.Graphics.Light.LightingEngine"), "ProcessArea", "System.Void",
            "Microsoft.Xna.Framework.Rectangle"));
        foreach (string load in new[] { "LoadTiles", "LoadWall", "LoadBackground", "LoadItem", "LoadNPC", "LoadProjectile" })
            Time(Method(main, load, "System.Void", "System.Int32"), hasAssetId: true);

        if (module.Assembly.Name.Name != "Terraria") return;
        // Vanilla already formats and writes the exception to client-crashlog.txt.
        // Mirror the same text before the file/optional SDL3 dialog can fail.
        var display = Method(module.GetType("Terraria.Program"), "DisplayException", "System.Void", "System.Exception");
        var crashFile = display.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "client-crashlog.txt");
        Require(display.Body.Variables[0].VariableType.MetadataType == MetadataType.String, "unexpected vanilla crash text local");
        crashFile.OpCode = OpCodes.Ldloc_0;
        crashFile.Operand = null;
        InsertAfter(display, crashFile, Instruction.Create(OpCodes.Call, runtime["_NXPerfCrashLog"]),
            Instruction.Create(OpCodes.Ldstr, "client-crashlog.txt"));
        WidenBranches(display);
    }
}
