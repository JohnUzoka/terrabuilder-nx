// Exact-package tuning for mod assemblies. prepare_modset.py runs it once per mod/library
// assembly before the first hook scan, so lowering, hook identities and AOT all see the final
// bytes and MVID.
//
// 1. Debug-built mods. Roslyn's Debug configuration emits [assembly: Debuggable(...)] with
//    DisableOptimizations set (Fargo's Souls, Fargowiltas and Luminance ship that way: modes
//    0x107). Mono reads the flag and compiles every method of the assembly with inlining
//    disabled, AOT included, so each property getter, Vector2 operator and extension helper
//    stays a call through the PLT. Clearing the bit changes nothing else: the IL is untouched
//    and Mono's inliner keeps its own rules (no EH clauses, NoInlining, StackCrawlMark methods,
//    class-init checks).
// 2. Fargo's Souls "music mod not found" banner. NoMusicNotification.Update counts down only
//    while timeLeft <= 30 or > 200, so the banner holds at 200 until it is clicked, and drawing it
//    costs about 2% of the game thread for as long as it stays. Comparing against -1 instead of
//    200 restores the 5-second countdown of the example notification it was copied from; the
//    fade-in, fade-out and click-to-dismiss paths are unchanged.
// 3. Luminance screen modifier registration. The Switch LLVM AOT CoreLib can lose the
//    generic context while initializing Comparer<byte>.Default for OrderBy. Insert each
//    modifier after the existing entries at its layer, preserving the stable draw order.
//
// Usage: ModTuning <in.dll> <out.dll> [--ref-dir <dir>]... The reference directories resolve
// types the writer needs (enum-typed parameter defaults, e.g. FNA's). An assembly that needs no
// change is copied byte for byte; a changed one gets a content-derived MVID, like NxFix's output.
using Mono.Cecil;
using Mono.Cecil.Cil;

const string Usage = "usage: ModTuning <in.dll> <out.dll> [--ref-dir <dir>]...";
if (args.Length < 2 || args.Length % 2 != 0)
{
    Console.Error.WriteLine(Usage);
    return 2;
}
string input = args[0], output = args[1];
if (Path.GetFullPath(input) == Path.GetFullPath(output))
{
    Console.Error.WriteLine("ModTuning: output must differ from input");
    return 2;
}
var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(input)));
for (int a = 2; a < args.Length; a += 2)
{
    if (args[a] != "--ref-dir" || !Directory.Exists(args[a + 1]))
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }
    resolver.AddSearchDirectory(args[a + 1]);
}

var asm = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { AssemblyResolver = resolver });
var module = asm.MainModule;
string name = asm.Name.Name;
bool changed = false;

const int DisableOptimizations = 0x100; // DebuggableAttribute.DebuggingModes.DisableOptimizations
var attributes = asm.CustomAttributes;
for (int i = 0; i < attributes.Count; i++)
{
    var attribute = attributes[i];
    if (attribute.AttributeType.FullName != "System.Diagnostics.DebuggableAttribute")
        continue;
    // Edit the blob directly: decoding the DebuggingModes argument would need the enum resolved
    // through the reference assemblies. Blob: prolog 01 00, fixed arguments, 00 00 named count.
    var blob = attribute.GetBlob();
    var parameters = attribute.Constructor.Parameters;
    bool modesForm = parameters.Count == 1 && blob.Length == 8;
    bool boolsForm = parameters.Count == 2 && blob.Length == 6
        && parameters.All(p => p.ParameterType.MetadataType == MetadataType.Boolean);
    if (blob[0] != 1 || blob[1] != 0 || !(modesForm || boolsForm))
        throw new InvalidOperationException($"{name}: unexpected DebuggableAttribute {attribute.Constructor} blob {Convert.ToHexString(blob)}");
    var updated = (byte[])blob.Clone();
    if (modesForm)
    {
        int modes = BitConverter.ToInt32(blob, 2);
        if ((modes & DisableOptimizations) == 0)
            continue;
        BitConverter.GetBytes(modes & ~DisableOptimizations).CopyTo(updated, 2);
        Console.WriteLine($"FIX {name}: DebuggableAttribute modes 0x{modes:x} -> 0x{modes & ~DisableOptimizations:x}; Mono inlines this assembly again");
    }
    else
    {
        if (blob[3] == 0)
            continue;
        updated[3] = 0;
        Console.WriteLine($"FIX {name}: DebuggableAttribute isJITOptimizerDisabled cleared; Mono inlines this assembly again");
    }
    attributes[i] = new CustomAttribute(attribute.Constructor, updated);
    changed = true;
}

