using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Shared by the vanilla patcher and NxFix. No game binary, game source, or
// community renderer is redistributed: adapters bind to the supplied assembly.
static class TileLightingCachePatch
{
    public static void Apply(ModuleDefinition game, ModuleDefinition helper)
    {
        var main = RequiredType(game, "Terraria.Main");
        var drawing = RequiredType(game, "Terraria.GameContent.Drawing.TileDrawing");
        var cache = RequiredType(helper, "NxPerformance.TileChunkCache");
        if (main.Methods.Any(m => m.Name == "NxPrepareTileChunks"))
            throw new InvalidDataException("Tile/lighting performance patch already applied");
        bool modded = game.GetType("Terraria.ModLoader.TileLoader") != null;
        var single = drawing.Methods.Single(m => m.Name == "DrawSingleTile" && m.HasBody
            && (modded ? m.Parameters.Count == 7 : m.Parameters.Count == 4));
        var render = main.Methods.Single(m => m.Name == "RenderTiles" && m.Parameters.Count == 0 && m.HasBody);
        var vector = single.Parameters.Single(p => p.Name == "screenPosition").ParameterType;
        var rectangle = new TypeReference("Microsoft.Xna.Framework", "Rectangle", game, vector.Scope, true);
        var color = new TypeReference("Microsoft.Xna.Framework", "Color", game, vector.Scope, true);
        var texture = new TypeReference("Microsoft.Xna.Framework.Graphics", "Texture2D", game, vector.Scope);
        MethodReference Helper(string name) => game.ImportReference(cache.Methods.Single(m => m.Name == name));
        FieldDefinition Field(string name) => main.Fields.Single(f => f.Name == name);
        var sample = CreateSample(game, main, single);
        var tileTexture = CreateTexture(game, main, drawing, texture);
        var draw = CreateDraw(game, main, drawing, texture, vector, rectangle, color, modded);
        var allowed = CreateAllowed(game, main, modded);
        var light = RequiredType(game, "Terraria.Lighting").Methods.Single(m => m.Name == "GetColor" && m.IsStatic
            && m.Parameters.Count == 2 && m.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Int32)
            && m.ReturnType.FullName == color.FullName);
        var prepare = NewMethod(main, "NxPrepareTileChunks", game.TypeSystem.Void, false);
        var il = prepare.Body.GetILProcessor();
        // Cache delegates once in Main, never allocate closures each render.
        FieldDefinition Delegate(string name, string type, MethodReference method)
        {
            var delegateType = game.ImportReference(RequiredType(helper, "NxPerformance." + type));
            var field = new FieldDefinition(name, FieldAttributes.Private | FieldAttributes.Static, delegateType);
            main.Fields.Add(field);
            var done = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, method);
            var ctor = new MethodReference(".ctor", game.TypeSystem.Void, delegateType) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(game.TypeSystem.Object));
            ctor.Parameters.Add(new ParameterDefinition(game.TypeSystem.IntPtr));
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Stsfld, field);
            il.Append(done);
            return field;
        }
        var sampleDelegate = Delegate("_nxSampleTile", "SampleTile", sample);
        var textureDelegate = Delegate("_nxTileTexture", "TileTexture", tileTexture);
        var lightDelegate = Delegate("_nxTileLight", "TileLight", light);
        var drawDelegate = Delegate("_nxDrawCachedTile", "DrawCachedTile", draw);
        var graphics = AllTypes(game).SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>()
            .First(m => m.Name == "get_GraphicsDevice" && m.DeclaringType.FullName == "Microsoft.Xna.Framework.Game");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, graphics);
        if (modded)
            il.Emit(OpCodes.Ldsfld, Field("worldID"));
        else
            il.Emit(OpCodes.Call, main.Methods.Single(m => m.Name == "get_worldID" && m.IsStatic
                && m.Parameters.Count == 0 && m.ReturnType.MetadataType == MetadataType.Int32));
        foreach (string field in new[] { "maxTilesX", "maxTilesY", "screenPosition", "offScreenRange", "screenWidth", "screenHeight" })
            il.Emit(OpCodes.Ldsfld, Field(field));
        il.Emit(OpCodes.Call, allowed);
        foreach (var field in new[] { sampleDelegate, textureDelegate, lightDelegate, drawDelegate })
            il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Call, Helper("Prepare"));
        il.Emit(OpCodes.Ret);

        // 1.4.5: WorldSceneLayerTarget has just cleared its target before invoking
        // RenderTiles; 1.4.4 tML: insert immediately after target.Clear, before the
        // first native SpriteBatch.Begin. Never change targets mid-native-batch.
        Instruction anchor = render.Body.Instructions[0];
        if (modded)
        {
            var begin = render.Body.Instructions.First(i => i.Operand is MethodReference m
                && m.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch" && m.Name == "Begin");
            anchor = begin.Previous;
            if (anchor.OpCode != OpCodes.Ldsfld || anchor.Operand != Field("spriteBatch"))
                throw new InvalidDataException("RenderTiles batch preparation no longer matches pinned tModLoader");
            if (!render.Body.Instructions.TakeWhile(i => i != anchor).Any(i => i.Operand is MethodReference m && m.Name == "Clear"))
                throw new InvalidDataException("RenderTiles must clear its target before cache preparation");
        }
        var renderIl = render.Body.GetILProcessor();
        renderIl.InsertBefore(anchor, Instruction.Create(OpCodes.Ldarg_0));
        renderIl.InsertBefore(anchor, Instruction.Create(OpCodes.Call, prepare));
        EndInFinally(render, Helper("End"));

        var tryDraw = Helper("TryDraw");
        var first = single.Body.Instructions[0];
        var singleIl = single.Body.GetILProcessor();
        // Hook before 1.4.5's per-tile TileDrawInfo allocation. Ineligible tiles
        // execute the completely unchanged native method, including black draws.
        foreach (string name in new[] { "tileX", "tileY", "screenPosition", "screenOffset" })
            singleIl.InsertBefore(first, Instruction.Create(OpCodes.Ldarg, single.Parameters.Single(p => p.Name == name)));
        singleIl.InsertBefore(first, Instruction.Create(OpCodes.Call, tryDraw));
        singleIl.InsertBefore(first, Instruction.Create(OpCodes.Brfalse, first));
        singleIl.InsertBefore(first, Instruction.Create(OpCodes.Ret));
        WidenBranches(single);
        // ReleaseTargets is a render-thread resource lifecycle, unlike world
        // clearing/loading which may happen on a worker thread.
        var release = main.Methods.Single(m => m.Name == "ReleaseTargets" && m.HasBody);
        release.Body.GetILProcessor().InsertBefore(release.Body.Instructions[0], Instruction.Create(OpCodes.Call, Helper("Release")));
        ApplyLightingWorker(game, helper);
        Console.WriteLine("FIX cached basic-tile chunks + GPU lighting (opt-in), native draw order/black/special layers retained; audited LightMap worker joined before Present");
    }

    static MethodDefinition CreateSample(ModuleDefinition game, TypeDefinition main, MethodDefinition single)
    {
        var tile = RequiredType(game, "Terraria.Tile");
        bool valueTile = tile.IsValueType;
        var tiles = main.Fields.Single(f => f.Name == "tile");
        var getter = single.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .First(m => (m.Name == "Get" || m.Name == "get_Item") && m.ReturnType.FullName == tile.FullName);
        var method = NewMethod(main, "NxSampleBasicTile", game.TypeSystem.UInt64, true,
            game.TypeSystem.Int32, game.TypeSystem.Int32);
        method.Body.InitLocals = true;
        var current = new VariableDefinition(tile);
        var neighbor = new VariableDefinition(tile);
        method.Body.Variables.Add(current);
        method.Body.Variables.Add(neighbor);
        var il = method.Body.GetILProcessor();
        var no = Instruction.Create(OpCodes.Ldc_I4_0);
        void TileAt(int dx, int dy, VariableDefinition local)
        {
            il.Emit(valueTile ? OpCodes.Ldsflda : OpCodes.Ldsfld, tiles);
            il.Emit(OpCodes.Ldarg_0);
            if (dx != 0) { il.Emit(OpCodes.Ldc_I4, dx); il.Emit(OpCodes.Add); }
            il.Emit(OpCodes.Ldarg_1);
            if (dy != 0) { il.Emit(OpCodes.Ldc_I4, dy); il.Emit(OpCodes.Add); }
            il.Emit(OpCodes.Call, getter);
            il.Emit(OpCodes.Stloc, local);
        }
        void Load(VariableDefinition local) => il.Emit(valueTile ? OpCodes.Ldloca : OpCodes.Ldloc, local);
        void Property(string name)
        {
            Load(current);
            var field = tile.Fields.SingleOrDefault(f => f.Name == name);
            if (field != null)
                il.Emit(OpCodes.Ldfld, field);
            else
            {
                var get = tile.Methods.Single(m => m.Name == "get_" + name && m.Parameters.Count == 0);
                il.Emit(OpCodes.Call, get);
                if (get.ReturnType is ByReferenceType br)
                    il.Emit(br.ElementType.MetadataType == MetadataType.Byte ? OpCodes.Ldind_U1
                        : br.ElementType.MetadataType == MetadataType.UInt16 ? OpCodes.Ldind_U2 : OpCodes.Ldind_I2);
            }
        }
        MethodDefinition TileMethod(string name) => tile.Methods.Single(m => m.Name == name && m.Parameters.Count == 0);
        for (int axis = 0; axis < 2; axis++)
        {
            il.Emit(axis == 0 ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ble, no);
            il.Emit(axis == 0 ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == (axis == 0 ? "maxTilesX" : "maxTilesY")));
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Bge, no);
        }
        TileAt(0, 0, current);
        if (!valueTile) { Load(current); il.Emit(OpCodes.Brfalse, no); }
        Load(current);
        il.Emit(valueTile ? OpCodes.Call : OpCodes.Callvirt, TileMethod("active"));
        il.Emit(OpCodes.Brfalse, no);
        Property("type"); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Bgt_Un, no);
        foreach (string name in new[] { "inActive", "halfBrick", "slope", "color", "invisibleBlock", "fullbrightBlock" })
        {
            Load(current);
            il.Emit(valueTile ? OpCodes.Call : OpCodes.Callvirt, TileMethod(name));
            il.Emit(OpCodes.Brtrue, no);
        }
        Property("liquid"); il.Emit(OpCodes.Brtrue, no);
        foreach (string name in new[] { "frameX", "frameY" })
        {
            Property(name); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Blt, no);
        }
        il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "tileFrame"));
        Property("type"); il.Emit(OpCodes.Ldelem_I4); il.Emit(OpCodes.Brtrue, no);
        il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "tileSolid"));
        Property("type"); il.Emit(OpCodes.Ldelem_U1); il.Emit(OpCodes.Brfalse, no);
        il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "tileSolidTop"));
        Property("type"); il.Emit(OpCodes.Ldelem_U1); il.Emit(OpCodes.Brtrue, no);
        // Native basic blocks expose extra strips next to half-bricks. Preserve
        // that native geometry instead of caching an incorrect flat 16x16 quad.
        foreach (int dx in new[] { -1, 1 })
        {
            TileAt(dx, 0, neighbor);
            if (!valueTile) { Load(neighbor); il.Emit(OpCodes.Brfalse, no); }
            Load(neighbor);
            il.Emit(valueTile ? OpCodes.Call : OpCodes.Callvirt, TileMethod("halfBrick"));
            il.Emit(OpCodes.Brtrue, no);
        }
        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Conv_U8);
        Property("type"); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Or);
        Property("frameX"); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Or);
        Property("frameY"); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Ldc_I4, 18); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Ret);
        il.Append(no); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Ret);
        return method;
    }

    static MethodDefinition CreateTexture(ModuleDefinition game, TypeDefinition main, TypeDefinition drawing, TypeReference texture)
    {
        var method = NewMethod(main, "NxBasicTileTexture", texture, true, game.TypeSystem.Int32);
        var assets = RequiredType(game, "Terraria.GameContent.TextureAssets").Fields.Single(f => f.Name == "Tile");
        var value = drawing.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>().First(m => m.Name == "get_Value"
                && m.DeclaringType is GenericInstanceType gi && gi.GenericArguments.Any(a => a.FullName == texture.FullName));
        var load = main.Methods.Single(m => m.Name == "LoadTiles" && m.Parameters.Count == 1);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "instance"));
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Callvirt, load);
        il.Emit(OpCodes.Ldsfld, assets); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, value); il.Emit(OpCodes.Ret);
        return method;
    }

    static MethodDefinition CreateDraw(ModuleDefinition game, TypeDefinition main, TypeDefinition drawing,
        TypeReference texture, TypeReference vector, TypeReference rectangle, TypeReference color, bool modded)
    {
        var method = NewMethod(main, "NxDrawCachedTile", game.TypeSystem.Void, true, texture, vector, rectangle);
        var il = method.Body.GetILProcessor();
        var references = drawing.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>().ToList();
        var white = references.First(m => m.DeclaringType.FullName == color.FullName && m.Name == "get_White");
        if (modded)
        {
            var native = new MethodReference("Draw", game.TypeSystem.Void,
                main.Fields.Single(f => f.Name == "spriteBatch").FieldType) { HasThis = true };
            native.Parameters.Add(new ParameterDefinition(texture));
            native.Parameters.Add(new ParameterDefinition(vector));
            var nullable = new GenericInstanceType(new TypeReference("System", "Nullable`1", game, game.TypeSystem.CoreLibrary, true));
            nullable.GenericArguments.Add(rectangle);
            native.Parameters.Add(new ParameterDefinition(nullable));
            native.Parameters.Add(new ParameterDefinition(color));
            var ctor = references.First(m => m.Name == ".ctor" && m.DeclaringType is GenericInstanceType gi
                && gi.ElementType.FullName == "System.Nullable`1" && gi.GenericArguments[0].FullName == rectangle.FullName);
            il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "spriteBatch"));
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Newobj, ctor); il.Emit(OpCodes.Call, white); il.Emit(OpCodes.Callvirt, native);
        }
        else
        {
            var batch = main.Fields.Single(f => f.Name == "tileBatch");
            var layer = RequiredType(game, "Terraria.Graphics.TileBatch").Methods.Single(m => m.Name == "SetLayer");
            il.Emit(OpCodes.Ldsfld, batch);
            il.Emit(OpCodes.Ldsfld, drawing.Fields.Single(f => f.Name == "Layer_Tiles"));
            il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Callvirt, layer);
            var native = references.First(m => m.Name == "Draw" && m.DeclaringType.FullName == batch.FieldType.FullName
                && m.Parameters.Count == 7 && m.Parameters[2].ParameterType.FullName == rectangle.FullName);
            var colors = RequiredType(game, "Terraria.Graphics.VertexColors").Methods.Single(m => m.Name == "op_Implicit"
                && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == color.FullName);
            var zero = references.First(m => m.Name == "get_Zero" && m.DeclaringType.FullName == vector.FullName);
            il.Emit(OpCodes.Ldsfld, batch); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, white); il.Emit(OpCodes.Call, colors); il.Emit(OpCodes.Call, zero);
            il.Emit(OpCodes.Ldc_R4, 1f); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Callvirt, native);
        }
        il.Emit(OpCodes.Ret);
        return method;
    }

    static MethodDefinition CreateAllowed(ModuleDefinition game, TypeDefinition main, bool modded)
    {
        var method = NewMethod(main, "NxCanCacheBasicTiles", game.TypeSystem.Boolean, true);
        var il = method.Body.GetILProcessor();
        var no = Instruction.Create(OpCodes.Ldc_I4_0);
        foreach (string name in new[] { "drawToScreen", "gameMenu" })
        {
            il.Emit(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == name)); il.Emit(OpCodes.Brtrue, no);
        }
        var shimmer = main.Fields.Single(f => f.Name == "shimmerAlpha" && f.IsStatic
            && f.FieldType.MetadataType == MetadataType.Single);
        il.Emit(OpCodes.Ldsfld, shimmer); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bgt, no);
        if (modded)
        {
            var loader = RequiredType(game, "Terraria.ModLoader.TileLoader");
            var gate = NewMethod(loader, "NxHasNoGlobalDrawingHooks", game.TypeSystem.Boolean, true);
            gate.Attributes = (gate.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Assembly;
            var gateIl = gate.Body.GetILProcessor();
            var hooked = Instruction.Create(OpCodes.Ldc_I4_0);
            // Read private arrays inside TileLoader, without widening existing
            // game API visibility or making illegal cross-type private accesses.
            foreach (string name in new[] { "HookPreDraw", "HookPostDraw", "HookDrawEffects", "HookEmitParticles",
                "HookSpecialDraw", "HookSetSpriteEffects", "HookAnimateTile", "HookIsTileDangerous",
                "HookIsTileSpelunkable", "HookIsTileBiomeSightable" })
            {
                var field = loader.Fields.Single(f => f.Name == name);
                if (!(field.FieldType is ArrayType))
                    throw new InvalidDataException("Unexpected global tile hook storage: " + field.FullName);
                var next = Instruction.Create(OpCodes.Nop);
                gateIl.Emit(OpCodes.Ldsfld, field); gateIl.Emit(OpCodes.Brfalse, next);
                gateIl.Emit(OpCodes.Ldsfld, field); gateIl.Emit(OpCodes.Ldlen); gateIl.Emit(OpCodes.Brtrue, hooked);
                gateIl.Append(next);
            }
            gateIl.Emit(OpCodes.Ldc_I4_1); gateIl.Emit(OpCodes.Ret); gateIl.Append(hooked); gateIl.Emit(OpCodes.Ret);
            il.Emit(OpCodes.Call, gate); il.Emit(OpCodes.Brfalse, no);
        }
        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret); il.Append(no); il.Emit(OpCodes.Ret);
        return method;
    }

    static void ApplyLightingWorker(ModuleDefinition game, ModuleDefinition helper)
    {
        var map = RequiredType(game, "Terraria.Graphics.Light.LightMap");
        var blur = map.Methods.Single(m => m.Name == "Blur" && m.Parameters.Count == 0);
        var methods = new Dictionary<MethodDefinition, MethodDefinition>();
        MethodDefinition Clone(MethodDefinition original)
        {
            if (methods.TryGetValue(original, out var known))
                return known;
            if (original.IsStatic || original.HasGenericParameters || !original.HasBody || original.IsConstructor)
                throw new InvalidDataException("Unexpected LightMap math dependency: " + original.FullName);
            var clone = NewMethod(map, "NxPure_" + original.Name, original.ReturnType, false,
                original.Parameters.Select(p => p.ParameterType).ToArray());
            methods.Add(original, clone);
            CopyBody(original, clone, operand =>
            {
                if (operand is MethodReference reference)
                {
                    if (reference.DeclaringType.FullName == map.FullName)
                        return Clone(reference.Resolve());
                    string owner = reference.DeclaringType.FullName;
                    if (!(owner.StartsWith("System.", StringComparison.Ordinal)
                        || owner.StartsWith("Microsoft.Xna.Framework.", StringComparison.Ordinal)
                        || owner == "Terraria.Utilities.FastRandom"
                        || owner == "ReLogic.Threading.FastParallel"
                        || owner == "ReLogic.Threading.ParallelForAction"))
                        throw new InvalidDataException("LightMap worker cannot run external callback: " + reference.FullName);
                }
                if (operand is FieldReference field && field.DeclaringType.FullName != map.FullName
                    && !field.DeclaringType.FullName.StartsWith("Microsoft.Xna.Framework.", StringComparison.Ordinal))
                    throw new InvalidDataException("LightMap worker cannot access shared state: " + field.FullName);
                return operand;
            });
            return clone;
        }
        var pure = Clone(blur);
        var action = new TypeReference("System", "Action", game, game.TypeSystem.CoreLibrary);
        var cached = new FieldDefinition("_nxPureBlurAction", FieldAttributes.Private, action);
        map.Fields.Add(cached);
        var ctor = new MethodReference(".ctor", game.TypeSystem.Void, action) { HasThis = true };
        ctor.Parameters.Add(new ParameterDefinition(game.TypeSystem.Object));
        ctor.Parameters.Add(new ParameterDefinition(game.TypeSystem.IntPtr));
        var run = game.ImportReference(RequiredType(helper, "NxPerformance.LightingWorker").Methods.Single(m => m.Name == "Run"));
        var enabled = game.ImportReference(RequiredType(helper, "NxPerformance.LightingWorker").Methods.Single(m => m.Name == "get_Enabled"));
        var original = blur.Body.Instructions[0];
        var prefix = new MethodDefinition("prefix", MethodAttributes.Static, game.TypeSystem.Void);
        var il = prefix.Body.GetILProcessor();
        il.Emit(OpCodes.Call, enabled); il.Emit(OpCodes.Brfalse, original);
        var modLoader = game.GetType("Terraria.ModLoader.ModLoader");
        if (modLoader != null)
        {
            // Arbitrary user mods can IL-patch lighting math or its dependencies.
            // Retain their full native path; only bare tML's builtin ModLoader
            // mod (at most one entry) is eligible for the audited worker clone.
            il.Emit(OpCodes.Call, modLoader.Methods.Single(m => m.Name == "get_Mods"));
            il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Bgt_Un, original);
        }
        var execute = Instruction.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, cached); il.Emit(OpCodes.Brtrue, execute);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldftn, pure);
        il.Emit(OpCodes.Newobj, ctor); il.Emit(OpCodes.Stfld, cached);
        il.Append(execute); il.Emit(OpCodes.Ldfld, cached); il.Emit(OpCodes.Call, run); il.Emit(OpCodes.Ret);
        var destination = blur.Body.GetILProcessor();
        foreach (var instruction in prefix.Body.Instructions)
            destination.InsertBefore(original, instruction);
        WidenBranches(blur);
    }

    static void CopyBody(MethodDefinition source, MethodDefinition target, Func<object, object> member)
    {
        target.Body = new MethodBody(target) { InitLocals = source.Body.InitLocals, MaxStackSize = source.Body.MaxStackSize };
        foreach (var local in source.Body.Variables)
            target.Body.Variables.Add(new VariableDefinition(local.VariableType));
        var instructions = source.Body.Instructions.ToDictionary(i => i, i => Instruction.Create(OpCodes.Nop));
        foreach (var original in source.Body.Instructions)
        {
            var copy = instructions[original];
            copy.OpCode = original.OpCode;
            copy.Operand = original.Operand switch
            {
                null => null,
                Instruction branch => instructions[branch],
                Instruction[] branches => branches.Select(b => instructions[b]).ToArray(),
                VariableDefinition local => target.Body.Variables[local.Index],
                ParameterDefinition parameter => target.Parameters[parameter.Index],
                var value => member(value)
            };
            target.Body.Instructions.Add(copy);
        }
        foreach (var handler in source.Body.ExceptionHandlers)
            target.Body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
            {
                TryStart = instructions[handler.TryStart],
                TryEnd = handler.TryEnd == null ? null : instructions[handler.TryEnd],
                HandlerStart = instructions[handler.HandlerStart],
                HandlerEnd = handler.HandlerEnd == null ? null : instructions[handler.HandlerEnd],
                FilterStart = handler.FilterStart == null ? null : instructions[handler.FilterStart],
                CatchType = handler.CatchType
            });
    }

    static void EndInFinally(MethodDefinition method, MethodReference end)
    {
        var start = method.Body.Instructions[0];
        var exit = Instruction.Create(OpCodes.Ret);
        foreach (var instruction in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret))
        {
            instruction.OpCode = OpCodes.Leave;
            instruction.Operand = exit;
        }
        var handler = Instruction.Create(OpCodes.Call, end);
        var il = method.Body.GetILProcessor();
        il.Append(handler); il.Emit(OpCodes.Endfinally); il.Append(exit);
        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            { TryStart = start, TryEnd = handler, HandlerStart = handler, HandlerEnd = exit });
        WidenBranches(method);
    }

    static MethodDefinition NewMethod(TypeDefinition owner, string name, TypeReference result, bool isStatic, params TypeReference[] parameters)
    {
        var method = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.HideBySig
            | (isStatic ? MethodAttributes.Static : 0), result);
        foreach (var parameter in parameters)
            method.Parameters.Add(new ParameterDefinition(parameter));
        owner.Methods.Add(method);
        return method;
    }

    static TypeDefinition RequiredType(ModuleDefinition module, string name) =>
        module.GetType(name) ?? throw new InvalidDataException("Required performance type missing: " + name);
    static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module) => module.Types.SelectMany(Walk);
    static IEnumerable<TypeDefinition> Walk(TypeDefinition type)
    {
        yield return type;
        foreach (var nested in type.NestedTypes.SelectMany(Walk))
            yield return nested;
    }

    static void WidenBranches(MethodDefinition method)
    {
        foreach (var instruction in method.Body.Instructions)
            instruction.OpCode = instruction.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge, Code.Bge_Un_S => OpCodes.Bge_Un,
                Code.Bgt_S => OpCodes.Bgt, Code.Bgt_Un_S => OpCodes.Bgt_Un, Code.Ble_S => OpCodes.Ble,
                Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_S => OpCodes.Blt, Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Bne_Un_S => OpCodes.Bne_Un, Code.Leave_S => OpCodes.Leave, _ => instruction.OpCode
            };
    }
}
