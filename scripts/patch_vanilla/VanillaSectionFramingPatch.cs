using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// Proactively frame loaded vanilla sections in their original x-major/y-minor order. Offscreen
// work is clock-limited to about 1.5 ms (checked every eight tiles); visible work finishes before
// the existing lazy path. Restart after tile reloads/visibility changes and drop teleported work.
// Vanilla Tile is a nullable class: preserve SectionTileFrame's allocation before each Reframe.
// 1.4.5.8 removed noMapUpdate: it queues a map rectangle instead. Frame every tile first,
// then queue that same clamped footprint under the budget, before marking the section framed.
static class VanillaSectionFramingPatch
{
    const int MarginX = 100, MarginY = 75; // tiles beyond the drawn area: half a section
    const int BudgetDivisor = 667;          // Stopwatch.Frequency / 667 = 1.5 ms per drawn frame
    const int ClockEvery = 8;               // maximum tiles between clock reads

    public static void Apply(ModuleDefinition module)
    {
        var main = module.GetType("Terraria.Main");
        var worldGen = module.GetType("Terraria.WorldGen");
        var sections = module.GetType("Terraria.WorldSections");
        var tileDrawing = module.GetType("Terraria.GameContent.Drawing.TileDrawing");
        var netplay = module.GetType("Terraria.Netplay");
        var int32 = module.TypeSystem.Int32;
        if (sections.Fields.Any(f => f.Name.StartsWith("_nxPreframe") || f.Name == "_nxLoads")
            || sections.Methods.Any(m => m.Name == "NxPreframe"))
            throw new InvalidOperationException("WorldSections already has preframing state");

        // What the helper reproduces: SectionTileFrame's per-tile work and bounds, and the lazy check.
        var sectionTileFrame = Method(worldGen, "SectionTileFrame", int32, int32, int32, int32);
        Expect(sectionTileFrame,
            "ldsfld System.Int32 Terraria.Main::mapTimeMax", "ldc.i4.s 10", "add", "stsfld System.Int32 Terraria.Main::mapTime",
            "ldarg.0", "ldarg.1", "ldarg.2", "ldarg.3", "ldloca.s V_0", "ldloca.s V_1", "ldloca.s V_2", "ldloca.s V_3",
            "call System.Void Terraria.WorldGen::GetSectionBounds(System.Int32,System.Int32,System.Int32,System.Int32,System.Int32&,System.Int32&,System.Int32&,System.Int32&)");
        Expect(sectionTileFrame, "ldloc.0", "ldc.i4.1", "sub", "stloc.s V_4", "br");
        Expect(sectionTileFrame, "ldloc.2", "ldc.i4.1", "sub", "stloc.s V_5", "br");
        Expect(sectionTileFrame,
            "ldloc.s V_4", "ldloc.s V_5", "ldc.i4.1",
            "call System.Void Terraria.WorldGen::Reframe(System.Int32,System.Int32,System.Boolean)",
            "ldloc.s V_5", "ldc.i4.1", "add", "stloc.s V_5", "ldloc.s V_5", "ldloc.3", "ldc.i4.1", "add", "blt",
            "ldloc.s V_4", "ldc.i4.1", "add", "stloc.s V_4", "ldloc.s V_4", "ldloc.1", "ldc.i4.1", "add", "blt");
        Expect(sectionTileFrame, "callvirt System.Void Terraria.WorldSections::SetSectionFramed(System.Int32,System.Int32)");
        if (worldGen.Fields.Any(f => f.Name == "noMapUpdate") || sectionTileFrame.Body.Instructions.Last().OpCode != OpCodes.Ret)
            throw new InvalidOperationException("expected 1.4.5.8 map-queue framing, not legacy noMapUpdate framing");
        var calls = sectionTileFrame.Body.Instructions.Where(i => i.OpCode.FlowControl == FlowControl.Call)
            .Select(i => ((MethodReference)i.Operand).Name).ToList();
        if (!calls.SequenceEqual(new[] { "GetSectionBounds", ".ctor", "Add", "Get", ".ctor", "Set", "Reframe", "SetSectionFramed" }))
            throw new InvalidOperationException("unexpected WorldGen.SectionTileFrame calls: " + string.Join(", ", calls));
        var getSectionBounds = Callee(sectionTileFrame, "GetSectionBounds");
        var reframe = Callee(sectionTileFrame, "Reframe");
        var setSectionFramed = Callee(sectionTileFrame, "SetSectionFramed");
        var mapAdd = Callee(sectionTileFrame, "Add");
        if (mapAdd.DeclaringType.FullName != "Terraria.Map.MapUpdateQueue" || !mapAdd.IsStatic
            || mapAdd.Parameters.Count != 1 || mapAdd.Parameters[0].ParameterType.FullName != "Microsoft.Xna.Framework.Rectangle")
            throw new InvalidOperationException("unexpected section map queue call");
        var rectangle = mapAdd.Parameters[0].ParameterType;
        var rectangleCtor = (MethodReference)sectionTileFrame.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj
            && i.Operand is MethodReference m && m.DeclaringType.FullName == rectangle.FullName).Operand;
        Expect(sectionTileFrame,
            "ldloc.0", "ldc.i4.2", "sub", "ldloc.2", "ldc.i4.2", "sub",
            "ldloc.1", "ldloc.0", "sub", "ldc.i4.4", "add", "ldloc.3", "ldloc.2", "sub", "ldc.i4.4", "add",
            "newobj " + rectangleCtor.FullName, "call " + mapAdd.FullName);
        var clamp = Callee(mapAdd, "ClampToWorld");
        if (clamp.DeclaringType.FullName != "Terraria.WorldBuilding.WorldUtils" || clamp.Parameters.Count != 2)
            throw new InvalidOperationException("unexpected map rectangle clamping");
        var rectangleMembers = mapAdd.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Where(m => m.DeclaringType.FullName == rectangle.FullName).ToList();
        MethodReference RectangleEdge(string name) => rectangleMembers.Single(m => m.Name == "get_" + name);
        var mapAddTile = Method(mapAdd.DeclaringType, "Add", int32, int32);
        if (!mapAddTile.IsPublic || !mapAddTile.IsStatic || mapAddTile.ReturnType.MetadataType != MetadataType.Void)
            throw new InvalidOperationException("unexpected point map-queue API");
        // Area processing only updates queued, lit cells; the point API queues exactly those
        // cells. This lets a large rectangle be split without adding per-slice area-list entries.
        var worldMap = module.GetType("Terraria.Map.WorldMap");
        var mapTile = module.GetType("Terraria.Map.MapTile");
        var mapLight = mapTile.Fields.Single(f => f.Name == "Light" && f.FieldType.MetadataType == MetadataType.Byte);
        var queueCell = Method(worldMap, "QueueUpdate", new ByReferenceType(mapTile));
        var updateCell = Method(worldMap, "UpdateType", int32, int32, new ByReferenceType(mapTile));
        var getQueued = Callee(queueCell, "get_UpdateQueued");
        var setQueued = Callee(queueCell, "set_UpdateQueued");
        if (!Text(queueCell).SequenceEqual(new[]
            {
                "ldarg.1", "ldfld " + mapLight.FullName, "brfalse", "ldarg.1", "call " + getQueued.FullName,
                "brfalse", "ldc.i4.0", "ret", "ldarg.1", "ldc.i4.1", "call " + setQueued.FullName, "ldc.i4.1", "ret",
            }))
            throw new InvalidOperationException("unexpected map-cell queue predicate");
        Expect(updateCell,
            "ldarg.3", "call " + getQueued.FullName, "brtrue", "ldc.i4.0", "ret",
            "ldarg.3", "ldc.i4.0", "call " + setQueued.FullName,
            "ldarg.3", "ldfld " + mapLight.FullName, "brtrue", "ldc.i4.0", "ret");
        Expect(mapAddTile, "ldsfld Terraria.Map.WorldMap Terraria.Main::Map", "ldarg.0", "ldarg.1",
            "callvirt System.Boolean Terraria.Map.WorldMap::QueueUpdate(System.Int32,System.Int32)", "brtrue", "ret");
        var tile = module.GetType("Terraria.Tile");
        var tiles = main.Fields.Single(f => f.Name == "tile" && f.IsStatic);
        if (tile.IsValueType || tiles.FieldType is not ArrayType { Rank: 2 } tileArray
            || tileArray.ElementType.FullName != tile.FullName)
            throw new InvalidOperationException("expected nullable vanilla Tile[,] storage");
        var tileGet = (MethodReference)sectionTileFrame.Body.Instructions.Single(i =>
            i.Operand is MethodReference m && m.Name == "Get").Operand;
        var tileSet = (MethodReference)sectionTileFrame.Body.Instructions.Single(i =>
            i.Operand is MethodReference m && m.Name == "Set").Operand;
        var tileCtor = Method(tile, ".ctor");
        Expect(sectionTileFrame,
            "ldsfld " + tiles.FullName, "ldloc.s V_4", "ldloc.s V_5", "call " + tileGet.FullName, "brtrue",
            "ldsfld " + tiles.FullName, "ldloc.s V_4", "ldloc.s V_5", "newobj " + tileCtor.FullName,
            "call " + tileSet.FullName, "ldloc.s V_4", "ldloc.s V_5", "ldc.i4.1", "call " + reframe.FullName);
        var boundsParameters = getSectionBounds.Parameters.Skip(4).Select(p => p.Name);
        if (!boundsParameters.SequenceEqual(new[] { "tileStartX", "tileEndX", "tileStartY", "tileEndY" }))
            throw new InvalidOperationException("unexpected WorldGen.GetSectionBounds parameters");