if (name == "FargowiltasSouls")
{
    // 3. NPCID.Sets indexing guard (2.0 content-finalization failure on Switch).
    //    EModeDD2GlobalNPC.AppliesToEntity indexes Terraria.ID.NPCID/Sets::
    //    BelongsToInvasionOldOnesArmy[npc.type] and its own IsExcludedOOANPC[npc.type] raw; a Souls
    //    npc.type reached past one of those arrays (IndexOutOfRangeException -> Souls disabled at
    //    Configuring Content). tML sizes both from SetFactory._size, captured as NPCLoader.NPCCount
    //    in NPCID.Sets..cctor and re-captured by NPCLoader.ResizeArrays, which re-runs that cctor
    //    through LoaderUtils.ResetStaticMembers' reflection Invoker surgery. Whether the re-run
    //    takes effect under the Switch full-AOT build is not visible statically, so each raw site
    //    becomes NxSafeBool(arr, index, tag): an in-range read is unchanged, an out-of-range or
    //    null read returns false, and the first such read logs the tag, the array length, the
    //    failing npc.type, NPCLoader.NPCCount and NPCID.Count to the tModLoader log (INFO), which
    //    says exactly which array stayed short and how short.
    var target = module.GetType("FargowiltasSouls.Content.NPCs.EternityModeNPCs.VanillaEnemies.OOA.EModeDD2GlobalNPC");
    if (target is null)
    {
        Console.WriteLine("SKIP FargowiltasSouls NPCID.Sets guard (EModeDD2GlobalNPC not in this build)");
    }
    else
    {
        var applies = target.Methods.Single(m => m.Name == "AppliesToEntity");
        var boolArray = module.ImportReference(typeof(bool[]));
        var int32 = module.ImportReference(typeof(int));
        var stringType = module.ImportReference(typeof(string));
        var concat = module.ImportReference(typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) }));
        var intToString = module.ImportReference(typeof(int).GetMethod("ToString", Type.EmptyTypes));
        var shortToString = module.ImportReference(typeof(short).GetMethod("ToString", Type.EmptyTypes));
        var tml = resolver.Resolve(module.AssemblyReferences.First(r => r.Name == "tModLoader"))
            ?? throw new InvalidOperationException("FargowiltasSouls: tModLoader.dll is not in the reference directories");
        var log4net = resolver.Resolve(module.AssemblyReferences.First(r => r.Name == "log4net"))
            ?? throw new InvalidOperationException("FargowiltasSouls: log4net.dll is not in the reference directories");
        var npcIdCount = module.ImportReference(tml.MainModule.GetType("Terraria.ID.NPCID").Fields.Single(f => f.Name == "Count"));
        var npcCount = module.ImportReference(tml.MainModule.GetType("Terraria.ModLoader.NPCLoader").Methods.Single(m => m.Name == "get_NPCCount"));
        var publicLogger = module.ImportReference(tml.MainModule.GetType("Terraria.ModLoader.Logging").Methods.Single(m => m.Name == "get_PublicLogger"));
        var logInfo = module.ImportReference(log4net.MainModule.GetType("log4net.ILog").Methods.Single(m => m.Name == "Info"
            && m.Parameters.Count == 1 && (m.Parameters[0].ParameterType.FullName == "System.String"
                || m.Parameters[0].ParameterType.MetadataType == MetadataType.Object)));

        var logged = new FieldDefinition("NxSetsLogged", FieldAttributes.Private | FieldAttributes.Static, module.TypeSystem.Boolean);
        target.Fields.Add(logged);

        // NxSafeBool(bool[] arr, int index, string tag): in-range reads arr[index]; a null or
        // out-of-range read logs tag, length, index, NPCCount, NPCID.Count once and returns false.
        var safe = new MethodDefinition("NxSafeBool", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
        safe.Parameters.Add(new ParameterDefinition("arr", ParameterAttributes.None, boolArray));
        safe.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, int32));
        safe.Parameters.Add(new ParameterDefinition("tag", ParameterAttributes.None, stringType));
        var il = safe.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldarg_0));
        var report = il.Create(OpCodes.Ldsfld, logged);             // entry with an empty evaluation stack
        il.Append(il.Create(OpCodes.Brfalse, report));              // arr == null -> report
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldlen));
        il.Append(il.Create(OpCodes.Conv_I4));
        il.Append(il.Create(OpCodes.Bge_Un, report));               // (uint)index >= arr.Length -> report
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Ldelem_U1));
        il.Append(il.Create(OpCodes.Ret));
        // report once, then false (a plain false for every later read)
        il.Append(report);                                        // report is itself `ldsfld logged`
        var asFalse = il.Create(OpCodes.Ldc_I4_0);
        il.Append(il.Create(OpCodes.Brtrue, asFalse));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Stsfld, logged));
        void AppendIntAsText()
        {
            il.Append(il.Create(OpCodes.Box, int32));
            il.Append(il.Create(OpCodes.Callvirt, intToString));
        }
        var message = new VariableDefinition(stringType);
        safe.Body.Variables.Add(message);
        // msg = "…at " + tag; then msg += label + value for each of length, index, NPCCount, NPCID.Count
        il.Append(il.Create(OpCodes.Ldstr, "Fargo's Souls NPCID.Sets read out of range at "));
        il.Append(il.Create(OpCodes.Ldarg_2));
        il.Append(il.Create(OpCodes.Call, concat));
        il.Append(il.Create(OpCodes.Stloc, message));
        void Piece(string label, Action value)
        {
            // message = message + (label + value): two Concat calls, one stack slot left.
            // (One Concat here leaves the old message under the new one: four pieces leaked
            // four values onto the stack and Mono rejected the whole method,
            // "Invalid IL code … IL_00e0: ret", AOT skipped it and the interpreter fallback
            // asserted interp.c:623 ioffset >= 0 on Switch.)
            il.Append(il.Create(OpCodes.Ldloc, message));
            il.Append(il.Create(OpCodes.Ldstr, label));
            value();
            il.Append(il.Create(OpCodes.Call, concat));
            il.Append(il.Create(OpCodes.Call, concat));
            il.Append(il.Create(OpCodes.Stloc, message));
        }
        Piece(": array length ", () =>
        {
            var lengthAsMinusOne = il.Create(OpCodes.Ldc_I4_M1);
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Brfalse, lengthAsMinusOne));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldlen));
            il.Append(il.Create(OpCodes.Conv_I4));
            AppendIntAsText();
            var lengthReady = il.Create(OpCodes.Nop);               // join: int (or -1) on the stack
            il.Append(il.Create(OpCodes.Br, lengthReady));
            il.Append(lengthAsMinusOne);
            AppendIntAsText();
            il.Append(lengthReady);
        });
        Piece(" npc.type ", () => { il.Append(il.Create(OpCodes.Ldarg_1)); AppendIntAsText(); });
        Piece(" NPCCount ", () => { il.Append(il.Create(OpCodes.Call, npcCount)); AppendIntAsText(); });
        Piece(" NPCID.Count ", () =>
        {
            il.Append(il.Create(OpCodes.Ldsfld, npcIdCount));
            il.Append(il.Create(OpCodes.Box, module.ImportReference(typeof(short))));
            il.Append(il.Create(OpCodes.Callvirt, shortToString));
        });
        // ILog::Info(object) takes [this=logger][message]: push the logger FIRST, then build the
        // string. (Building first left the String as `this` and Mono aborted the guest at the first
        // diagnostic: "System.String doesn't implement interface log4net.ILog".) A null logger
        // skips the call; both branches reach `asFalse` with an empty stack.
        var loggerLocal = new VariableDefinition(module.ImportReference(log4net.MainModule.GetType("log4net.ILog")));
        safe.Body.Variables.Add(loggerLocal);
        il.Append(il.Create(OpCodes.Call, publicLogger));
        il.Append(il.Create(OpCodes.Stloc, loggerLocal));
        il.Append(il.Create(OpCodes.Ldloc, loggerLocal));
        il.Append(il.Create(OpCodes.Brfalse, asFalse));
        il.Append(il.Create(OpCodes.Ldloc, loggerLocal));
        il.Append(il.Create(OpCodes.Ldloc, message));
        il.Append(il.Create(OpCodes.Ldstr, ": set arrays were not resized to mod content at this read; treating it as false"));
        il.Append(il.Create(OpCodes.Call, concat));
        il.Append(il.Create(OpCodes.Callvirt, logInfo));
        il.Append(asFalse);
        il.Append(il.Create(OpCodes.Ret));
        target.Methods.Add(safe);

        var safeRef = module.ImportReference(safe);
        int patched = 0;
        foreach (var fieldName in new[] { "BelongsToInvasionOldOnesArmy", "IsExcludedOOANPC" })
        {
            var load = applies.Body.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Ldsfld
                && ((FieldReference)i.Operand).Name == fieldName);
            if (load is null)
                throw new InvalidOperationException($"FargowiltasSouls: AppliesToEntity no longer reads {fieldName}");
            if (load.Next?.OpCode.Code != Code.Ldarg_1 || load.Next.Next?.Operand is not FieldReference { Name: "type" }
                || load.Next.Next.Next?.OpCode.Code != Code.Ldelem_U1)
                throw new InvalidOperationException($"FargowiltasSouls: unexpected {fieldName} index shape in {applies.FullName}");
            var repl = applies.Body.GetILProcessor();
            repl.Replace(load.Next.Next.Next, repl.Create(OpCodes.Call, safeRef));
            repl.InsertAfter(load.Next.Next, repl.Create(OpCodes.Ldstr, fieldName));
            patched++;
        }
        Console.WriteLine($"FIX FargowiltasSouls {target.Name}.AppliesToEntity: {patched} NPCID.Sets read(s) bounds-guarded; out-of-range reads false and log the short array once");
        changed = true;
    }
}

