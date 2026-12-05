using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Shared by the vanilla patcher and NxFix. Both modules must be written and AOT-compiled
// after this pass. It adds no assembly dependency and never imports the patch tool itself.
internal static partial class ViewAndPacingPatch
{
    const string GameName = "Microsoft.Xna.Framework.Game";
    const string Prefix = "_NXPerf";

    // tileWalkProfile installs the tile_walk_profile probes (TileWalkProfilePatch.cs). Profiler builds
    // only: disabled probes still cost a call per probe per tile and per sprite, 4.6% of each tile
    // render-target refresh on a Switch Lite at stock clocks (2026-12-01 traversal profile).
    public static void Apply(ModuleDefinition module, ModuleDefinition fna, ModuleDefinition helper, bool tileWalkProfile = false)
    {
        Require(module.Assembly.Name.Name == "Terraria" || module.Assembly.Name.Name == "tModLoader",
            "expected Terraria or tModLoader");
        Require(fna.Assembly.Name.Name == "FNA", "expected FNA");
        var main = module.GetType("Terraria.Main") ?? throw new InvalidDataException("Terraria.Main missing");
        var game = fna.GetType(GameName) ?? throw new InvalidDataException("FNA Game missing");
        Require(main.BaseType.FullName == GameName, "unexpected Main base class");
        Require(!main.Methods.Any(m => m.Name.StartsWith(Prefix, StringComparison.Ordinal)) &&
            !game.Fields.Any(f => f.Name.StartsWith(Prefix, StringComparison.Ordinal)), "performance pass already applied");
        Require(!main.Methods.Any(m => m.Name == "BeginDraw"), "Main already overrides BeginDraw");

        var initialize = Method(main, "Initialize", "System.Void");
        var update = Method(main, "Update", "System.Void", "Microsoft.Xna.Framework.GameTime");
        var doUpdate = Method(main, "DoUpdate", "System.Void", "Microsoft.Xna.Framework.GameTime&");
        var doDraw = Method(main, "DoDraw", "System.Void", "Microsoft.Xna.Framework.GameTime");
        var tick = Method(game, "Tick", "System.Void");
        var beginDraw = Method(game, "BeginDraw", "System.Boolean");
        var setFixed = Method(game, "set_IsFixedTimeStep", "System.Void", "System.Boolean");
        var setTarget = Method(game, "set_TargetElapsedTime", "System.Void", "System.TimeSpan");
        Require(beginDraw.IsVirtual && beginDraw.IsFamily && !beginDraw.IsFinal,
            "unexpected FNA BeginDraw virtual contract");
        Require(Calls(tick, GameName, "Update").Length == 2 &&
            Calls(tick, GameName, "BeginDraw").Length == 1 &&
            Calls(tick, GameName, "Draw").Length == 1 &&
            Calls(tick, GameName, "EndDraw").Length == 1 &&
            Calls(tick, GameName, "get_IsFixedTimeStep").Length == 2,
            "unsupported FNA fixed-step/draw scheduler");
        var sleep = Calls(tick, "System.Threading.Thread", "Sleep");
        var spin = Calls(tick, "System.Threading.Thread", "SpinWait");
        Require(sleep.Length == 1 && spin.Length == 1 &&
            ((MethodReference)sleep[0].Operand).Parameters.Single().ParameterType.FullName == "System.Int32" &&
            ((MethodReference)spin[0].Operand).Parameters.Single().ParameterType.FullName == "System.Int32",
            "unsupported FNA wait loops");
        var tickInstructions = tick.Body.Instructions;
        Require(tickInstructions.IndexOf(Calls(tick, GameName, "BeginDraw")[0]) >
            tickInstructions.IndexOf(Calls(tick, GameName, "Update")[1]) &&
            tickInstructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "suppressDraw"),
            "FNA draw gate no longer follows all updates/SuppressDraw");