        var withCheck = Method(worldGen, "SectionTileFrameWithCheck", int32, int32, int32, int32);
        Expect(withCheck, "callvirt System.Boolean Terraria.WorldSections::SectionLoaded(System.Int32,System.Int32)", "brfalse");
        Expect(withCheck, "callvirt System.Boolean Terraria.WorldSections::SectionFramed(System.Int32,System.Int32)", "brtrue");
        var sectionLoaded = Callee(withCheck, "SectionLoaded");
        var sectionFramed = Callee(withCheck, "SectionFramed");
        Expect(withCheck, "call System.Void Terraria.WorldGen::SectionTileFrame(System.Int32,System.Int32,System.Int32,System.Int32)");

        // 1.4.5.8 uses scaled camera position/size (not screenWidth/Height) and a static draw-area
        // method. Clone only its guarded, side-effect-free arithmetic/clamping prefix, before its
        // lazy framing calls, so proactive selection sees exactly the same area as the lazy path.
        var ensureWindGrid = Method(tileDrawing, "EnsureWindGridSize");
        var vector2 = ensureWindGrid.Body.Variables[0].VariableType;
        var screenDrawArea = Method(tileDrawing, "GetScreenDrawArea", module.TypeSystem.Boolean, new ByReferenceType(vector2),
            new ByReferenceType(int32), new ByReferenceType(int32), new ByReferenceType(int32), new ByReferenceType(int32));
        if (!screenDrawArea.IsStatic || tileDrawing.Methods.Any(m => m.Name == "NxPreframeDrawArea"))
            throw new InvalidOperationException("unexpected static draw-area method/duplicate helper");
        Expect(ensureWindGrid,
            "ldsfld System.Boolean Terraria.Main::drawToScreen", "ldc.i4.0", "ceq",
            "ldloca.s V_0", "ldloca.s V_1", "ldloca.s V_2", "ldloca.s V_3", "ldloca.s V_4", "call " + screenDrawArea.FullName);
        var areaEnd = Expect(screenDrawArea,
            "ldsfld Terraria.WorldSections Terraria.Main::sectionManager",
            "callvirt System.Boolean Terraria.WorldSections::get_AnyUnfinishedSections()", "brfalse");
        var anyUnfinished = (MethodReference)areaEnd.Next.Operand;
        var prefix = screenDrawArea.Body.Instructions.TakeWhile(i => i != areaEnd).ToList();
        var prefixCalls = prefix.Where(i => i.OpCode.FlowControl == FlowControl.Call).Select(i => ((MethodReference)i.Operand).FullName);
        if (prefix.Count != 107 || screenDrawArea.Body.ExceptionHandlers.Count != 0
            || !prefixCalls.SequenceEqual(new[]
            {
                "Microsoft.Xna.Framework.Vector2 Terraria.Graphics.Camera::get_ScaledPosition()",
                "Microsoft.Xna.Framework.Vector2 Terraria.Graphics.Camera::get_ScaledSize()",
                "Microsoft.Xna.Framework.Vector2 Microsoft.Xna.Framework.Vector2::get_Zero()",
                "System.Void Microsoft.Xna.Framework.Vector2::.ctor(System.Single,System.Single)",
            }) || prefix.Any(i => i.OpCode == OpCodes.Stsfld || i.OpCode == OpCodes.Stfld))
            throw new InvalidOperationException("unexpected draw-area arithmetic prefix");
        var drawArea = new MethodDefinition("NxPreframeDrawArea",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        foreach (var parameter in screenDrawArea.Parameters)
            drawArea.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, parameter.ParameterType));
        foreach (var variable in screenDrawArea.Body.Variables)
            drawArea.Body.Variables.Add(new VariableDefinition(variable.VariableType));
        drawArea.Body.InitLocals = screenDrawArea.Body.InitLocals;
        var areaCopies = prefix.ToDictionary(i => i, i => Instruction.Create(OpCodes.Nop));
        var areaRet = Instruction.Create(OpCodes.Ret);
        areaCopies.Add(areaEnd, areaRet);
        foreach (var source in prefix)
        {
            var copy = areaCopies[source];
            copy.OpCode = source.OpCode;
            copy.Operand = source.Operand switch
            {
                Instruction target => areaCopies[target],
                VariableDefinition variable => drawArea.Body.Variables[variable.Index],
                ParameterDefinition parameter => drawArea.Parameters[parameter.Index],
                _ => source.Operand,
            };
            drawArea.Body.Instructions.Add(copy);
        }
        drawArea.Body.Instructions.Add(areaRet);
        tileDrawing.Methods.Add(drawArea);
        WidenShortBranches(drawArea.Body);
        VerifyPatched(drawArea, true, "");

        // Tile (re)loads and visibility changes restart the section in progress.
        var loadedRef = Method(sections, "SetSectionLoaded", new ByReferenceType(module.GetType("Terraria.BitsByte")));
        var needRefresh = Method(sections, "SetAllFramedSectionsAsNeedingRefresh");
        // The call site: right before TileDrawing.Update's `this.EnsureWindGridSize()`.
        var update = Method(tileDrawing, "Update");
        var windCall = update.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand == ensureWindGrid).ToList();
        if (windCall.Count != 1 || windCall[0].Previous.OpCode != OpCodes.Ldarg_0
            || update.Body.Instructions.Any(i => i.Operand == windCall[0].Previous || i.Operand is Instruction[] targets && targets.Contains(windCall[0].Previous)))
            throw new InvalidOperationException("unexpected TileDrawing.Update shape around EnsureWindGridSize");

        FieldDefinition AddField(string name, TypeReference type, bool isStatic = false)
        {
            var field = new FieldDefinition(name, FieldAttributes.Private | (isStatic ? FieldAttributes.Static : 0), type);
            sections.Fields.Add(field);
            return field;
        }
        var loads = AddField("_nxLoads", int32);
        var active = AddField("_nxPreframing", module.TypeSystem.Boolean);
        var sectionX = AddField("_nxPreframeSectionX", int32);
        var sectionY = AddField("_nxPreframeSectionY", int32);
        var loadsAtStart = AddField("_nxPreframeLoads", int32);
        var nextX = AddField("_nxPreframeX", int32);
        var nextY = AddField("_nxPreframeY", int32);
        var endX = AddField("_nxPreframeEndX", int32);
        var startY = AddField("_nxPreframeStartY", int32);
        var endY = AddField("_nxPreframeEndY", int32);
        var lastDrawFrame = AddField("_nxPreframeDrawFrame", int32, isStatic: true);
        var queueX = AddField("_nxPreframeQueueX", int32);
        var queueY = AddField("_nxPreframeQueueY", int32);
        var queueStartY = AddField("_nxPreframeQueueStartY", int32);
        var queueEndX = AddField("_nxPreframeQueueEndX", int32);
        var queueEndY = AddField("_nxPreframeQueueEndY", int32);

        foreach (var (method, cause) in new[] { (loadedRef, "tile data (re)loaded"), (needRefresh, "invisible-block visibility changed") })
        {
            WidenShortBranches(method.Body);
            var il = method.Body.GetILProcessor();
            var first = method.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, loads));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Add));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, loads));
            VerifyPatched(method, true, "");
            Console.WriteLine($"FIX WorldSections.{method.Name}: bumps _nxLoads ({cause}), restarting a part-framed section");
        }

        var stopwatch = module.GetTypeReferences().Single(t => t.FullName == "System.Diagnostics.Stopwatch");
        var getTimestamp = new MethodReference("GetTimestamp", module.TypeSystem.Int64, stopwatch);
        var frequency = new FieldReference("Frequency", module.TypeSystem.Int64, stopwatch);
        var max = module.GetMemberReferences().OfType<MethodReference>().Single(r => r.DeclaringType.FullName == "System.Math"
            && r.FullName == "System.Int32 System.Math::Max(System.Int32,System.Int32)");
        var sectionManager = main.Fields.Single(f => f.Name == "sectionManager");
        FieldDefinition MainField(string name) => main.Fields.Single(f => f.Name == name && f.IsStatic);
        var getSectionX = Method(netplay, "GetSectionX", int32);
        var getSectionY = Method(netplay, "GetSectionY", int32);

        var preframe = new MethodDefinition("NxPreframe", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
        sections.Methods.Add(preframe);
        var body = preframe.Body;
        body.InitLocals = true;
        VariableDefinition Local(TypeReference type) { var v = new VariableDefinition(type); body.Variables.Add(v); return v; }
        var sm = Local(sections);
        var off = Local(vector2);
        var queueArea = Local(rectangle);
        var firstX = Local(int32); var lastX = Local(int32); var firstY = Local(int32); var lastY = Local(int32);
        var best = Local(int32); var sx = Local(int32); var sy = Local(int32); var sxEnd = Local(int32);
        var syStart = Local(int32); var syEnd = Local(int32); var distance = Local(int32);
        var x0 = Local(int32); var x1 = Local(int32); var y0 = Local(int32); var y1 = Local(int32);
        var now = Local(module.TypeSystem.Boolean);
        var deadline = Local(module.TypeSystem.Int64);
        var count = Local(int32);
        var oldMapTime = Local(int32);
        var completed = Local(module.TypeSystem.Boolean);
        var e = body.GetILProcessor();
        Instruction Label() => Instruction.Create(OpCodes.Nop);
        var ret = Label(); var select = Label(); var schedule = Label(); var xBody = Label();
        var xCond = Label(); var yBody = Label(); var yNext = Label(); var yCond = Label(); var budget = Label();
        var work = Label(); var loop = Label(); var check = Label(); var done = Label();
        var tryStart = Label(); var restore = Label(); var restoreMapDone = Label(); var tileReady = Label();
        var queueLoop = Label(); var queueCheck = Label(); var complete = Label();
        // Branch to `target` unless the section in progress lies within `slackX`/`slackY` tiles of the drawn area.
        void Outside(int slackX, int slackY, Instruction target)
        {
            foreach (var (field, first, last, size, slack) in new[] { (sectionX, firstX, lastX, 200, slackX), (sectionY, firstY, lastY, 150, slackY) })
            {
                e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, field); e.Emit(OpCodes.Ldc_I4, size); e.Emit(OpCodes.Mul);
                e.Emit(OpCodes.Ldloc, last); e.Emit(OpCodes.Ldc_I4, slack); e.Emit(OpCodes.Add); e.Emit(OpCodes.Bgt, target);
                e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, field); e.Emit(OpCodes.Ldc_I4, size); e.Emit(OpCodes.Mul);
                e.Emit(OpCodes.Ldc_I4, size - 1); e.Emit(OpCodes.Add);
                e.Emit(OpCodes.Ldloc, first); e.Emit(OpCodes.Ldc_I4, slack); e.Emit(OpCodes.Sub); e.Emit(OpCodes.Blt, target);
            }
        }

        // sm = Main.sectionManager; if (sm == null || !sm.AnyUnfinishedSections) return;
        e.Emit(OpCodes.Ldsfld, sectionManager); e.Emit(OpCodes.Stloc, sm);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Brfalse, ret);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Call, anyUnfinished); e.Emit(OpCodes.Brfalse, ret);
        e.Emit(OpCodes.Ldsfld, MainField("drawToScreen")); e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Ceq);
        e.Emit(OpCodes.Ldloca, off); e.Emit(OpCodes.Ldloca, firstX); e.Emit(OpCodes.Ldloca, lastX);
        e.Emit(OpCodes.Ldloca, firstY); e.Emit(OpCodes.Ldloca, lastY); e.Emit(OpCodes.Call, drawArea);
        // Keep the section in progress unless it was framed elsewhere, unloaded, reloaded since it started, or the
        // camera left it (beyond twice the margins: a teleport).
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, active); e.Emit(OpCodes.Brfalse, select);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, loadsAtStart); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, loads);
        e.Emit(OpCodes.Bne_Un, select);
        Outside(2 * MarginX, 2 * MarginY, select);
        EmitSectionCall(e, sm, sectionLoaded, sectionX, sectionY); e.Emit(OpCodes.Brfalse, select);
        EmitSectionCall(e, sm, sectionFramed, sectionX, sectionY); e.Emit(OpCodes.Brfalse, schedule);
        // Otherwise pick the loaded, unframed section nearest the drawn area (tile gap, x plus y) within the margins.
        e.Append(select);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Stfld, active);
        e.Emit(OpCodes.Ldc_I4, int.MaxValue); e.Emit(OpCodes.Stloc, best);
        e.Emit(OpCodes.Ldloc, lastX); e.Emit(OpCodes.Ldc_I4, MarginX); e.Emit(OpCodes.Add); e.Emit(OpCodes.Call, getSectionX); e.Emit(OpCodes.Stloc, sxEnd);
        e.Emit(OpCodes.Ldloc, firstY); e.Emit(OpCodes.Ldc_I4, MarginY); e.Emit(OpCodes.Sub); e.Emit(OpCodes.Call, getSectionY); e.Emit(OpCodes.Stloc, syStart);
        e.Emit(OpCodes.Ldloc, lastY); e.Emit(OpCodes.Ldc_I4, MarginY); e.Emit(OpCodes.Add); e.Emit(OpCodes.Call, getSectionY); e.Emit(OpCodes.Stloc, syEnd);
        e.Emit(OpCodes.Ldloc, firstX); e.Emit(OpCodes.Ldc_I4, MarginX); e.Emit(OpCodes.Sub); e.Emit(OpCodes.Call, getSectionX); e.Emit(OpCodes.Stloc, sx);
        e.Emit(OpCodes.Br, xCond);
        e.Append(xBody);
        e.Emit(OpCodes.Ldloc, syStart); e.Emit(OpCodes.Stloc, sy);
        e.Emit(OpCodes.Br, yCond);
        e.Append(yBody);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sx); e.Emit(OpCodes.Ldloc, sy); e.Emit(OpCodes.Call, sectionLoaded); e.Emit(OpCodes.Brfalse, yNext);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sx); e.Emit(OpCodes.Ldloc, sy); e.Emit(OpCodes.Call, sectionFramed); e.Emit(OpCodes.Brtrue, yNext);
        foreach (var (s, first, last, size) in new[] { (sx, firstX, lastX, 200), (sy, firstY, lastY, 150) })
        {
            // Math.Max(0, Math.Max(s * size - last, first - (s * size + size - 1)))
            e.Emit(OpCodes.Ldc_I4_0);
            e.Emit(OpCodes.Ldloc, s); e.Emit(OpCodes.Ldc_I4, size); e.Emit(OpCodes.Mul); e.Emit(OpCodes.Ldloc, last); e.Emit(OpCodes.Sub);
            e.Emit(OpCodes.Ldloc, first); e.Emit(OpCodes.Ldloc, s); e.Emit(OpCodes.Ldc_I4, size); e.Emit(OpCodes.Mul); e.Emit(OpCodes.Sub);
            e.Emit(OpCodes.Ldc_I4, size - 1); e.Emit(OpCodes.Sub);
            e.Emit(OpCodes.Call, max); e.Emit(OpCodes.Call, max);
        }
        e.Emit(OpCodes.Add); e.Emit(OpCodes.Stloc, distance);
        e.Emit(OpCodes.Ldloc, distance); e.Emit(OpCodes.Ldloc, best); e.Emit(OpCodes.Bge, yNext);
        e.Emit(OpCodes.Ldloc, distance); e.Emit(OpCodes.Stloc, best);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sx); e.Emit(OpCodes.Stfld, sectionX);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sy); e.Emit(OpCodes.Stfld, sectionY);
        e.Append(yNext);
        e.Emit(OpCodes.Ldloc, sy); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stloc, sy);
        e.Append(yCond);
        e.Emit(OpCodes.Ldloc, sy); e.Emit(OpCodes.Ldloc, syEnd); e.Emit(OpCodes.Ble, yBody);
        e.Emit(OpCodes.Ldloc, sx); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stloc, sx);
        e.Append(xCond);
        e.Emit(OpCodes.Ldloc, sx); e.Emit(OpCodes.Ldloc, sxEnd); e.Emit(OpCodes.Ble, xBody);
        e.Emit(OpCodes.Ldloc, best); e.Emit(OpCodes.Ldc_I4, int.MaxValue); e.Emit(OpCodes.Beq, ret);
        // Start it with SectionTileFrame(sx, sy, sx, sy)'s loops: x in [tileStartX - 1, tileEndX], y in [tileStartY - 1, tileEndY].
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, sectionX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, sectionY);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, sectionX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, sectionY);
        e.Emit(OpCodes.Ldloca, x0); e.Emit(OpCodes.Ldloca, x1); e.Emit(OpCodes.Ldloca, y0); e.Emit(OpCodes.Ldloca, y1);
        e.Emit(OpCodes.Call, getSectionBounds);
        foreach (var (field, source, delta) in new[] { (nextX, x0, -1), (endX, x1, 1), (startY, y0, -1), (nextY, y0, -1), (endY, y1, 1) })
        {
            e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, source); e.Emit(OpCodes.Ldc_I4_1); e.Emit(delta < 0 ? OpCodes.Sub : OpCodes.Add);
            e.Emit(OpCodes.Stfld, field);
        }
        // Save the original clamped map footprint for a budgeted post-framing queue phase.
        // MapHelper reads frameX/frameY, so a footprint queued before partial framing could
        // be consumed using stale frames. Point queuing avoids an unbudgeted whole-area walk.
        e.Emit(OpCodes.Ldloc, x0); e.Emit(OpCodes.Ldc_I4_2); e.Emit(OpCodes.Sub);
        e.Emit(OpCodes.Ldloc, y0); e.Emit(OpCodes.Ldc_I4_2); e.Emit(OpCodes.Sub);
        e.Emit(OpCodes.Ldloc, x1); e.Emit(OpCodes.Ldloc, x0); e.Emit(OpCodes.Sub); e.Emit(OpCodes.Ldc_I4_4); e.Emit(OpCodes.Add);
        e.Emit(OpCodes.Ldloc, y1); e.Emit(OpCodes.Ldloc, y0); e.Emit(OpCodes.Sub); e.Emit(OpCodes.Ldc_I4_4); e.Emit(OpCodes.Add);
        e.Emit(OpCodes.Newobj, rectangleCtor); e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Call, clamp); e.Emit(OpCodes.Stloc, queueArea);
        foreach (var (field, edge) in new[] { (queueX, "Left"), (queueY, "Top"), (queueStartY, "Top"), (queueEndX, "Right"), (queueEndY, "Bottom") })
        {
            e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloca, queueArea); e.Emit(OpCodes.Call, RectangleEdge(edge)); e.Emit(OpCodes.Stfld, field);
        }
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, loads); e.Emit(OpCodes.Stfld, loadsAtStart);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Stfld, active);
        // now = the section touches the drawn area, so GetScreenDrawArea would frame all of it next.
        e.Append(schedule);
        e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Stloc, now);
        Outside(0, 0, budget);
        e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Stloc, now);
        e.Emit(OpCodes.Br, work);
        // Otherwise one budgeted step per drawn frame (Main.fpsCount counts draws), however many updates run.
        e.Append(budget);
        e.Emit(OpCodes.Ldsfld, MainField("fpsCount")); e.Emit(OpCodes.Ldsfld, lastDrawFrame); e.Emit(OpCodes.Beq, ret);
        e.Emit(OpCodes.Ldsfld, MainField("fpsCount")); e.Emit(OpCodes.Stsfld, lastDrawFrame);
        e.Append(work);
        e.Emit(OpCodes.Call, getTimestamp); e.Emit(OpCodes.Ldsfld, frequency); e.Emit(OpCodes.Ldc_I4, BudgetDivisor); e.Emit(OpCodes.Conv_I8);
        e.Emit(OpCodes.Div); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stloc, deadline);
        e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Stloc, count);
        e.Emit(OpCodes.Ldsfld, MainField("mapTime")); e.Emit(OpCodes.Stloc, oldMapTime);
        e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Stloc, completed);
        e.Append(tryStart);
        e.Emit(OpCodes.Ldsfld, MainField("mapTimeMax")); e.Emit(OpCodes.Ldc_I4, 10); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stsfld, MainField("mapTime"));
        // Resume framing until every tile is complete; only then queue the final map footprint.
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, endX);
        e.Emit(OpCodes.Blt, loop);
        e.Append(queueLoop);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueEndX);
        e.Emit(OpCodes.Bge, complete);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueY);
        e.Emit(OpCodes.Call, mapAddTile);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueY); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stfld, queueY);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueY); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueEndY); e.Emit(OpCodes.Blt, queueCheck);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueStartY); e.Emit(OpCodes.Stfld, queueY);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, queueX); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stfld, queueX);
        e.Append(queueCheck);
        e.Emit(OpCodes.Ldloc, now); e.Emit(OpCodes.Brtrue, queueLoop);
        e.Emit(OpCodes.Ldloc, count); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Dup); e.Emit(OpCodes.Stloc, count);
        e.Emit(OpCodes.Ldc_I4, ClockEvery - 1); e.Emit(OpCodes.And); e.Emit(OpCodes.Brtrue, queueLoop);
        e.Emit(OpCodes.Call, getTimestamp); e.Emit(OpCodes.Ldloc, deadline); e.Emit(OpCodes.Bge, done);
        e.Emit(OpCodes.Br, queueLoop);
        // WorldGen.Reframe(x, y, true), in vanilla order; after the last column, queue the map.
        e.Append(loop);
        // SectionTileFrame creates a Tile only when this array element is null.
        e.Emit(OpCodes.Ldsfld, tiles);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextY);
        e.Emit(OpCodes.Call, tileGet); e.Emit(OpCodes.Brtrue, tileReady);
        e.Emit(OpCodes.Ldsfld, tiles);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextY);
        e.Emit(OpCodes.Newobj, tileCtor); e.Emit(OpCodes.Call, tileSet);
        e.Append(tileReady);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextY);
        e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Call, reframe);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextY); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stfld, nextY);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextY); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, endY); e.Emit(OpCodes.Blt, check);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, startY); e.Emit(OpCodes.Stfld, nextY);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stfld, nextX);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, nextX); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, endX); e.Emit(OpCodes.Blt, check);
        e.Emit(OpCodes.Br, queueLoop);
        e.Append(complete);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldc_I4_0); e.Emit(OpCodes.Stfld, active);
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, loadsAtStart); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, loads); e.Emit(OpCodes.Bne_Un, done);
        e.Emit(OpCodes.Ldsfld, MainField("mapTimeMax")); e.Emit(OpCodes.Ldc_I4, 10); e.Emit(OpCodes.Add); e.Emit(OpCodes.Stsfld, MainField("mapTime"));
        EmitSectionCall(e, sm, setSectionFramed, sectionX, sectionY);
        e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Stloc, completed);
        e.Emit(OpCodes.Br, done);
        e.Append(check);
        e.Emit(OpCodes.Ldloc, now); e.Emit(OpCodes.Brtrue, loop);
        e.Emit(OpCodes.Ldloc, count); e.Emit(OpCodes.Ldc_I4_1); e.Emit(OpCodes.Add); e.Emit(OpCodes.Dup); e.Emit(OpCodes.Stloc, count);
        e.Emit(OpCodes.Ldc_I4, ClockEvery - 1); e.Emit(OpCodes.And); e.Emit(OpCodes.Brtrue, loop);
        e.Emit(OpCodes.Call, getTimestamp); e.Emit(OpCodes.Ldloc, deadline); e.Emit(OpCodes.Blt, loop);
        e.Append(done);
        e.Emit(OpCodes.Leave, ret);
        e.Append(restore);
        e.Emit(OpCodes.Ldloc, completed); e.Emit(OpCodes.Brtrue, restoreMapDone);
        e.Emit(OpCodes.Ldloc, oldMapTime); e.Emit(OpCodes.Stsfld, MainField("mapTime"));
        e.Append(restoreMapDone);
        e.Emit(OpCodes.Endfinally);
        e.Append(ret);
        e.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart, TryEnd = restore, HandlerStart = restore, HandlerEnd = ret,
        });
        VerifyPatched(preframe, true, "");
        Console.WriteLine($"FIX WorldSections.NxPreframe: frames the loaded, unframed section nearest the drawn area (within {MarginX}x{MarginY} tiles) for up to 1.5 ms per drawn frame");

        WidenShortBranches(update.Body);
        update.Body.GetILProcessor().InsertBefore(windCall[0].Previous, Instruction.Create(OpCodes.Call, preframe));
        VerifyPatched(update, true, "");
        Console.WriteLine("FIX TileDrawing.Update: WorldSections.NxPreframe before EnsureWindGridSize's on-demand section framing");
    }

    static void EmitSectionCall(ILProcessor e, VariableDefinition sm, MethodReference method, FieldReference x, FieldReference y)
    {
        e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, x); e.Emit(OpCodes.Ldloc, sm); e.Emit(OpCodes.Ldfld, y);
        e.Emit(OpCodes.Call, method);
    }

    static MethodDefinition Method(TypeDefinition type, string name, params TypeReference[] parameters) =>
        type.Methods.Single(m => m.Name == name && m.HasBody
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters.Select(p => p.FullName)));

    // The method `method` calls by that name (once); every callee used here is defined in Terraria.exe.
    static MethodDefinition Callee(MethodDefinition method, string name) => (MethodDefinition)method.Body.Instructions
        .Single(i => i.OpCode.FlowControl == FlowControl.Call && ((MethodReference)i.Operand).Name == name).Operand;

    // Instruction text without offsets; branches print only their opcode, long form.
    static List<string> Text(MethodDefinition method) => method.Body.Instructions.Select(i => i.Operand is Instruction
        ? i.OpCode.Name.Replace(".s", "") : i.ToString().Substring(i.ToString().IndexOf(':') + 2)).ToList();

    // The first instruction of the only occurrence of `run` in `method`; throws unless there is exactly one.
    static Instruction Expect(MethodDefinition method, params string[] run)
    {
        var text = Text(method);
        var starts = Enumerable.Range(0, Math.Max(0, text.Count - run.Length + 1))
            .Where(i => text.Skip(i).Take(run.Length).SequenceEqual(run)).ToList();
        if (starts.Count != 1)
            throw new InvalidOperationException($"{method.FullName}: expected one '{string.Join("; ", run)}', found {starts.Count}");
        return method.Body.Instructions[starts[0]];
    }
}