if (name == "FargowiltasSouls")
{
    // 1.7.3.x-only: the banner is gone in 2.0, where FargowiltasMusic is a required
    var notification = module.GetType("FargowiltasSouls.Content.UI.NoMusicNotification");
    if (notification is null)
    {
        Console.WriteLine("SKIP FargowiltasSouls NoMusicNotification banner fix (type not in this build)");
    }
    else
    {
        var update = notification.Methods.Single(m => m.Name == "Update" && !m.HasParameters && !m.IsStatic);
        var holds = update.Body.Instructions.Where(i => i.OpCode.Code == Code.Ldc_I4 && (int)i.Operand == 200
            && i.Previous is { OpCode.Code: Code.Ldfld, Operand: FieldReference { Name: "timeLeft" } field }
            && field.DeclaringType.FullName == notification.FullName
            && i.Next?.OpCode.Code == Code.Cgt).ToList();
        if (holds.Count != 1)
            throw new InvalidOperationException($"FargowiltasSouls: expected one `timeLeft > 200` hold in {update.FullName}, found {holds.Count}");
        holds[0].Operand = -1;
        Console.WriteLine("FIX FargowiltasSouls NoMusicNotification.Update: timer no longer holds at 200; the banner dismisses itself after 5 s");
        changed = true;
    }
}