        var mode = main.Fields.Single(f => f.Name == "FrameSkipMode" && f.IsStatic);
        var modeType = module.GetType("Terraria.Enums.FrameSkipMode");
        Require(modeType != null && modeType.Fields.Any(f => f.Name == "On" && f.HasConstant && Convert.ToInt32(f.Constant) == 1),
            "unsupported FrameSkipMode.On value");
        var modeReads = doUpdate.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld &&
            i.Operand is FieldReference f && f.FullName == mode.FullName).ToArray();
        var fixedCalls = Calls(doUpdate, GameName, "set_IsFixedTimeStep");
        bool vanilla = module.Assembly.Name.Name == "Terraria";
        Require(modeReads.Length == (vanilla ? 7 : 5) && fixedCalls.Length == (vanilla ? 2 : 4) &&
            Calls(doUpdate, GameName, "SuppressDraw").Length == (vanilla ? 2 : 1) &&
            doUpdate.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "UpdateTimeAccumulator"),
            "unsupported Terraria Off/Subtle/fixed-step scheduler");
        Require(Calls(update, "Terraria.Main", "DoUpdate").Length == 1,
            "unsupported Main.Update dispatch");

        // Locate the exact world-only assignment, not similarly named menu/UI zooms.
        var zoom = doDraw.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld &&
            i.Operand is FieldReference f && f.DeclaringType.FullName == main.FullName && f.Name == "GameZoomTarget").ToArray();
        Require(zoom.Length == 1, "world GameZoomTarget assignment is not unique");
        var zoomRead = zoom[0];
        var clamp = zoomRead.Next?.Next?.Next;
        Require(zoomRead.Previous?.Operand is FieldReference forced && forced.Name == "ForcedMinimumZoom" &&
            zoomRead.Previous.Previous?.Operand is FieldReference matrix && matrix.Name == "GameViewMatrix" &&
            zoomRead.Next?.OpCode == OpCodes.Ldc_R4 && (float)zoomRead.Next.Operand == 1f &&
            zoomRead.Next.Next?.OpCode == OpCodes.Ldc_R4 && (float)zoomRead.Next.Next.Operand == 2f &&
            clamp != null && IsCall(clamp, "Microsoft.Xna.Framework.MathHelper", "Clamp") &&
            clamp.Next?.OpCode == OpCodes.Mul && clamp.Next.Next?.OpCode == OpCodes.Newobj &&
            clamp.Next.Next.Next?.Operand is MethodReference setter && setter.Name == "set_Zoom" &&
            setter.DeclaringType.FullName == "Terraria.Graphics.SpriteViewMatrix",
            "unsupported world zoom transform shape");
        var menu = main.Fields.Single(f => f.Name == "gameMenu" && f.IsStatic && f.FieldType.MetadataType == MetadataType.Boolean);
        var forcedMinimum = main.Fields.Single(f => f.Name == "ForcedMinimumZoom" && f.IsStatic && f.FieldType.MetadataType == MetadataType.Single);

        var runtime = InjectRuntime(module, main, typeof(PerformanceRuntimeTemplate));
        var sleepOnly = new FieldDefinition("_NXPerfSleepOnly", FieldAttributes.Public | FieldAttributes.Static, fna.TypeSystem.Boolean);
        game.Fields.Add(sleepOnly);
        var wait = new MethodDefinition("_NXPerfWait", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, fna.TypeSystem.Void);
        wait.Parameters.Add(new ParameterDefinition("iterations", ParameterAttributes.None, fna.TypeSystem.Int32));
        game.Methods.Add(wait);
        var wi = wait.Body.GetILProcessor();
        var originalWait = Instruction.Create(OpCodes.Ldarg_0);
        wi.Append(Instruction.Create(OpCodes.Ldsfld, sleepOnly));
        wi.Append(Instruction.Create(OpCodes.Brfalse, originalWait));
        wi.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        wi.Append(Instruction.Create(OpCodes.Call, (MethodReference)sleep[0].Operand));
        wi.Append(Instruction.Create(OpCodes.Ret));
        wi.Append(originalWait);
        wi.Append(Instruction.Create(OpCodes.Call, (MethodReference)spin[0].Operand));
        wi.Append(Instruction.Create(OpCodes.Ret));
        spin[0].Operand = wait;

        var setPacing = AddPacingSwitch(main, game, setFixed, setTarget, sleepOnly, runtime["_NXPerfResetDrawGate"]);
        MethodDefinition ExtraCall(string name, bool hasMode = false)
        {
            var method = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.Static,
                module.TypeSystem.Void) { ImplAttributes = MethodImplAttributes.InternalCall };
            if (hasMode) method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            main.Methods.Add(method);
            return method;
        }
        var extraMode = ExtraCall("_NXPerfExtraMode", hasMode: true);
        var extraPresent = ExtraCall("_NXPerfPresentExtra");
        var save = Method(main, "SaveSettings", "System.Boolean");
        Require(save.IsStatic, "expected static Main.SaveSettings");
        var cycle = new MethodDefinition("_NXPerfCycleRenderRateOption", MethodAttributes.Assembly | MethodAttributes.HideBySig, module.TypeSystem.Void);
        main.Methods.Add(cycle);
        var cycleIl = cycle.Body.GetILProcessor();
        // Only snapshot/restore FNA's scheduler when crossing the cap boundary.
        // Switching between two capped modes must not overwrite the snapshot.
        var capped = new VariableDefinition(module.TypeSystem.Boolean);
        cycle.Body.Variables.Add(capped);
        cycleIl.Emit(OpCodes.Call, runtime["_NXPerfCapped"]);
        cycleIl.Emit(OpCodes.Call, runtime["_NXPerfCycleRenderRate"]);
        cycleIl.Emit(OpCodes.Stloc, capped);
        var unchanged = Instruction.Create(OpCodes.Nop);
        cycleIl.Emit(OpCodes.Ldloc, capped);
        cycleIl.Emit(OpCodes.Beq, unchanged);
        cycleIl.Emit(OpCodes.Ldarg_0);
        cycleIl.Emit(OpCodes.Ldloc, capped);
        cycleIl.Emit(OpCodes.Call, setPacing);
        cycleIl.Append(unchanged);
        cycleIl.Emit(OpCodes.Ldc_I4_0);
        cycleIl.Emit(OpCodes.Call, extraMode);
        cycleIl.Append(Instruction.Create(OpCodes.Call, save));
        cycleIl.Append(Instruction.Create(OpCodes.Pop));
        cycleIl.Append(Instruction.Create(OpCodes.Ret));
        PatchRenderRatePreferences(module, main, runtime, save);
        PatchRenderRateMenu(module, runtime["_NXPerfRenderRateLabel"], cycle);
        PatchTitleRenderRateMenu(main, runtime["_NXPerfRenderRateLabel"], cycle);

        // Initialize only after Main.Initialize returns: configuration/graphics/services are
        // ready, and the settings cannot be overwritten by ClientInitialize's saved config.
        var configure = new MethodDefinition("_NXPerfConfigure", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        main.Methods.Add(configure);
        var ci = configure.Body.GetILProcessor();
        var configured = Instruction.Create(OpCodes.Ret);
        ci.Append(Instruction.Create(OpCodes.Call, runtime["_NXPerfInitialize"]));
        var cache = helper.GetType("NxPerformance.TileChunkCache") ?? throw new InvalidDataException("NxPerformance.TileChunkCache missing");
        var configureCache = Method(cache, "Configure", "System.Void", "System.Boolean", "System.Boolean");
        ci.Append(Instruction.Create(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "_NXPerfTileCache")));
        ci.Append(Instruction.Create(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "_NXPerfParallelLighting")));
        ci.Append(Instruction.Create(OpCodes.Call, module.ImportReference(configureCache)));
        if (!vanilla)
        {
            if (tileWalkProfile)
            {
                var profile = PatchTileWalkProfile(module, fna);
                ci.Append(Instruction.Create(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "_NXPerfTileWalkProfile")));
                ci.Append(Instruction.Create(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "_NXPerfTraversalStart")));
                ci.Append(Instruction.Create(OpCodes.Call, profile));
            }

            var texture = PatchTextureAllocationDiagnostics(module, fna);
            var textureEnabled = main.Fields.Single(f => f.Name == "_NXPerfTextureAllocations");
            ci.Append(Instruction.Create(OpCodes.Ldsfld, textureEnabled));
            ci.Append(Instruction.Create(OpCodes.Ldsfld, main.Fields.Single(f => f.Name == "_NXPerfTraversalStart")));
            ci.Append(Instruction.Create(OpCodes.Call, texture.Configure));

            var updateIl = update.Body.GetILProcessor();
            var firstUpdate = update.Body.Instructions[0];
            updateIl.InsertBefore(firstUpdate, Instruction.Create(OpCodes.Ldsfld, textureEnabled));
            updateIl.InsertBefore(firstUpdate, Instruction.Create(OpCodes.Brfalse, firstUpdate));
            updateIl.InsertBefore(firstUpdate, Instruction.Create(OpCodes.Call, texture.Flush));
        }
        ci.Append(Instruction.Create(OpCodes.Call, runtime["_NXPerfCapped"]));
        ci.Append(Instruction.Create(OpCodes.Brfalse, configured));
        ci.Append(Instruction.Create(OpCodes.Ldarg_0));
        ci.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        ci.Append(Instruction.Create(OpCodes.Call, setPacing));
        ci.Append(configured);
        foreach (var ret in initialize.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
        {
            // Rewrite ret itself so all branches targeting it also run configuration.
            ret.OpCode = OpCodes.Ldarg_0;
            var il = initialize.Body.GetILProcessor();
            var call = Instruction.Create(OpCodes.Call, configure);
            il.InsertAfter(ret, call);
            il.InsertAfter(call, Instruction.Create(OpCodes.Ret));
        }
        update.Body.GetILProcessor().InsertBefore(update.Body.Instructions[0], Instruction.Create(OpCodes.Call, runtime["_NXPerfOnUpdate"]));
        foreach (var read in modeReads)
            doUpdate.Body.GetILProcessor().InsertAfter(read, Instruction.Create(OpCodes.Call, runtime["_NXPerfFrameSkip"]));
        foreach (var call in fixedCalls)
        {
            // Some stock branches target the setter itself; all must pass the override.
            var fixedStepSetter = Instruction.Create(call.OpCode, (MethodReference)call.Operand);
            call.OpCode = OpCodes.Call;
            call.Operand = runtime["_NXPerfFixedStep"];
            doUpdate.Body.GetILProcessor().InsertAfter(call, fixedStepSetter);
        }
        var drawIl = doDraw.Body.GetILProcessor();
        var loadMenu = Instruction.Create(OpCodes.Ldsfld, menu);
        var loadForced = Instruction.Create(OpCodes.Ldsfld, forcedMinimum);
        drawIl.InsertAfter(clamp!, loadMenu);
        drawIl.InsertAfter(loadMenu, loadForced);
        drawIl.InsertAfter(loadForced, Instruction.Create(OpCodes.Call, runtime["_NXPerfWorldZoom"]));

        // FNA only calls Draw AND EndDraw if BeginDraw returns true. Returning from
        // Main.Draw itself would still present an undefined/old backbuffer every tick.
        var drawGate = new MethodDefinition("BeginDraw", MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        main.Methods.Add(drawGate);
        var gi = drawGate.Body.GetILProcessor();
        var noDraw = Instruction.Create(OpCodes.Ldc_I4_0);
        // Stock settings consume one-tick input edges during drawing. Don't
        // suppress those draws or replay the previously drawn settings screen.
        var optionsOpen = main.Fields.Single(f => f.Name == "ingameOptionsWindow" && f.IsStatic &&
            f.FieldType.MetadataType == MetadataType.Boolean);
        var menuMode = main.Fields.Single(f => f.Name == "menuMode" && f.IsStatic &&
            f.FieldType.MetadataType == MetadataType.Int32);
        var titleVideo = Instruction.Create(OpCodes.Ldsfld, menuMode);
        var cappedGate = Instruction.Create(OpCodes.Call, runtime["_NXPerfShouldDraw"]);
        var fullDraw = Instruction.Create(OpCodes.Ldarg_0);
        gi.Emit(OpCodes.Ldsfld, optionsOpen);
        gi.Emit(OpCodes.Brtrue, fullDraw);
        gi.Emit(OpCodes.Ldsfld, menu);
        gi.Emit(OpCodes.Brfalse, cappedGate);
        gi.Append(titleVideo);
        gi.Emit(OpCodes.Ldc_I4, TitleVideoMenuMode);
        gi.Emit(OpCodes.Beq, fullDraw);
        gi.Append(cappedGate);
        var skipped = Instruction.Create(OpCodes.Ldsfld, menu);
        gi.Append(Instruction.Create(OpCodes.Brfalse, skipped));
        gi.Append(fullDraw);
        gi.Append(Instruction.Create(OpCodes.Call, module.ImportReference(beginDraw)));
        gi.Append(Instruction.Create(OpCodes.Brfalse, noDraw));
        gi.Append(Instruction.Create(OpCodes.Call, runtime["_NXPerfDidBeginDraw"]));
        gi.Emit(OpCodes.Call, runtime["_NXPerfWantsExtra"]);
        gi.Emit(OpCodes.Ldsfld, menu);
        gi.Emit(OpCodes.Ldc_I4_0);
        gi.Emit(OpCodes.Ceq);
        gi.Emit(OpCodes.And);
        gi.Emit(OpCodes.Ldsfld, optionsOpen);
        gi.Emit(OpCodes.Ldc_I4_0);
        gi.Emit(OpCodes.Ceq);
        gi.Emit(OpCodes.And);
        gi.Emit(OpCodes.Call, extraMode);
        gi.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        gi.Append(Instruction.Create(OpCodes.Ret));
        gi.Append(skipped);
        gi.Emit(OpCodes.Brtrue, noDraw);
        gi.Emit(OpCodes.Call, runtime["_NXPerfExtraSlot"]);
        gi.Emit(OpCodes.Brfalse, noDraw);
        gi.Emit(OpCodes.Call, extraPresent);
        gi.Append(noDraw);
        gi.Append(Instruction.Create(OpCodes.Ret));
        foreach (var method in new[] { initialize, update, doUpdate, doDraw }) WidenBranches(method);
        PatchTraversalDiagnostics(module, main, runtime);
        Console.WriteLine("FIX performance settings: world-only zoom floor; live Video Render Rate opt-in / fixed 60 Hz simulation; bounded startup config; FNA sleep-only opt-in");
    }

    static MethodDefinition AddPacingSwitch(TypeDefinition main, TypeDefinition game, MethodDefinition setFixed,
        MethodDefinition setTarget, FieldDefinition sleepOnly, MethodDefinition resetGate)
    {
        var module = main.Module;
        var timeSpan = module.ImportReference(setTarget.Parameters[0].ParameterType);
        var getFixed = module.ImportReference(Method(game, "get_IsFixedTimeStep", "System.Boolean"));
        var getTarget = module.ImportReference(Method(game, "get_TargetElapsedTime", "System.TimeSpan"));
        var fromTicks = new MethodReference("FromTicks", timeSpan, timeSpan);
        fromTicks.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int64));
        var fixedSetter = module.ImportReference(setFixed);
        var targetSetter = module.ImportReference(setTarget);
        var sleepFlag = module.ImportReference(sleepOnly);

        var previousFixed = new FieldDefinition("_NXPerfPreviousFixedStep", FieldAttributes.Private, module.TypeSystem.Boolean);
        var previousTarget = new FieldDefinition("_NXPerfPreviousTargetElapsedTime", FieldAttributes.Private, timeSpan);
        var previousSleep = new FieldDefinition("_NXPerfPreviousSleepOnly", FieldAttributes.Private, module.TypeSystem.Boolean);
        main.Fields.Add(previousFixed);
        main.Fields.Add(previousTarget);
        main.Fields.Add(previousSleep);

        var method = new MethodDefinition("_NXPerfSetPacing", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        method.Parameters.Add(new ParameterDefinition("enabled", ParameterAttributes.None, module.TypeSystem.Boolean));
        main.Methods.Add(method);
        var il = method.Body.GetILProcessor();
        var restore = Instruction.Create(OpCodes.Ldarg_0);
        foreach (var instruction in new[] {
            Instruction.Create(OpCodes.Call, resetGate),
            Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Brfalse, restore),

            // Snapshot the actual FNA state on entry, not a reconstruction from Frame Skip.
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, getFixed), Instruction.Create(OpCodes.Stfld, previousFixed),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, getTarget), Instruction.Create(OpCodes.Stfld, previousTarget),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldsfld, sleepFlag),
            Instruction.Create(OpCodes.Stfld, previousSleep),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I8, 166667L),
            Instruction.Create(OpCodes.Call, fromTicks), Instruction.Create(OpCodes.Call, targetSetter),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Call, fixedSetter),
            Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Stsfld, sleepFlag), Instruction.Create(OpCodes.Ret),

            restore, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, previousTarget),
            Instruction.Create(OpCodes.Call, targetSetter),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, previousFixed), Instruction.Create(OpCodes.Call, fixedSetter),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, previousSleep),
            Instruction.Create(OpCodes.Stsfld, sleepFlag), Instruction.Create(OpCodes.Ret),
        }) il.Append(instruction);
        return method;
    }

    static Dictionary<string, MethodDefinition> InjectRuntime(ModuleDefinition module, TypeDefinition target, Type templateType)
    {
        using var source = AssemblyDefinition.ReadAssembly(typeof(PerformanceRuntimeTemplate).Assembly.Location);
        var template = source.MainModule.Types.Single(t => t.Name == templateType.Name);
        var mapper = new RuntimeMapper(module, template, target);
        foreach (var field in template.Fields.Where(f => !f.IsLiteral))
        {
            var copy = new FieldDefinition(field.Name, field.Attributes, mapper.Type(field.FieldType));
            foreach (var attribute in field.CustomAttributes)
            {
                Require(attribute.AttributeType.FullName == "System.ThreadStaticAttribute", "unsupported runtime field attribute");
                copy.CustomAttributes.Add(new CustomAttribute((MethodReference)mapper.Member(attribute.Constructor)));
            }
            target.Fields.Add(copy);
        }
        var methods = new Dictionary<string, MethodDefinition>();
        foreach (var method in template.Methods)
        {
            Require(method.Name.StartsWith(Prefix, StringComparison.Ordinal) && method.IsStatic && !method.HasGenericParameters,
                "runtime template must contain only named static methods, no type initializer");
            var copy = new MethodDefinition(method.Name, method.Attributes, mapper.Type(method.ReturnType));
            foreach (var parameter in method.Parameters)
                copy.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, mapper.Type(parameter.ParameterType)));
            target.Methods.Add(copy);
            methods.Add(copy.Name, copy);
        }
        foreach (var method in template.Methods)
        {
            var copy = methods[method.Name];
            copy.Body = new MethodBody(copy) { InitLocals = method.Body.InitLocals, MaxStackSize = method.Body.MaxStackSize };
            foreach (var local in method.Body.Variables) copy.Body.Variables.Add(new VariableDefinition(mapper.Type(local.VariableType)));
            var instructions = method.Body.Instructions.ToDictionary(i => i, i => Instruction.Create(OpCodes.Nop));
            foreach (var instruction in method.Body.Instructions)
            {
                var c = instructions[instruction];
                c.OpCode = instruction.OpCode;
                c.Operand = instruction.Operand switch
                {
                    null => null,
                    Instruction branch => instructions[branch],
                    Instruction[] branches => branches.Select(b => instructions[b]).ToArray(),
                    VariableDefinition local => copy.Body.Variables[local.Index],
                    ParameterDefinition parameter => copy.Parameters[parameter.Index],
                    var operand => mapper.Member(operand),
                };
                copy.Body.Instructions.Add(c);
            }
            foreach (var handler in method.Body.ExceptionHandlers)
                copy.Body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
                {
                    TryStart = instructions[handler.TryStart],
                    TryEnd = handler.TryEnd == null ? null : instructions[handler.TryEnd],
                    HandlerStart = instructions[handler.HandlerStart],
                    HandlerEnd = handler.HandlerEnd == null ? null : instructions[handler.HandlerEnd],
                    FilterStart = handler.FilterStart == null ? null : instructions[handler.FilterStart],
                    CatchType = handler.CatchType == null ? null : mapper.Type(handler.CatchType),
                });
        }
        return methods;
    }

    // Deliberately limited to this non-generic BCL-only template. In particular, never
    // ImportReference a host net9 method/type: vanilla still targets mscorlib, while
    // tModLoader's patch chain uses its own CoreLib/facades. Prefer existing target scopes.
    sealed class RuntimeMapper
    {
        readonly ModuleDefinition module;
        readonly TypeDefinition source;
        readonly TypeDefinition target;
        readonly Dictionary<string, TypeReference> existing;
        public RuntimeMapper(ModuleDefinition module, TypeDefinition source, TypeDefinition target)
        {
            this.module = module; this.source = source; this.target = target;
            existing = module.GetTypeReferences().GroupBy(t => t.FullName).ToDictionary(g => g.Key, g => g.First());
        }
        public TypeReference Type(TypeReference type)
        {
            if (type.FullName == source.FullName) return target;
            if (type is ArrayType array) return new ArrayType(Type(array.ElementType));
            if (type is ByReferenceType reference) return new ByReferenceType(Type(reference.ElementType));
            Require(type is not TypeSpecification && !type.HasGenericParameters && type.DeclaringType == null,
                "unsupported runtime template type " + type.FullName);
            var primitive = type.MetadataType switch
            {
                MetadataType.Void => module.TypeSystem.Void, MetadataType.Boolean => module.TypeSystem.Boolean,
                MetadataType.Char => module.TypeSystem.Char, MetadataType.Int32 => module.TypeSystem.Int32,
                MetadataType.UInt32 => module.TypeSystem.UInt32, MetadataType.Int64 => module.TypeSystem.Int64,
                MetadataType.Single => module.TypeSystem.Single, MetadataType.String => module.TypeSystem.String,
                MetadataType.Object => module.TypeSystem.Object, _ => null,
            };
            if (primitive != null) return primitive;
            if (existing.TryGetValue(type.FullName, out var known)) return known;
            Require(type.Namespace.StartsWith("System", StringComparison.Ordinal), "non-BCL runtime dependency " + type.FullName);
            return new TypeReference(type.Namespace, type.Name, module, module.TypeSystem.CoreLibrary, type.IsValueType);
        }
        public object Member(object operand)
        {
            if (operand is TypeReference type) return Type(type);
            if (operand is FieldReference field)
            {
                if (field.DeclaringType.FullName == source.FullName) return target.Fields.Single(f => f.Name == field.Name);
                return new FieldReference(field.Name, Type(field.FieldType), Type(field.DeclaringType));
            }
            if (operand is MethodReference method)
            {
                if (method.DeclaringType.FullName == source.FullName) return target.Methods.Single(m => m.Name == method.Name);
                Require(method is not GenericInstanceMethod && !method.HasGenericParameters, "generic runtime template method " + method.FullName);
                var copy = new MethodReference(method.Name, Type(method.ReturnType), Type(method.DeclaringType))
                { HasThis = method.HasThis, ExplicitThis = method.ExplicitThis, CallingConvention = method.CallingConvention };
                foreach (var parameter in method.Parameters) copy.Parameters.Add(new ParameterDefinition(Type(parameter.ParameterType)));
                return copy;
            }
            return operand;
        }
    }

    static MethodDefinition Method(TypeDefinition type, string name, string result, params string[] parameters) =>
        type.Methods.Single(m => m.Name == name && m.ReturnType.FullName == result &&
            m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters) && m.HasBody);
    static Instruction[] Calls(MethodDefinition method, string type, string name) =>
        method.Body.Instructions.Where(i => IsCall(i, type, name)).ToArray();
    static bool IsCall(Instruction instruction, string type, string name) =>
        (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
        instruction.Operand is MethodReference method && method.DeclaringType.FullName == type && method.Name == name;
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException("ViewAndPacingPatch: " + message);
    }
    static void WidenBranches(MethodDefinition method)
    {
        foreach (var instruction in method.Body.Instructions)
        {
            if (instruction.OpCode.OperandType != OperandType.ShortInlineBrTarget) continue;
            instruction.OpCode = instruction.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge, Code.Bgt_S => OpCodes.Bgt,
                Code.Ble_S => OpCodes.Ble, Code.Blt_S => OpCodes.Blt, Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Bge_Un_S => OpCodes.Bge_Un, Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un, Code.Leave_S => OpCodes.Leave,
                _ => throw new InvalidDataException("unsupported branch " + instruction.OpCode),
            };
        }
    }
}