if (name == "Luminance")
{
    FixLuminanceScreenModifierRegistration(module);
    changed = true;
}

if (!changed)
{
    File.Copy(input, output, overwrite: true);
    Console.WriteLine("UNCHANGED " + output);
    return 0;
}

var oldMvid = module.Mvid;
using (var image = new MemoryStream())
{
    asm.Write(image);
    module.Mvid = new Guid(System.Security.Cryptography.SHA256.HashData(image.ToArray()).AsSpan(0, 16));
}
Console.WriteLine($"MVID {oldMvid} -> {module.Mvid}");
asm.Write(output);
Console.WriteLine("WROTE " + output);
return 0;

static void FixLuminanceScreenModifierRegistration(ModuleDefinition module)
{
    const string target = "Luminance.Core.Graphics.ScreenModifierManager";
    var manager = module.GetType(target)
        ?? throw new InvalidOperationException(target + " not found");
    var register = manager.Methods.Single(m => m.Name == "RegisterScreenModifier" && m.IsStatic
        && m.ReturnType.MetadataType == MetadataType.Void && m.Parameters.Count == 2
        && m.Parameters[0].ParameterType.FullName == target + "/ScreenTargetModifierDelegate"
        && m.Parameters[1].ParameterType.MetadataType == MetadataType.Byte);
    var modifiers = manager.Fields.Single(f => f.Name == "screenModifiers" && f.IsStatic);
    var info = manager.NestedTypes.Single(t => t.Name == "ScreenModifierInfo");
    var getLayer = info.Methods.Single(m => m.Name == "get_Layer" && !m.IsStatic && !m.HasParameters
        && m.ReturnType.MetadataType == MetadataType.Byte);
    var body = register.Body;
    var calls = body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj)
        .Select(i => (MethodReference)i.Operand).ToArray();
    var dedServ = body.Instructions.Where(i => i.OpCode.Code == Code.Ldsfld).Select(i => (FieldReference)i.Operand)
        .Single(f => f.FullName == "System.Boolean Terraria.Main::dedServ");
    var constructor = calls.Single(m => m.Name == ".ctor" && m.DeclaringType.FullName == info.FullName
        && m.Parameters.Count == 2
        && m.Parameters[0].ParameterType.FullName == register.Parameters[0].ParameterType.FullName
        && m.Parameters[1].ParameterType.MetadataType == MetadataType.Byte);
    var add = calls.Single(m => m.Name == "Add" && m.DeclaringType.FullName == modifiers.FieldType.FullName);
    var count = calls.Single(m => m.Name == "get_Count" && m.DeclaringType.FullName == modifiers.FieldType.FullName);
    var selector = ((MethodReference)body.Instructions.Single(i => i.OpCode.Code == Code.Ldftn).Operand).Resolve();
    var closure = selector.DeclaringType;
    if (body.HasExceptionHandlers || closure.DeclaringType != manager || !closure.IsNestedPrivate
        || closure.Fields.Count != 2 || closure.Methods.Count != 3
        || selector.Body.Instructions.Count != 3 || selector.Body.Instructions[1].Operand != getLayer
        || !calls.OfType<GenericInstanceMethod>().Any(m => m.Name == "OrderBy"
            && m.DeclaringType.FullName == "System.Linq.Enumerable" && m.Parameters.Count == 2
            && m.GenericArguments.Count == 2 && m.GenericArguments[0].FullName == info.FullName
            && m.GenericArguments[1].MetadataType == MetadataType.Byte))
        throw new InvalidOperationException($"Unexpected stable byte-layer sort in {register.FullName}");

    // Both member signatures use the List<> generic parameter (!0), not ScreenModifierInfo.
    var indexType = module.TypeSystem.Int32;
    var itemType = add.Parameters[0].ParameterType;
    var getItem = new MethodReference("get_Item", itemType, add.DeclaringType) { HasThis = true };
    getItem.Parameters.Add(new ParameterDefinition(indexType));
    var insertItem = new MethodReference("Insert", module.TypeSystem.Void, add.DeclaringType) { HasThis = true };
    insertItem.Parameters.Add(new ParameterDefinition(indexType));
    insertItem.Parameters.Add(new ParameterDefinition(itemType));

    // if (Main.dedServ) return;
    // var list = screenModifiers;
    // int index = list.Count;
    // while (index != 0 && list[index - 1].Layer > layer) --index;
    // list.Insert(index, new ScreenModifierInfo(screenTargetModifierDelegate, layer));
    body.Instructions.Clear();
    body.Variables.Clear();
    body.Variables.Add(new VariableDefinition(modifiers.FieldType));
    body.Variables.Add(new VariableDefinition(indexType));
    var il = body.GetILProcessor();
    var ret = il.Create(OpCodes.Ret);
    var loop = il.Create(OpCodes.Ldloc_1);
    var insert = il.Create(OpCodes.Ldloc_0);
    il.Emit(OpCodes.Ldsfld, dedServ);
    il.Emit(OpCodes.Brtrue, ret);
    il.Emit(OpCodes.Ldsfld, modifiers);
    il.Emit(OpCodes.Stloc_0);
    il.Emit(OpCodes.Ldloc_0);
    il.Emit(OpCodes.Callvirt, count);
    il.Emit(OpCodes.Stloc_1);
    il.Append(loop);
    il.Emit(OpCodes.Brfalse, insert);
    il.Emit(OpCodes.Ldloc_0);
    il.Emit(OpCodes.Ldloc_1);
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Sub);
    il.Emit(OpCodes.Callvirt, getItem);
    il.Emit(OpCodes.Callvirt, getLayer);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Ble_Un, insert);
    il.Emit(OpCodes.Ldloc_1);
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Sub);
    il.Emit(OpCodes.Stloc_1);
    il.Emit(OpCodes.Br, loop);
    il.Append(insert);
    il.Emit(OpCodes.Ldloc_1);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldarg_1);
    il.Emit(OpCodes.Newobj, constructor);
    il.Emit(OpCodes.Callvirt, insertItem);
    il.Append(ret);
    manager.NestedTypes.Remove(closure);

    Console.WriteLine("FIX Luminance ScreenModifierManager.RegisterScreenModifier: stable byte-layer insertion without default comparer initialization");
}
