using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace IlLowering;

public class ModLoadContext : AssemblyLoadContext
{
    private readonly string[] _searchPaths;

    public ModLoadContext(string[] searchPaths) : base(isCollectible: true)
    {
        _searchPaths = searchPaths;
    }

    protected override Assembly Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name.StartsWith("MonoMod.") ||
            assemblyName.Name.StartsWith("Mono.Cecil") ||
            assemblyName.Name.StartsWith("System.") ||
            assemblyName.Name == "System" ||
            assemblyName.Name == "mscorlib" ||
            assemblyName.Name == "netstandard")
        {
            return null; // Delegate to default ALC
        }

        foreach (var dir in _searchPaths)
        {
            string candidate = Path.Combine(dir, assemblyName.Name + ".dll");
            if (File.Exists(candidate))
            {
                return LoadFromAssemblyPath(candidate);
            }
        }
        return null;
    }
}

public class SlotBindingRule
{
    public int SlotId { get; set; }
    public string SlotName { get; set; }
    public string Kind { get; set; } // "StaticMethod" | "StatelessClosure" | "DisplayClass"
    public string AssemblyName { get; set; }
    public string DeclaringType { get; set; }
    public string MethodName { get; set; }
    public string Signature { get; set; }
    public string DelegateTypeName { get; set; }
    // Kind DisplayClass: the closure's display class is re-materialized at runtime from the
    // build-time capture snapshot (constants and stateless delegates only).
    public string DisplayType { get; set; }                       // open type full name (with arity)
    public List<Type> DisplayGenericArgs { get; set; }            // closed instantiation args, null if non-generic
    public List<CaptureBinding> Captures { get; set; }
}

public class CaptureBinding
{
    public string FieldName { get; set; }
    public string Kind { get; set; } // "Constant" | "Null" | "StaticDelegate" | "StatelessClosure" | "NestedDisplay"
    // Constant: CLR value captured at build time; emitted as ldc/ldstr/ldnull + box.
    public object Value { get; set; }
    // Delegate bindings: closed delegate type for ldtoken, declaring type (open + args if generic).
    public Type DelegateType { get; set; }
    public string DeclaringType { get; set; }
    public string MethodName { get; set; }
    public List<Type> GenericArgs { get; set; }                   // MakeGenericType args for generic declaring type
    public List<CaptureBinding> Captures { get; set; }            // NestedDisplay
    public string DisplayType { get; set; }                       // NestedDisplay open type full name
    public List<Type> DisplayGenericArgs { get; set; }
}

public class LoweredEditSpec
{
    public string TargetAssembly { get; set; }
    public string TargetType { get; set; }
    public string TargetMethod { get; set; }
    public string TargetFullName { get; set; }
    // The scanner writes constructors as bare "ctor"; reflection's MethodBase.Name is ".ctor"
    // (or ".cctor"). The registry compares MethodBase.Name strings at runtime, so ldstr
    // operands must carry the metadata name or constructor hooks never match (Daybreak
    // InfoIcons UIWorldListItem::.ctor threw "Runtime ILHook … not lowered" despite lowering).
    public string ReflectionTargetName =>
        TargetFullName?.Contains("::.ctor(") == true ? ".ctor"
        : TargetFullName?.Contains("::.cctor(") == true ? ".cctor"
        : TargetMethod;
    // Declaring-type qualified method name: distinct targets may share a bare name (two different
    // types' .ctor), but each owns its own IsActive_/RegisteredCount_ selector fields.
    public string TargetFieldKey { get; set; }
    public string ManipulatorDeclaringType { get; set; }
    public string ManipulatorMethodName { get; set; }
    public string ManipulatorFullName { get; set; }
    public string ModName { get; set; }
    public string ModMvid { get; set; }
    public string Mechanism { get; set; }
    public List<SlotBindingRule> SlotRules { get; set; } = new();
}

public class Program
{
    public static int Main(string[] args)
    {
        Console.WriteLine("=================================================================");
        Console.WriteLine("  Generic Data-Driven Build-Time IL Hook Lowering Pass");
        Console.WriteLine("=================================================================");

        string inventoryPath = RequireArg(args, "--inventory");
        string tmlIn = RequireArg(args, "--tml-in");
        string hooksIn = RequireArg(args, "--hooks-in");
        string detourIn = RequireArg(args, "--detour-in");
        string outDir = RequireArg(args, "--out-dir");

        var modsDirs = new List<string>();
        foreach (var d in RequireArg(args, "--mods-dir").Split(new[] { ';', ':' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!modsDirs.Contains(d)) modsDirs.Add(d);
        }

        Directory.CreateDirectory(outDir);
        string tmlOut = Path.Combine(outDir, "tModLoader.dll");
        string hooksOut = Path.Combine(outDir, "TerrariaHooks.dll");
        string detourOut = Path.Combine(outDir, "MonoMod.RuntimeDetour.dll");

        Console.WriteLine($"Inventory: {inventoryPath}");
        Console.WriteLine($"Input tML: {tmlIn}");
        Console.WriteLine($"Input Hooks: {hooksIn}");
        Console.WriteLine($"Input Detour: {detourIn}");
        Console.WriteLine($"Output dir: {outDir}");

        // 1. Read inventory
        using var jsonDoc = JsonDocument.Parse(File.ReadAllText(inventoryPath));
        var root = jsonDoc.RootElement;
        var ilHooksEl = root.GetProperty("il_hooks");
        Console.WriteLine($"Loaded inventory: {ilHooksEl.GetArrayLength()} IL hook target entries.");

        // Map mod names to their DLL paths and MVIDs from inventory
        var modInfoMap = new Dictionary<string, (string DllPath, string Mvid)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("mods", out var modsArray))
        {
            foreach (var modEl in modsArray.EnumerateArray())
            {
                string name = modEl.GetProperty("name").GetString();
                string dll = modEl.GetProperty("dll").GetString();
                string mvid = modEl.GetProperty("mvid").GetString();
                modInfoMap[name] = (dll, mvid);
                // Every scanned mod/library assembly is a mod scope for slot lowering.
                ModAssemblyNames.Add(name);
                ModAssemblyNames.Add(Path.GetFileNameWithoutExtension(dll));
            }
        }
        if (ModAssemblyNames.Count == 0)
            throw new InvalidOperationException($"Inventory {inventoryPath} lists no mod assemblies.");

        // Build search directories for ALC and Cecil
        var searchPaths = new List<string>(modsDirs);
        void AddPath(string p) { if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !searchPaths.Contains(p)) searchPaths.Add(p); }
        AddPath(Path.GetDirectoryName(tmlIn));
        AddPath(Path.GetDirectoryName(hooksIn));
        AddPath(Path.GetDirectoryName(detourIn));
        // Reference folders (e.g. the tModLoader release), in the order given.
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--ref-dir") AddPath(args[i + 1]);
        }

        // 2. Setup ALC for mod loading
        var alc = new ModLoadContext(searchPaths.ToArray());

        // MonoMod's fast invokers for delegates with ref/out parameters (and other slow shapes) are
        // runtime-emitted MMIL dynamic methods with no DeclaringType; Cecil cannot import one and
        // EmitDelegate would throw NullReferenceException part-way through a manipulator. Force
        // MonoMod's own fallback path (reference cell + virtual delegate Invoke) for those delegate
        // types: identical semantics, and both of its emissions are importable and lowered below.
        try
        {
            var getInvoker = typeof(FastDelegateInvokers).GetMethod("GetDelegateInvoker");
            new MonoMod.RuntimeDetour.Hook(getInvoker,
                (Func<Func<Type, Nullable<ValueTuple<MethodInfo, Type>>>, Type, Nullable<ValueTuple<MethodInfo, Type>>>)
                ((orig, delegateType) =>
                {
                    var result = orig(delegateType);
                    if (result.HasValue && result.Value.Item1.DeclaringType == null) return null;
                    return result;
                }));
            Console.WriteLine("Installed GetDelegateInvoker shim (MMIL dynamic invokers -> MonoMod fallback path).");
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("Could not install the FastDelegateInvokers shim; manipulators with ref/out delegates would crash the lowering pass.", e);
        }

        // Setup Cecil resolver
        var resolver = new DefaultAssemblyResolver();
        foreach (var p in searchPaths)
        {
            if (Directory.Exists(p)) resolver.AddSearchDirectory(p);
        }

        var readerParams = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false };
        var tmlAsm = AssemblyDefinition.ReadAssembly(tmlIn, readerParams);
        var hooksAsm = AssemblyDefinition.ReadAssembly(hooksIn, readerParams);
        var detourAsm = AssemblyDefinition.ReadAssembly(detourIn, readerParams);

        // Pre-pass: Lower mod UnsafeAccessor methods (generate real bodies for zero-RVA extern methods)
        // Must run before loading mod assemblies into ALC so ALC loads the final modified mod DLL and MVID!
        LowerModUnsafeAccessors(modsDirs, tmlAsm, outDir);
        if (!modsDirs.Contains(outDir)) modsDirs.Insert(0, outDir);
        if (!searchPaths.Contains(outDir)) searchPaths.Insert(0, outDir);
        alc = new ModLoadContext(searchPaths.ToArray());
        resolver.AddSearchDirectory(outDir);
        // 3. Process each IL hook generically
        var loweredSpecs = new List<LoweredEditSpec>();
        int totalSlotCounter = 0;

        foreach (var hookEl in ilHooksEl.EnumerateArray())
        {
            var targetEl = hookEl.GetProperty("target");
            string targetAsmName = targetEl.GetProperty("assembly").GetString();
            string targetTypeName = targetEl.GetProperty("type").GetString();
            string targetMethodName = targetEl.GetProperty("method").GetString();
            string targetFullName = targetEl.GetProperty("full_name").GetString();
            bool targetIsStatic = targetEl.GetProperty("is_static").GetBoolean();

            string defaultManipFullName = hookEl.GetProperty("manipulator").GetString();
            string mechanism = hookEl.GetProperty("mechanism").GetString();

            // Stacked IL hooks: several mods may IL-hook ONE method with different manipulators
            // (Fargo set: UIWorldCreation::BuildPage hooked by FargoSeeds AND FargowiltasSouls,
            // ItemSlot::Draw by Daybreak AND FargowiltasSouls). Each add-registration is its own
            // edit applied to the same body in scan order (= dependency-first = the order
            // tModLoader's content load registers them), and each gets its own identity spec so
            // runtime Register() binds every mod to its own edit. Registrations carry the
            // manipulator per site; the entry-level manipulator is the fallback for older scans.
            var hookEdits = new List<(string Mod, string Manip)>();
            if (hookEl.TryGetProperty("registrations", out var regsEl))
            {
                foreach (var reg in regsEl.EnumerateArray())
                {
                    if (reg.TryGetProperty("op", out var opEl) && opEl.GetString() == "remove")
                        continue;
                    string regMod = reg.TryGetProperty("mod", out var mProp) ? mProp.GetString() : null;
                    string regManip = reg.TryGetProperty("manipulator", out var manipProp)
                        && manipProp.ValueKind == JsonValueKind.String ? manipProp.GetString() : defaultManipFullName;
                    if (regManip == null) continue;
                    if (!hookEdits.Any(e => e.Mod == regMod && e.Manip == regManip))
                        hookEdits.Add((regMod, regManip));
                }
            }
            if (hookEdits.Count == 0 && defaultManipFullName != null)
                hookEdits.Add((null, defaultManipFullName));
            if (hookEdits.Count == 0)
                throw new NotSupportedException($"IL hook entry on {targetFullName} has no resolvable manipulator. Fail closed.");

            Console.WriteLine($"\n[IL Hook Entry] Target: {targetFullName}, Manipulators: {string.Join(", ", hookEdits.Select(e => e.Manip))}");

            // Resolve target method in game assembly
            // The inventory writes nested types as Outer+Inner; Cecil names them Outer/Inner.
            var targetType = tmlAsm.MainModule.GetType(targetTypeName.Replace('+', '/'))
                ?? throw new InvalidOperationException($"Target type {targetTypeName} not found in {tmlIn}!");

            // Exact signature first; a bare name only identifies the target when it is not overloaded.
            var exactTargets = targetType.Methods.Where(m => m.FullName == targetFullName).ToList();
            var targetCandidates = exactTargets.Count == 1 ? exactTargets
                : targetType.Methods.Where(m => m.Name == targetMethodName && m.IsStatic == targetIsStatic).ToList();
            if (targetCandidates.Count != 1)
                throw new InvalidOperationException(targetCandidates.Count == 0
                    ? $"Target method {targetFullName} not found in {targetTypeName}!"
                    : $"Target method {targetFullName} is ambiguous in {targetTypeName} ({targetCandidates.Count} overloads named {targetMethodName}).");
            var targetMethod = targetCandidates[0];

            // Selector slots are keyed by declaring-type-qualified name so distinct targets that share
            // a bare name (two types' .ctor, for example) each own their own IsActive_/count field.
            string targetFieldKey = FieldKeyFor(targetTypeName, targetMethodName);
            var sameKey = loweredSpecs.FirstOrDefault(s => s.TargetFieldKey == targetFieldKey && s.TargetFullName != targetMethod.FullName);
            if (sameKey != null)
                throw new NotSupportedException($"IL hooks on {sameKey.TargetFullName} and {targetMethod.FullName} sanitize to the same lowered field key {targetFieldKey}. Fail closed.");

            Console.WriteLine($"Found target MethodDefinition: {targetMethod.FullName} ({targetMethod.Body.Instructions.Count} instrs)");

            // Clone vanilla body: __il_vanilla_<MethodName>
            string vanillaCloneName = "__il_vanilla_" + targetMethodName;
            var vanillaClone = targetType.Methods.FirstOrDefault(m => m.Name == vanillaCloneName);
            if (vanillaClone == null)
            {
                vanillaClone = CloneMethodBody(targetMethod, vanillaCloneName, targetType);
                Console.WriteLine($"Created vanilla clone: {vanillaClone.FullName}");
            }

            // Clone edited body: __il_edited_<MethodName>
            string editedCloneName = "__il_edited_" + targetMethodName;
            var editedClone = targetType.Methods.FirstOrDefault(m => m.Name == editedCloneName);
            if (editedClone == null)
            {
                editedClone = CloneMethodBody(targetMethod, editedCloneName, targetType);
                Console.WriteLine($"Created edited clone: {editedClone.FullName}");
            }

            foreach (var (modName, manipFullName) in hookEdits)
            {
            // Parse manipulator method declaration
            // e.g. "System.Void Luminance.Core.Graphics.ScreenShaderFixer::PerformEdit(MonoMod.Cil.ILContext,Luminance.Core.Hooking.ManagedILEdit)"
            ParseManipulatorName(manipFullName, out string manipDeclTypeName, out string manipMethodName);
            // Cecil separates nested types with '/'; reflection (build-time load and the runtime
            // Register/Unregister identity check against Type.FullName) uses '+'.
            manipDeclTypeName = manipDeclTypeName.Replace('/', '+');

            // Load mod assembly containing the manipulator
            Assembly modRuntimeAsm = null;
            string loweredModCandidate = Path.Combine(outDir, (modName ?? "") + ".dll");
            if (!string.IsNullOrEmpty(modName) && File.Exists(loweredModCandidate))
            {
                modRuntimeAsm = alc.LoadFromAssemblyPath(loweredModCandidate);
            }
            else if (!string.IsNullOrEmpty(modName) && modInfoMap.TryGetValue(modName, out var modInfo) && File.Exists(modInfo.DllPath))
            {
                modRuntimeAsm = alc.LoadFromAssemblyPath(modInfo.DllPath);
            }
            else
            {
                // Try resolving by mod name or scanning search paths
                foreach (var dir in modsDirs)
                {
                    if (!string.IsNullOrEmpty(modName))
                    {
                        string p = Path.Combine(dir, modName + ".dll");
                        if (File.Exists(p)) { modRuntimeAsm = alc.LoadFromAssemblyPath(p); break; }
                    }
                }
            }
            if (modRuntimeAsm == null)
            {
                // Search in loaded ALC assemblies
                foreach (var a in alc.Assemblies)
                {
                    if (a.GetType(manipDeclTypeName) != null) { modRuntimeAsm = a; break; }
                }
            }

            if (modRuntimeAsm == null)
            {
                // Try loading from search paths by type's namespace root
                string possibleModName = manipDeclTypeName.Split('.')[0];
                foreach (var dir in modsDirs)
                {
                    string p = Path.Combine(dir, possibleModName + ".dll");
                    if (File.Exists(p)) { modRuntimeAsm = alc.LoadFromAssemblyPath(p); break; }
                }
            }

            if (modRuntimeAsm == null)
            {
                throw new InvalidOperationException($"Could not load mod assembly for manipulator {manipFullName}!");
            }

            string modMvid = modRuntimeAsm.ManifestModule.ModuleVersionId.ToString();
            Console.WriteLine($"Loaded mod runtime assembly: {modRuntimeAsm.FullName} (MVID: {modMvid})");

            var manipType = modRuntimeAsm.GetType(manipDeclTypeName)
                ?? throw new InvalidOperationException($"Type {manipDeclTypeName} not found in {modRuntimeAsm.FullName}!");

            // Prepare spec
            var spec = new LoweredEditSpec
            {
                TargetAssembly = targetAsmName,
                TargetType = targetTypeName,
                TargetMethod = targetMethodName,
                TargetFullName = targetFullName,
                TargetFieldKey = targetFieldKey,
                ManipulatorDeclaringType = manipDeclTypeName,
                ManipulatorMethodName = manipMethodName,
                ManipulatorFullName = manipFullName,
                ModName = modName ?? modRuntimeAsm.GetName().Name,
                ModMvid = modMvid,
                Mechanism = mechanism
            };

            // Invoke mod's manipulator on MonoMod ILContext over editedClone
            var ilContext = new ILContext(editedClone);
            var manipMethods = manipType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                .Where(m => m.Name == manipMethodName).ToList();

            if (manipMethods.Count == 0)
                throw new InvalidOperationException($"Method {manipMethodName} not found in {manipType.FullName}!");

            MethodInfo selectedManipMethod = null;
            object targetInstance = null;
            object[] invokeParams = null;

            foreach (var m in manipMethods)
            {
                var parameters = m.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType.Name == "ILContext")
                {
                    selectedManipMethod = m;
                    targetInstance = m.IsStatic ? null : Activator.CreateInstance(manipType);
                    invokeParams = new object[] { ilContext };
                    break;
                }
                else if (parameters.Length == 2 && parameters[0].ParameterType.Name == "ILContext")
                {
                    selectedManipMethod = m;
                    targetInstance = m.IsStatic ? null : Activator.CreateInstance(manipType);

                    // For Luminance ManagedILEdit: construct real ManagedILEdit
                    var secondParamType = parameters[1].ParameterType;
                    if (secondParamType.FullName == "Luminance.Core.Hooking.ManagedILEdit")
                    {
                        var dummyEdit = Activator.CreateInstance(secondParamType, "LoweredEdit_" + targetMethodName, null, null, null, null);
                        invokeParams = new object[] { ilContext, dummyEdit };
                        break;
                    }
                    else
                    {
                        throw new NotSupportedException($"Unsupported 2-argument manipulator parameter type: {secondParamType.FullName}");
                    }
                }
            }

            if (selectedManipMethod == null)
                throw new InvalidOperationException($"No compatible manipulator signature found for {manipFullName}!");

            Console.WriteLine($"Invoking real manipulator: {selectedManipMethod.DeclaringType.FullName}::{selectedManipMethod.Name}");
            // Same path as MonoMod's ILHook on PC: ILContext.Invoke wraps branch targets in ILLabels
            // (ILCursor `out ILLabel` matches depend on it), then unwraps them and fixes short/long branch forms.
            ilContext.Invoke(_ => selectedManipMethod.Invoke(targetInstance, invokeParams));
            Console.WriteLine($"Manipulator invoked successfully. Edited body instructions: {editedClone.Body.Instructions.Count}");

            // Post-process the edited clone:
            // Every reference into a mod assembly or DynamicReferenceManager cell becomes a typed static delegate slot in TerrariaHooks.
            PostProcessEditedClone(editedClone, hooksAsm, modRuntimeAsm, spec, ref totalSlotCounter);

            loweredSpecs.Add(spec);
            }

            // The PC Mono JIT coerces store-local type mismatches silently (no verifier pass in
            // the runtime path tModLoader uses); the Switch AOT/verify path errors instead
            // ("Store local stack type mismatch"). Souls' GamePadInput edit is exactly this:
            // EmitDelegate(Func<Single,Double>) leaves an R8 that stloc.s 16 stores into an Int32
            // local. Insert the conversion the JIT would have applied at cross-class stores.
            RepairVerifierStoreTypes(editedClone);

            // Build Two-Body Canonical Selector for targetMethod once, after all stacked edits
            // have been chained onto the same edited clone. The selector activates the edited
            // body only when EVERY registration has bound (Register counts up to spec count),
            // so a missing edit falls back to vanilla rather than a half-applied body.
            BuildTwoBodySelector(targetMethod, vanillaClone, editedClone, hooksAsm, targetFieldKey);
        }

        // (LowerModUnsafeAccessors ran as pre-pass above so LoweredILRegistry binds the final mod MVID)
        // Generate generic LoweredILRegistry in TerrariaHooks.dll
        Console.WriteLine("\n--- Generating generic LoweredILRegistry in TerrariaHooks ---");
        GenerateLoweredILRegistry(hooksAsm, loweredSpecs);

        // Set content-derived MVID and save TerrariaHooks.dll
        SetContentDerivedMvid(hooksAsm, hooksOut);

        // Set content-derived MVID and save tModLoader.dll
        SetContentDerivedMvid(tmlAsm, tmlOut);

        // Patch MonoMod.RuntimeDetour.dll: intercept ILHook
        Console.WriteLine("\n--- Patching MonoMod.RuntimeDetour.dll (ILHook interception) ---");
        var patchedHooksAsm = AssemblyDefinition.ReadAssembly(hooksOut, readerParams);
        PatchRuntimeDetour(detourAsm, patchedHooksAsm);
        SetContentDerivedMvid(detourAsm, detourOut);

        Console.WriteLine("\n=================================================================");
        Console.WriteLine("  IL Lowering Pass Finished Successfully!");
        Console.WriteLine($"  tModLoader: {tmlOut}");
        Console.WriteLine($"  TerrariaHooks: {hooksOut}");
        Console.WriteLine($"  MonoMod.RuntimeDetour: {detourOut}");
        Console.WriteLine("=================================================================");
        return 0;
    }

    private static string RequireArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name) return args[i + 1];
        }
        throw new ArgumentException($"{name} is required");
    }

    private static void ParseManipulatorName(string fullName, out string typeName, out string methodName)
    {
        int openParen = fullName.IndexOf('(');
        string withoutSig = openParen > 0 ? fullName.Substring(0, openParen) : fullName;
        string clean = withoutSig.Trim();
        if (clean.StartsWith("System.Void ")) clean = clean.Substring("System.Void ".Length).Trim();
        else
        {
            int firstSpace = clean.IndexOf(' ');
            if (firstSpace > 0) clean = clean.Substring(firstSpace + 1).Trim();
        }

        int colonColon = clean.IndexOf("::");
        if (colonColon < 0) throw new ArgumentException($"Cannot parse manipulator name: {fullName}");
        typeName = clean.Substring(0, colonColon);
        methodName = clean.Substring(colonColon + 2);
    }

    // Names of every mod/library assembly in the inventory (filled in Main).
    private static readonly HashSet<string> ModAssemblyNames = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsModAssembly(IMetadataScope scope)
    {
        if (scope == null) return false;
        string name = scope.Name;
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            name = Path.GetFileNameWithoutExtension(name);
        return ModAssemblyNames.Contains(name);
    }

    // MonoMod emits the reference-cell key as two int pushes (`ldc.i4 id; ldc.i4 mvidHash`) before
    // the GetValueTUnsafe call; anything else in those slots means the emission is not the shape
    // this resolver knows, and the caller fails closed.
    private static bool TryIntPush(Instruction instr, out int value)
    {
        value = instr.Operand is int i ? i
            : instr.OpCode.Code switch
            {
                Code.Ldc_I4_0 => 0, Code.Ldc_I4_1 => 1, Code.Ldc_I4_2 => 2, Code.Ldc_I4_3 => 3,
                Code.Ldc_I4_4 => 4, Code.Ldc_I4_5 => 5, Code.Ldc_I4_6 => 6, Code.Ldc_I4_7 => 7,
                Code.Ldc_I4_8 => 8, Code.Ldc_I4_M1 => -1,
                _ => int.MinValue,
            };
        return value != int.MinValue;
    }

    private static Delegate ResolveReferenceCell(Instruction getCellCall)
    {
        var idInstr = getCellCall.Previous?.Previous;
        var mvidInstr = getCellCall.Previous;
        if (idInstr == null || mvidInstr == null) return null;
        if (!TryIntPush(idInstr, out int id) || !TryIntPush(mvidInstr, out int mvidHash)) return null;
        var manager = typeof(MonoMod.Utils.DynamicReferenceManager);
        var cellType = manager.Assembly.GetType("MonoMod.Utils.DynamicReferenceCell");
        // GetValue is overloaded by return type (object and generic T); take the non-generic object one.
        var getValue = Array.Find(manager.GetMethods(BindingFlags.Public | BindingFlags.Static),
            m => m.Name == "GetValue" && !m.IsGenericMethod && m.ReturnType == typeof(object)
                 && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == cellType)
            ?? throw new InvalidOperationException("MonoMod.Utils.DynamicReferenceManager::GetValue(object) not found.");
        object cell = Activator.CreateInstance(cellType, id, mvidHash);
        return (Delegate)getValue.Invoke(null, new[] { cell });
    }

    // Numeric type classes used by the ECMA/Mono stack verifier. Small ints share the I4 class.
    private enum StackKind { Unknown, I4, I8, R4, R8, Ref }

    private static StackKind ArgKind(Mono.Cecil.Cil.MethodBody body, int index)
    {
        var ps = body.Method.Parameters;
        return index >= 0 && index < ps.Count ? KindOfType(ps[index].ParameterType) : StackKind.Unknown;
    }

    private static StackKind KindOfType(TypeReference type)
    {
        if (type == null) return StackKind.Unknown;
        switch (type.FullName)
        {
            case "System.SByte": case "System.Byte": case "System.Int16": case "System.UInt16":
            case "System.Int32": case "System.Boolean": case "System.Char":
                return StackKind.I4;
            case "System.Int64": case "System.UInt64":
                return StackKind.I8;
            case "System.Single": return StackKind.R4;
            case "System.Double": return StackKind.R8;
            default:
                if (type.IsGenericParameter) return StackKind.Unknown;
                return type.IsValueType ? StackKind.Unknown : StackKind.Ref;
        }
    }

    // Backward producer analysis for the value a store consumes: mods insert straight-line
    // regions (EmitDelegate splices), so the top-of-stack producer is a short backward chain.
    // Any unknown/pop-ish instruction ends the chain (skip the repair, never guess).
    private static StackKind ProducerKind(Mono.Cecil.Cil.MethodBody body, IList<Instruction> ins, int index, int depth)
    {
        if (index < 0 || depth > 6) return StackKind.Unknown;
        var instr = ins[index];
        var op = instr.OpCode.Code;
        switch (op)
        {
            case Code.Call or Code.Callvirt or Code.Newobj:
                return instr.Operand is MethodReference mr ? KindOfType(mr.ReturnType) : StackKind.Unknown;
            case Code.Ldloc: case Code.Ldloc_S:
                return instr.Operand is VariableDefinition vd ? KindOfType(vd.VariableType) : StackKind.Unknown;
            case Code.Ldloc_0: return KindOfType(body.Variables[0].VariableType);
            case Code.Ldloc_1: return KindOfType(body.Variables[1].VariableType);
            case Code.Ldloc_2: return KindOfType(body.Variables[2].VariableType);
            case Code.Ldloc_3: return KindOfType(body.Variables[3].VariableType);
            case Code.Ldarg: case Code.Ldarg_S:
                return instr.Operand is ParameterDefinition p ? KindOfType(p.ParameterType) : StackKind.Unknown;
            case Code.Ldarg_0: return body.Method.HasThis ? StackKind.Ref : ArgKind(body, 0);
            case Code.Ldarg_1: return ArgKind(body, body.Method.HasThis ? 0 : 1);
            case Code.Ldarg_2: return ArgKind(body, body.Method.HasThis ? 1 : 2);
            case Code.Ldarg_3: return ArgKind(body, body.Method.HasThis ? 2 : 3);
            case Code.Ldfld or Code.Ldsfld:
                return KindOfType(((FieldReference)instr.Operand).FieldType);
            case Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or
                 Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or
                 Code.Ldc_I4_8 or Code.Ldc_I4_M1:
                return StackKind.I4;
            case Code.Ldc_I8: return StackKind.I8;
            case Code.Ldc_R4: return StackKind.R4;
            case Code.Ldc_R8: return StackKind.R8;
            case Code.Ldstr or Code.Ldnull: return StackKind.Ref;
            case Code.Dup:
                return ProducerKind(body, ins, index - 1, depth + 1);
            case Code.Conv_I1 or Code.Conv_I2 or Code.Conv_I4 or Code.Conv_U or Code.Conv_U1 or Code.Conv_U2 or Code.Conv_U4:
                return StackKind.I4;
            case Code.Conv_I8 or Code.Conv_U8 or Code.Conv_Ovf_I4 or Code.Conv_Ovf_I4_Un or Code.Conv_Ovf_I8 or Code.Conv_Ovf_I8_Un or Code.Conv_Ovf_U4 or Code.Conv_Ovf_U4_Un or Code.Conv_Ovf_U8 or Code.Conv_Ovf_U8_Un:
                return StackKind.I8;
            case Code.Conv_R4: return StackKind.R4;
            case Code.Conv_R8: return StackKind.R8;
            case Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I2 or Code.Ldind_U2 or Code.Ldind_I4 or Code.Ldind_U4:
                return StackKind.I4;
            case Code.Ldind_I8: return StackKind.I8;
            case Code.Ldind_R4: return StackKind.R4;
            case Code.Ldind_R8: return StackKind.R8;
            case Code.Add or Code.Add_Ovf or Code.Add_Ovf_Un or Code.Sub or Code.Sub_Ovf or Code.Sub_Ovf_Un or
                 Code.Mul or Code.Mul_Ovf or Code.Mul_Ovf_Un or Code.Div or Code.Div_Un or Code.Rem or Code.Rem_Un:
            {
                var left = ProducerKind(body, ins, index - 2, depth + 1);
                var right = ProducerKind(body, ins, index - 1, depth + 1);
                if (left == StackKind.R8 || right == StackKind.R8) return StackKind.R8;
                if (left == StackKind.R4 || right == StackKind.R4) return StackKind.R4;
                if (left == StackKind.I8 || right == StackKind.I8) return StackKind.I8;
                if (left == StackKind.I4 && right == StackKind.I4) return StackKind.I4;
                return StackKind.Unknown;
            }
            case Code.Neg:
                return ProducerKind(body, ins, index - 1, depth + 1);
            case Code.Ldlen:
                return StackKind.I4;
            default:
                return StackKind.Unknown;
        }
    }

    // The PC Mono JIT coerces stack/local numeric mismatches at stloc (no verifier runs there);
    // the Switch runtime verifies and hard-fails ("Store local stack type mismatch"). Insert the
    // conversion the JIT would have inserted at numeric store sites in edited bodies.
    private static int RepairVerifierStoreTypes(MethodDefinition method)
    {
        var il = method.Body.GetILProcessor();
        var ins = method.Body.Instructions;
        int repairs = 0;
        for (int i = 0; i < ins.Count; i++)
        {
            var instr = ins[i];
            VariableDefinition local = null;
            switch (instr.OpCode.Code)
            {
                case Code.Stloc: case Code.Stloc_S: local = instr.Operand as VariableDefinition; break;
                case Code.Stloc_0: local = method.Body.Variables.Count > 0 ? method.Body.Variables[0] : null; break;
                case Code.Stloc_1: local = method.Body.Variables.Count > 1 ? method.Body.Variables[1] : null; break;
                case Code.Stloc_2: local = method.Body.Variables.Count > 2 ? method.Body.Variables[2] : null; break;
                case Code.Stloc_3: local = method.Body.Variables.Count > 3 ? method.Body.Variables[3] : null; break;
                default: continue;
            }
            if (local == null) continue;
            var localKind = KindOfType(local.VariableType);
            if (localKind is StackKind.Unknown or StackKind.Ref) continue;
            var pushedKind = ProducerKind(method.Body, ins, i - 1, 0);
            if (pushedKind is StackKind.Unknown or StackKind.Ref) continue;
            if (pushedKind == localKind) continue;
            // I4/I8 widening/narrowing is verifier-legal only for equal classes; coerce exactly
            // what Mono's JIT does at the store.
            OpCode conv = localKind switch
            {
                StackKind.I4 => OpCodes.Conv_I4,
                StackKind.I8 => OpCodes.Conv_I8,
                StackKind.R4 => OpCodes.Conv_R4,
                StackKind.R8 => OpCodes.Conv_R8,
                _ => throw new InvalidOperationException($"No coercion conv for local kind {localKind}.")
            };
            il.InsertBefore(instr, il.Create(conv));
            Console.WriteLine($"Verifier coercion: inserted {conv.Name} before {instr} (stloc : {local.VariableType.Name}) in {method.FullName}");
            repairs++;
            i++; // skip the inserted conversion
        }
        return repairs;
    }

    private static void PostProcessEditedClone(
        MethodDefinition editedClone,
        AssemblyDefinition hooksAsm,
        Assembly modRuntimeAsm,
        LoweredEditSpec spec,
        ref int totalSlotCounter)
    {
        var ilProc = editedClone.Body.GetILProcessor();
        var instructions = editedClone.Body.Instructions;
        var tmlModule = editedClone.Module;

        for (int i = 0; i < instructions.Count; i++)
        {
            var instr = instructions[i];

            // Case 1: Call to a static method in a mod assembly (e.g. from EmitDelegate(CanFallthrough))
            if (instr.Operand is MethodReference mr && IsModAssembly(mr.DeclaringType.Scope))
            {
                if (instr.OpCode == OpCodes.Call)
                {
                    Console.WriteLine($"Found mod static method call: {mr.FullName} (Scope: {mr.DeclaringType.Scope.Name})");

                    string slotName = $"Slot_{spec.TargetMethod}_{totalSlotCounter++}";
                    var rule = new SlotBindingRule
                    {
                        SlotId = ruleSlotId(slotName),
                        SlotName = slotName,
                        Kind = "StaticMethod",
                        AssemblyName = mr.DeclaringType.Scope.Name.Replace(".dll", ""),
                        // Bound at runtime through Assembly.GetType, which names nested types with '+'.
                        DeclaringType = mr.DeclaringType.FullName.Replace('/', '+'),
                        MethodName = mr.Name,
                        Signature = mr.FullName
                    };

                    // The runtime binder looks the slot method up by name in the manipulator's assembly.
                    if (!string.Equals(rule.AssemblyName, spec.ModName, StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} by {spec.ModName} calls {mr.FullName} in another assembly ({rule.AssemblyName}); slots bind in the manipulator's assembly. Fail closed.");
                    var slotMethodDef = mr.Resolve()
                        ?? throw new InvalidOperationException($"Cannot resolve mod slot method {mr.FullName}.");
                    if (mr is GenericInstanceMethod || slotMethodDef.HasGenericParameters || slotMethodDef.DeclaringType.HasGenericParameters)
                        throw new NotSupportedException($"IL edit on {spec.TargetFullName} calls generic mod method {mr.FullName}. Fail closed.");
                    if (slotMethodDef.DeclaringType.Methods.Count(m => m.Name == mr.Name) != 1)
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} calls overloaded mod method {mr.FullName}; the runtime binder resolves slots by name. Fail closed.");

                    string delTypeName = $"Delegate_{spec.TargetMethod}_{slotName}";
                    var delegateTypeDef = CreateDelegateTypeDefinition(hooksAsm.MainModule, mr, delTypeName);
                    rule.DelegateTypeName = delegateTypeDef.FullName;
                    spec.SlotRules.Add(rule);
                    TypeReference delegateTypeRef = delegateTypeDef;

                    // Add static field and invoker to TerrariaHooks.LoweredILSlots
                    var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);
                    var slotField = new FieldDefinition(slotName, FieldAttributes.Public | FieldAttributes.Static, delegateTypeRef);
                    slotsType.Fields.Add(slotField);

                    // Create invoker method on LoweredILSlots:
                    // public static <ReturnType> Invoke_<slotName>(<params...>) { ldsfld slotField; ldarg...; callvirt Invoke; ret; }
                    var invokerMethod = CreateSlotInvokerMethod(hooksAsm, slotField, mr);
                    slotsType.Methods.Add(invokerMethod);

                    // In editedClone, replace call mr with call LoweredILSlots::Invoke_<slotName>
                    var invokerRef = tmlModule.ImportReference(invokerMethod);
                    instr.Operand = invokerRef;
                    Console.WriteLine($"Redirected {mr.Name} to static invoker {invokerMethod.FullName} via {slotName}");
                }
                else
                {
                    throw new NotSupportedException($"Mod assembly reference in non-call opcode {instr.OpCode}: {mr.FullName}. Only static calls supported.");
                }
            }
            // Case 2: Call to MonoMod DynamicReferenceManager.GetValueTUnsafe (EmitDelegate/closure
            // emission). The manipulator ran in this process just now, so the delegate stored in the
            // cell is still live; read it back. A static lambda (the emitted `static (…) =>` case)
            // becomes the same static-method slot a direct mod call gets. A delegate with a target
            // (a closure over captured state) has no meaning in the lowered assembly and stays refused.
            else if (instr.Operand is MethodReference dmr &&
                     dmr.DeclaringType.FullName.Contains("DynamicReferenceManager"))
            {
                var cellDelegate = ResolveReferenceCell(instr);
                if (cellDelegate == null)
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} used a dynamic reference cell ({dmr.FullName}) whose stored value could not be read back. Fail closed.");
                var targetMethodObj = cellDelegate.Method;
                List<CaptureBinding> ruleDisplay = null;
                string ruleDisplayType = null;
                List<Type> ruleDisplayGenericArgs = null;
                // Roslyn compiles a non-capturing lambda as an instance method on the fieldless <>c
                // singleton, so `Target != null` alone does not prove captured state: prove it from
                // the declaring type instead. Captures are always instance fields of a display class,
                // so a declaring type with no instance fields cannot hold any; such a lambda is
                // re-bound at runtime to a fresh instance. A display class with captures fails this
                // check and stays refused.
                bool needsFreshTarget = cellDelegate.Target != null || !targetMethodObj.IsStatic;
                if (needsFreshTarget)
                {
                    var instanceFields = targetMethodObj.DeclaringType
                        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (instanceFields.Length == 0)
                    {
                        if (targetMethodObj.DeclaringType.GetConstructor(Type.EmptyTypes) == null)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} reference-cell delegate type {targetMethodObj.DeclaringType.FullName} has no parameterless constructor to re-bind to. Fail closed.");
                    }
                    else
                    {
                        // A display class with captured state can still be lowered when every captured
                        // value is re-materializable at runtime from the build-time snapshot: constants
                        // and closures whose own captures bottom out the same way. The display class is
                        // rebuilt field-by-field at Register time (see EmitBindDisplayClassSlot). Values
                        // with runtime identity (live objects, non-closure references) fail this proof.
                        ruleDisplay = TrySnapshotCaptures(spec, cellDelegate.Target, instanceFields, modRuntimeAsm);
                        if (ruleDisplay == null)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} used a closure / dynamic reference cell ({dmr.FullName}) holding a delegate over stateful type {targetMethodObj.DeclaringType.FullName} with non-re-materializable captures (fields: {string.Join(", ", instanceFields.Select(f => f.Name))}). Fail closed.");
                        if (targetMethodObj.DeclaringType != cellDelegate.Target.GetType())
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} reference-cell method is declared on {targetMethodObj.DeclaringType.FullName} but its target instance is {cellDelegate.Target.GetType().FullName}. Fail closed.");
                        ruleDisplayType = OpenName(cellDelegate.Target.GetType());
                        if (cellDelegate.Target.GetType().IsGenericType)
                            ruleDisplayGenericArgs = cellDelegate.Target.GetType().GetGenericArguments().ToList();
                        else if (targetMethodObj.DeclaringType.IsGenericType)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} uses a generic display type with a non-generic target instance. Fail closed.");
                    }
                }
                if (targetMethodObj.DeclaringType.Assembly != modRuntimeAsm)
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} uses a reference cell holding a delegate on {targetMethodObj.DeclaringType.FullName} in {targetMethodObj.DeclaringType.Assembly.GetName().Name}, not in mod {spec.ModName}. Fail closed.");
                if (targetMethodObj.IsGenericMethod)
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} uses a reference cell holding generic method {targetMethodObj.DeclaringType.FullName}::{targetMethodObj.Name}. Fail closed.");

                // A closure over a constructed generic display class (Substitute<T>'s, for example)
                // resolves through its open definition when imported from a MethodBase: the slot
                // signature would keep the open `T` the hooks module cannot host. Reflection already
                // gives the closed instantiation, so build the reference from the closed types.
                MethodReference cellMethodRef;
                var cellDeclaringType = targetMethodObj.DeclaringType;
                if (cellDeclaringType.IsGenericType && !cellDeclaringType.ContainsGenericParameters)
                {
                    cellMethodRef = new MethodReference(targetMethodObj.Name,
                        tmlModule.ImportReference(targetMethodObj.ReturnType),
                        tmlModule.ImportReference(cellDeclaringType))
                    { HasThis = !targetMethodObj.IsStatic };
                    foreach (var p in targetMethodObj.GetParameters())
                        cellMethodRef.Parameters.Add(new ParameterDefinition(p.Name,
                            (ParameterAttributes)p.Attributes, tmlModule.ImportReference(p.ParameterType)));
                }
                else cellMethodRef = tmlModule.ImportReference(targetMethodObj);
                Console.WriteLine($"Resolved reference cell to {targetMethodObj.Name} on {targetMethodObj.DeclaringType.FullName} (static={targetMethodObj.IsStatic})");

                string slotName = $"Slot_{spec.TargetMethod}_{totalSlotCounter++}";
                var rule = new SlotBindingRule
                {
                    SlotId = ruleSlotId(slotName),
                    SlotName = slotName,
                    Kind = ruleDisplay != null ? "DisplayClass" : (needsFreshTarget ? "StatelessClosure" : "StaticMethod"),
                    AssemblyName = modRuntimeAsm.GetName().Name,
                    // Bound at runtime through Assembly.GetType, which names nested types with '+'.
                    DeclaringType = targetMethodObj.DeclaringType.FullName,
                    MethodName = targetMethodObj.Name,
                    Signature = cellMethodRef.FullName,
                    DisplayType = ruleDisplayType,
                    DisplayGenericArgs = ruleDisplayGenericArgs,
                    Captures = ruleDisplay
                };
                var slotCellTypeDef = modRuntimeAsm.GetType(targetMethodObj.DeclaringType.FullName)
                    ?? throw new InvalidOperationException($"Cannot resolve cell delegate type {targetMethodObj.DeclaringType.FullName} in {spec.ModName}.");
                // The runtime binder resolves slots by name (Type.GetMethod with the 60 flags), so
                // any same-named overload in the declaring type would be ambiguous there.
                if (slotCellTypeDef.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Static | BindingFlags.Instance).Count(m => m.Name == targetMethodObj.Name) != 1)
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} binds overloaded mod method {cellMethodRef.FullName} from a reference cell; the runtime binder resolves slots by name. Fail closed.");

                string delTypeName = $"Delegate_{spec.TargetMethod}_{slotName}";
                var delegateTypeDef = CreateDelegateTypeDefinition(hooksAsm.MainModule, cellMethodRef, delTypeName);
                rule.DelegateTypeName = delegateTypeDef.FullName;
                spec.SlotRules.Add(rule);

                var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);
                var slotField = new FieldDefinition(slotName, FieldAttributes.Public | FieldAttributes.Static, delegateTypeDef);
                slotsType.Fields.Add(slotField);
                var invokerMethod = CreateSlotInvokerMethod(hooksAsm, slotField, cellMethodRef);
                slotsType.Methods.Add(invokerMethod);

                // Emitted shape: `ldc.i4 id; ldc.i4 mvidHash; call GetValueTUnsafe<T>; call
                // FastDelegateInvokers::Invoke...(args..., delegate)`. MonoMod pushes the delegate's
                // arguments before the cell key, so at the invoker call the stack already holds
                // exactly the mod method's arguments under the delegate. Drop the two pushes and the
                // cell fetch, and turn the invoker call into a call to the static slot invoker, which
                // takes the same argument list and reads the delegate from the slot field.
                var idPush = instr.Previous?.Previous;
                var hashPush = instr.Previous;
                if (idPush == null || hashPush == null || !TryIntPush(idPush, out _) || !TryIntPush(hashPush, out _))
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} reference cell is not preceded by two integer key pushes. Fail closed.");
                var invokerCall = instr.Next;
                if (invokerCall == null || (invokerCall.OpCode != OpCodes.Call && invokerCall.OpCode != OpCodes.Callvirt)
                    || invokerCall.Operand is not MethodReference fastMr)
                    throw new NotSupportedException(
                        $"IL edit on {spec.TargetFullName} reference cell is not followed by an invoker call ({invokerCall}). Fail closed.");
                // MonoMod's fallback emission for delegate shapes without a fast invoker (ref/out
                // parameters among them): `callvirt <delegate>::Invoke(args...)`. The cell loads the
                // same delegate type, so its signature and the cell method's must agree.
                var cellDelegateType = instr.Operand is GenericInstanceMethod cellGim2 && cellGim2.GenericArguments.Count == 1
                    ? cellGim2.GenericArguments[0] : null;
                bool fastDelegateInvoke = invokerCall.OpCode == OpCodes.Callvirt && fastMr.Name == "Invoke" && fastMr.HasThis
                    && cellDelegateType != null && cellDelegateType.FullName == fastMr.DeclaringType.FullName;
                if (fastDelegateInvoke)
                {
                    // A ref/out lambda gets a compiler-synthesized generic delegate (<>F{...}`N), so
                    // Invoke's signature is open; instantiate it through the delegate type the cell
                    // loads before comparing against the cell method.
                    var cellDelegateGeneric = cellDelegateType as GenericInstanceType;
                    var cellDelegateDef = cellDelegateGeneric?.ElementType?.Resolve();
                    Func<TypeReference, string> resolved = null;
                    resolved = t =>
                        t is ByReferenceType byref ? resolved(byref.ElementType) + "&"
                        : t is GenericParameter gp && cellDelegateGeneric != null
                          && gp.Position < cellDelegateGeneric.GenericArguments.Count
                          && gp.DeclaringType?.FullName == (cellDelegateDef?.FullName ?? cellDelegateType.FullName)
                            ? resolved(cellDelegateGeneric.GenericArguments[gp.Position])
                            : t.FullName;
                    var delegateInvokeDef = fastMr.Resolve() ?? fastMr;
                    if (resolved(delegateInvokeDef.ReturnType) != cellMethodRef.ReturnType.FullName
                        || delegateInvokeDef.Parameters.Count != cellMethodRef.Parameters.Count)
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} reference-cell delegate Invoke {fastMr.FullName} does not match cell method {cellMethodRef.FullName}. Fail closed.");
                    for (int p = 0; p < cellMethodRef.Parameters.Count; p++)
                    {
                        if (resolved(delegateInvokeDef.Parameters[p].ParameterType) != cellMethodRef.Parameters[p].ParameterType.FullName)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} delegate Invoke argument {p} is {delegateInvokeDef.Parameters[p].ParameterType.FullName}, cell method is {cellMethodRef.Parameters[p].ParameterType.FullName}. Fail closed.");
                    }
                }
                else
                {
                    if (!fastMr.DeclaringType.FullName.Contains("FastDelegateInvokers"))
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} reference cell is followed by neither a delegate Invoke nor a FastDelegateInvokers call ({invokerCall}). Fail closed.");
                    // The invoker call carries an open signature plus its generic instantiation
                    // (Invoke<Type|Void>Val<K><TResult, T0..>(T0.., <K-arg delegate>)): validate the
                    // instantiation against the cell method. The stack shape (K arguments under the
                    // delegate) is what the slot invoker inherits.
                    if (fastMr.Parameters.Count != cellMethodRef.Parameters.Count + 1)
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} reference-cell invoker takes {fastMr.Parameters.Count} arguments but the cell method takes {cellMethodRef.Parameters.Count}. Fail closed.");
                    bool invokerVoid = fastMr.Name.StartsWith("InvokeVoid");
                    if (!invokerVoid && !fastMr.Name.StartsWith("InvokeType"))
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} reference-cell invoker {fastMr.Name} is neither InvokeType* nor InvokeVoid*. Fail closed.");
                    if (!invokerVoid && cellMethodRef.ReturnType.FullName == "System.Void")
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} uses a value-returning invoker for void cell method {cellMethodRef.FullName}. Fail closed.");
                    if (invokerVoid && cellMethodRef.ReturnType.FullName != "System.Void")
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} uses a void invoker for cell method returning {cellMethodRef.ReturnType.FullName}. Fail closed.");
                    if (fastMr is not GenericInstanceMethod gim
                        || gim.GenericArguments.Count != cellMethodRef.Parameters.Count + (invokerVoid ? 0 : 1))
                        throw new NotSupportedException(
                            $"IL edit on {spec.TargetFullName} reference-cell invoker has no generic instantiation matching the cell method ({fastMr.FullName}). Fail closed.");
                    int gi = 0;
                    if (!invokerVoid)
                    {
                        if (gim.GenericArguments[0].FullName != cellMethodRef.ReturnType.FullName)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} reference-cell invoker returns {gim.GenericArguments[0].FullName}, cell method returns {cellMethodRef.ReturnType.FullName}. Fail closed.");
                        gi = 1;
                    }
                    for (int p = 0; p < cellMethodRef.Parameters.Count; p++)
                    {
                        if (gim.GenericArguments[gi + p].FullName != cellMethodRef.Parameters[p].ParameterType.FullName)
                            throw new NotSupportedException(
                                $"IL edit on {spec.TargetFullName} reference-cell invoker argument {p} is {gim.GenericArguments[gi + p].FullName}, cell method is {cellMethodRef.Parameters[p].ParameterType.FullName}. Fail closed.");
                    }
                }

                invokerCall.Operand = tmlModule.ImportReference(invokerMethod);
                // MonoMod's fallback shape is `callvirt <delegate>::Invoke` (delegate = receiver).
                // The slot invoker is static and the cell (the delegate push) was just removed, so
                // the call must become a plain static call: a leftover callvirt is invalid IL and
                // corrupts the stack through Mono's LLVM AOT backend (mini-llvm convert_full assert).
                invokerCall.OpCode = OpCodes.Call;
                int idIndex = instructions.IndexOf(idPush);
                ilProc.Remove(instr);      // GetValueTUnsafe call
                ilProc.Remove(hashPush);
                ilProc.Remove(idPush);
                // The invoker call now sits where idPush was; step the scan back so the loop resumes
                // on it (it references TerrariaHooks, not a mod assembly, so it simply passes).
                i = idIndex - 1;
                Console.WriteLine($"Lowered reference cell to static delegate {cellMethodRef.FullName}; slot {slotName} binds it at runtime");
            }
            // Case 3: Other mod references (FieldReference, TypeReference, etc.)
            else if (instr.Operand is FieldReference fr && IsModAssembly(fr.DeclaringType.Scope))
            {
                throw new NotSupportedException(
                    $"IL edit on {spec.TargetFullName} references mod field {fr.FullName}. Fail closed.");
            }
            else if (instr.Operand is TypeReference tr && IsModAssembly(tr.Scope))
            {
                throw new NotSupportedException(
                    $"IL edit on {spec.TargetFullName} references mod type {tr.FullName}. Fail closed.");
            }
        }
    }

    // Snapshot one display-class capture into a runtime-rebuildable binding, or null when the
    // value has runtime identity that cannot be re-materialized.
    private static CaptureBinding ClassifyCapture(LoweredEditSpec spec, FieldInfo field, object value, Assembly modRuntimeAsm, int depth)
    {
        if (depth > 6) return null;
        if (field.FieldType.IsValueType)
        {
            if (value == null) return null;
            if (field.FieldType != value.GetType()) return null;
            var t = field.FieldType;
            if (!(t == typeof(bool) || t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
                  || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) || t == typeof(char)
                  || t == typeof(float) || t == typeof(double)))
                return null;
            return new CaptureBinding { FieldName = field.Name, Kind = "Constant", Value = value };
        }
        if (value is string s)
            return new CaptureBinding { FieldName = field.Name, Kind = "Constant", Value = s };
        if (value == null)
            return new CaptureBinding { FieldName = field.Name, Kind = "Null" };
        if (value is Delegate fd0)
        {
            var dm0 = fd0.Method;
            if (dm0.IsGenericMethod || !dm0.DeclaringType.Assembly.Equals(modRuntimeAsm)) return null;
            if (dm0.DeclaringType.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Static | BindingFlags.Instance).Count(m => m.Name == dm0.Name) != 1) return null;
            var b0 = new CaptureBinding
            {
                FieldName = field.Name,
                DeclaringType = OpenName(dm0.DeclaringType),
                MethodName = dm0.Name,
                DelegateType = fd0.GetType(),
            };
            if (dm0.DeclaringType.IsGenericType)
                b0.GenericArgs = dm0.DeclaringType.GetGenericArguments().ToList();
            if (dm0.DeclaringType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length == 0)
            {
                // Fieldless closure holder (Roslyn <>c): bind over a fresh instance (or static target).
                if (!dm0.IsStatic && dm0.DeclaringType.GetConstructor(Type.EmptyTypes) == null) return null;
                b0.Kind = dm0.IsStatic ? "StaticDelegate" : "StatelessClosure";
                return b0;
            }
            // Field holds a delegate over a stateful target (a nested display class): rebuild it too.
            if (dm0.IsStatic || fd0.Target == null || fd0.Target.GetType() != dm0.DeclaringType) return null;
            var nested0 = new CaptureBinding
            {
                FieldName = field.Name,
                Kind = "NestedDisplay",
                DisplayType = OpenName(fd0.Target.GetType()),
                DelegateType = fd0.GetType(),
            };
            if (fd0.Target.GetType().IsGenericType)
                nested0.DisplayGenericArgs = fd0.Target.GetType().GetGenericArguments().ToList();
            if (fd0.Target.GetType().GetConstructor(Type.EmptyTypes) == null) return null;
            var nf0 = fd0.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (nf0.Length == 0) return null;
            nested0.Captures = new List<CaptureBinding>();
            foreach (var nf in nf0)
            {
                var sub = ClassifyCapture(spec, nf, nf.GetValue(fd0.Target), modRuntimeAsm, depth + 1);
                if (sub == null)
                {
                    Console.WriteLine($"Capture refused: {spec.TargetMethod}: {dm0.DeclaringType.FullName}.{field.Name} -> {nf.Name} ({nf.FieldType.Name})");
                    return null;
                }
                nested0.Captures.Add(sub);
            }
            return nested0;
        }
        return null; // live object reference: fail closed
    }

    // Open-type name of a possibly closed generic type (Assembly.GetType + MakeGenericType form).
    private static string OpenName(Type t)
    {
        if (!t.IsGenericType) return t.FullName;
        int tick = t.FullName.IndexOf('`');
        return (tick < 0 ? t.FullName : t.FullName.Substring(0, tick)) + "`" + t.GetGenericArguments().Length;
    }

    // Snapshot every capture field of a display class; null when any value fails the proof.
    private static List<CaptureBinding> TrySnapshotCaptures(LoweredEditSpec spec, object target, FieldInfo[] fields, Assembly modRuntimeAsm)
    {
        if (target == null) return null;
        if (target.GetType().GetConstructor(Type.EmptyTypes) == null) return null;
        var list = new List<CaptureBinding>();
        foreach (var f in fields)
        {
            var b = ClassifyCapture(spec, f, f.GetValue(target), modRuntimeAsm, 0);
            if (b == null) return null;
            list.Add(b);
        }
        foreach (var b in list)
            Console.WriteLine($"Capture {b.FieldName}: {b.Kind}{(b.Kind == "Constant" ? " = " + b.Value : "")}");
        return list;
    }

    private static string FieldKeyFor(string targetTypeName, string targetMethodName)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in targetTypeName + "___" + targetMethodName)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }

    private static int ruleSlotId(string slotName)
    {
        int lastUnder = slotName.LastIndexOf('_');
        return int.Parse(slotName.Substring(lastUnder + 1));
    }

    private static TypeDefinition GetOrCreateLoweredILSlotsType(AssemblyDefinition hooksAsm)
    {
        var slotsType = hooksAsm.MainModule.GetType("TerrariaHooks.LoweredILSlots");
        if (slotsType == null)
        {
            slotsType = new TypeDefinition("TerrariaHooks", "LoweredILSlots",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                hooksAsm.MainModule.TypeSystem.Object);
            hooksAsm.MainModule.Types.Add(slotsType);
        }
        return slotsType;
    }

    private static TypeDefinition CreateDelegateTypeDefinition(ModuleDefinition hooksModule, MethodReference mr, string delegateName)
    {
        var sysRuntime = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var delType = new TypeDefinition("TerrariaHooks", delegateName,
            TypeAttributes.Public | TypeAttributes.Sealed,
            new TypeReference("System", "MulticastDelegate", hooksModule, sysRuntime));

        var ctor = new MethodDefinition(".ctor",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            hooksModule.TypeSystem.Void)
        {
            ImplAttributes = Mono.Cecil.MethodImplAttributes.Runtime
        };
        ctor.Parameters.Add(new ParameterDefinition("object", ParameterAttributes.None, hooksModule.TypeSystem.Object));
        ctor.Parameters.Add(new ParameterDefinition("method", ParameterAttributes.None, new TypeReference("System", "IntPtr", hooksModule, sysRuntime)));
        delType.Methods.Add(ctor);

        var returnType = ImportTypeToHooks(hooksModule, mr.ReturnType);
        var invoke = new MethodDefinition("Invoke",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual,
            returnType)
        {
            ImplAttributes = Mono.Cecil.MethodImplAttributes.Runtime
        };
        for (int p = 0; p < mr.Parameters.Count; p++)
        {
            var pDef = mr.Parameters[p];
            var pType = ImportTypeToHooks(hooksModule, pDef.ParameterType);
            invoke.Parameters.Add(new ParameterDefinition(pDef.Name, pDef.Attributes, pType));
        }
        delType.Methods.Add(invoke);

        hooksModule.Types.Add(delType);
        return delType;
    }

    /// <summary>Import a slot signature type into TerrariaHooks with its real scope, nesting,
    /// value-type-ness and shape (byref, array, generic instance). Mod types fail closed: TerrariaHooks
    /// must not reference mod assemblies.</summary>
    private static TypeReference ImportTypeToHooks(ModuleDefinition hooksModule, TypeReference type)
    {
        switch (type)
        {
            case ByReferenceType byRef:
                return new ByReferenceType(ImportTypeToHooks(hooksModule, byRef.ElementType));
            case ArrayType array:
                return array.IsVector
                    ? new ArrayType(ImportTypeToHooks(hooksModule, array.ElementType))
                    : new ArrayType(ImportTypeToHooks(hooksModule, array.ElementType), array.Rank);
            case GenericInstanceType generic:
                var instance = new GenericInstanceType(ImportTypeToHooks(hooksModule, generic.ElementType));
                foreach (var argument in generic.GenericArguments)
                    instance.GenericArguments.Add(ImportTypeToHooks(hooksModule, argument));
                return instance;
            case TypeSpecification or GenericParameter:
                throw new NotSupportedException($"Unsupported slot signature type {type.FullName} ({type.GetType().Name}).");
        }

        if (type.IsPrimitive || type.FullName == "System.Void" || type.FullName == "System.String" || type.FullName == "System.Object")
        {
            return hooksModule.ImportReference(type);
        }

        var outermost = type;
        while (outermost.DeclaringType != null) outermost = outermost.DeclaringType;
        if (IsModAssembly(outermost.Scope))
            throw new NotSupportedException($"Slot signature uses mod type {type.FullName}; TerrariaHooks cannot reference mod assemblies. Fail closed.");

        if (ScopeAssemblyName(outermost.Scope) == "tModLoader")
        {
            var tmlRef = hooksModule.AssemblyReferences.FirstOrDefault(a => a.Name == "tModLoader")
                ?? throw new InvalidOperationException("TerrariaHooks has no tModLoader reference.");
            return TmlTypeReference(hooksModule, tmlRef, type);
        }

        // FNA, ReLogic, corelib, ...: keep the original assembly scope.
        var imported = hooksModule.ImportReference(type);
        imported.IsValueType = ResolvedIsValueType(type);
        return imported;
    }

    private static TypeReference TmlTypeReference(ModuleDefinition hooksModule, AssemblyNameReference tmlRef, TypeReference type)
    {
        var reference = new TypeReference(type.DeclaringType == null ? type.Namespace : "", type.Name,
            hooksModule, tmlRef, ResolvedIsValueType(type));
        if (type.DeclaringType != null)
            reference.DeclaringType = TmlTypeReference(hooksModule, tmlRef, type.DeclaringType);
        return reference;
    }

    private static string ScopeAssemblyName(IMetadataScope scope) => scope switch
    {
        ModuleDefinition module => module.Assembly?.Name.Name ?? Path.GetFileNameWithoutExtension(module.Name),
        AssemblyNameReference assembly => assembly.Name,
        _ => scope?.Name,
    };

    private static bool ResolvedIsValueType(TypeReference type)
    {
        // A TypeRef only carries value-type-ness from the signature it was read in; the definition is authoritative.
        var definition = type.Resolve()
            ?? throw new InvalidOperationException($"Cannot resolve slot signature type {type.FullName}.");
        return definition.IsValueType;
    }

    private static MethodDefinition CreateSlotInvokerMethod(
        AssemblyDefinition hooksAsm,
        FieldDefinition slotField,
        MethodReference targetMethodRef)
    {
        var hooksModule = hooksAsm.MainModule;
        var returnType = ImportTypeToHooks(hooksModule, targetMethodRef.ReturnType);

        var invoker = new MethodDefinition("Invoke_" + slotField.Name,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            returnType);

        for (int p = 0; p < targetMethodRef.Parameters.Count; p++)
        {
            var pDef = targetMethodRef.Parameters[p];
            var pType = ImportTypeToHooks(hooksModule, pDef.ParameterType);
            invoker.Parameters.Add(new ParameterDefinition(pDef.Name, pDef.Attributes, pType));
        }

        var il = invoker.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldsfld, slotField));
        for (int p = 0; p < invoker.Parameters.Count; p++)
        {
            il.Append(LdargHelper(il, p, invoker.Parameters[p]));
        }

        // Callvirt on custom delegate's Invoke method
        var delType = (TypeDefinition)slotField.FieldType;
        var invokeDef = delType.Methods.First(m => m.Name == "Invoke");
        il.Append(il.Create(OpCodes.Callvirt, invokeDef));
        il.Append(il.Create(OpCodes.Ret));

        return invoker;
    }

    private static void BuildTwoBodySelector(
        MethodDefinition canonicalMethod,
        MethodDefinition vanillaClone,
        MethodDefinition editedClone,
        AssemblyDefinition hooksAsm,
        string targetFieldKey)
    {
        // Add public static bool IsActive_<DeclaringType>___<MethodName> to TerrariaHooks.LoweredILSlots
        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);
        string activeFieldName = "IsActive_" + targetFieldKey;
        var activeField = slotsType.Fields.FirstOrDefault(f => f.Name == activeFieldName);
        if (activeField == null)
        {
            activeField = new FieldDefinition(activeFieldName, FieldAttributes.Public | FieldAttributes.Static, hooksAsm.MainModule.TypeSystem.Boolean);
            slotsType.Fields.Add(activeField);
            Console.WriteLine($"Added {slotsType.FullName}::{activeFieldName}");
        }

        // Canonical target becomes selector: { all baked edits registered ? __il_edited : __il_vanilla }
        canonicalMethod.Body.Instructions.Clear();
        canonicalMethod.Body.Variables.Clear();
        canonicalMethod.Body.ExceptionHandlers.Clear();
        canonicalMethod.Body.InitLocals = true;

        var il = canonicalMethod.Body.GetILProcessor();
        var vanillaLabel = il.Create(OpCodes.Nop);

        var activeFieldRef = canonicalMethod.Module.ImportReference(activeField);
        il.Append(il.Create(OpCodes.Ldsfld, activeFieldRef));
        il.Append(il.Create(OpCodes.Brfalse_S, vanillaLabel));

        // Call __il_edited
        if (!canonicalMethod.IsStatic)
        {
            il.Append(il.Create(OpCodes.Ldarg_0));
        }
        for (int p = 0; p < canonicalMethod.Parameters.Count; p++)
        {
            il.Append(LdargHelper(il, canonicalMethod.IsStatic ? p : p + 1, canonicalMethod.Parameters[p]));
        }
        il.Append(il.Create(OpCodes.Call, editedClone));
        il.Append(il.Create(OpCodes.Ret));

        // Call __il_vanilla
        il.Append(vanillaLabel);
        if (!canonicalMethod.IsStatic)
        {
            il.Append(il.Create(OpCodes.Ldarg_0));
        }
        for (int p = 0; p < canonicalMethod.Parameters.Count; p++)
        {
            il.Append(LdargHelper(il, canonicalMethod.IsStatic ? p : p + 1, canonicalMethod.Parameters[p]));
        }
        il.Append(il.Create(OpCodes.Call, vanillaClone));
        il.Append(il.Create(OpCodes.Ret));

        Console.WriteLine($"Turned canonical method {canonicalMethod.FullName} into Two-Body Selector.");
    }

    private static void GenerateLoweredILRegistry(AssemblyDefinition hooksAsm, List<LoweredEditSpec> specs)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var sysRuntimeMod = sysRuntimeAsm;

        var regType = new TypeDefinition("TerrariaHooks", "LoweredILRegistry",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            hooksModule.TypeSystem.Object);
        hooksModule.Types.Add(regType);

        var methodBaseRef = new TypeReference("System.Reflection", "MethodBase", hooksModule, sysRuntimeMod);
        var delegateRef = new TypeReference("System", "Delegate", hooksModule, sysRuntimeMod);
        var assemblyRef = new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeMod);
        var stringRef = hooksModule.TypeSystem.String;
        var boolRef = hooksModule.TypeSystem.Boolean;
        var voidRef = hooksModule.TypeSystem.Void;
        var intRef = hooksModule.TypeSystem.Int32;

        // Group specs by lowered field key (declaring-type qualified) so same-named targets in
        // different types each own their RegisteredCount_/IsActive_ fields.
        var targets = specs.GroupBy(s => s.TargetFieldKey).ToList();

        // Add TargetState nested helper or fields
        // For each target method, define static int RegisteredCount_<targetMethod> and const ExpectedCount_<targetMethod>
        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);

        foreach (var group in targets)
        {
            string targetMethod = group.Key;
            int count = group.Count();
            var countField = new FieldDefinition("RegisteredCount_" + targetMethod, FieldAttributes.Public | FieldAttributes.Static, intRef);
            slotsType.Fields.Add(countField);
        }

        // Add EditRegistration class:
        // class EditRegistration { public string TargetMethod; public string DeclaringType; public string MethodName; public string ModMvid; public bool IsRegistered; }
        // For maximum AOT simplicity and zero dynamic reflection issues on Mono interpreter, we generate direct CIL checks in:
        // bool IsLoweredTarget(MethodBase method)
        // bool Register(MethodBase target, Delegate manipulator)
        // bool Unregister(MethodBase target, Delegate manipulator)
        // void ClearModHooks(Assembly modAssembly)
        // void ClearAll()

        // 1. bool IsLoweredTarget(MethodBase method)
        var isLoweredMethod = new MethodDefinition("IsLoweredTarget",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            boolRef);
        isLoweredMethod.Parameters.Add(new ParameterDefinition("method", ParameterAttributes.None, methodBaseRef));
        regType.Methods.Add(isLoweredMethod);

        var ilIsLow = isLoweredMethod.Body.GetILProcessor();
        var trueLabel = ilIsLow.Create(OpCodes.Ldc_I4_1);
        var falseLabel = ilIsLow.Create(OpCodes.Ldc_I4_0);

        var getMethodNameRef = new MethodReference("get_Name", stringRef, methodBaseRef) { HasThis = true };
        var stringEqRef = hooksModule.ImportReference(
            new MethodReference("op_Equality", boolRef, stringRef)
            {
                Parameters = { new ParameterDefinition(stringRef), new ParameterDefinition(stringRef) }
            });

        var nullLabel = ilIsLow.Create(OpCodes.Ldc_I4_0);
        var startCheck = ilIsLow.Create(OpCodes.Ldarg_0);

        ilIsLow.Append(ilIsLow.Create(OpCodes.Ldarg_0));
        ilIsLow.Append(ilIsLow.Create(OpCodes.Brtrue_S, startCheck));
        ilIsLow.Append(nullLabel);
        ilIsLow.Append(ilIsLow.Create(OpCodes.Ret));

        ilIsLow.Append(startCheck);
        ilIsLow.Append(ilIsLow.Create(OpCodes.Callvirt, getMethodNameRef));

        // Fast-reject gate only: matches on the bare method name. Register does the exact
        // name + declaring-type + manipulator-identity checks, so a superset here is sound.
        var distinctTargetNames = specs.Select(s => s.ReflectionTargetName).Distinct().ToList();
        for (int i = 0; i < distinctTargetNames.Count; i++)
        {
            string tName = distinctTargetNames[i];
            ilIsLow.Append(ilIsLow.Create(OpCodes.Dup));
            ilIsLow.Append(ilIsLow.Create(OpCodes.Ldstr, tName));
            ilIsLow.Append(ilIsLow.Create(OpCodes.Call, stringEqRef));
            var nextCheck = ilIsLow.Create(OpCodes.Nop);
            ilIsLow.Append(ilIsLow.Create(OpCodes.Brfalse_S, nextCheck));
            ilIsLow.Append(ilIsLow.Create(OpCodes.Pop)); // pop duped name
            ilIsLow.Append(ilIsLow.Create(OpCodes.Ldc_I4_1));
            ilIsLow.Append(ilIsLow.Create(OpCodes.Ret));
            ilIsLow.Append(nextCheck);
        }
        ilIsLow.Append(ilIsLow.Create(OpCodes.Pop)); // pop name
        ilIsLow.Append(ilIsLow.Create(OpCodes.Ldc_I4_0));
        ilIsLow.Append(ilIsLow.Create(OpCodes.Ret));

        // Helper: MethodInfo UnpackManipulator(Delegate manipulator)
        var unpackMethod = new MethodDefinition("UnpackManipulator",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            hooksModule.ImportReference(typeof(MethodInfo)));
        unpackMethod.Parameters.Add(new ParameterDefinition("manipulator", ParameterAttributes.None, hooksModule.ImportReference(typeof(Delegate))));
        regType.Methods.Add(unpackMethod);
        BuildUnpackManipulatorBody(unpackMethod, hooksAsm);

        // 2. void Register(MethodBase target, Delegate manipulator)
        var registerMethod = new MethodDefinition("Register",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            voidRef);
        registerMethod.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, methodBaseRef));
        registerMethod.Parameters.Add(new ParameterDefinition("manipulator", ParameterAttributes.None, delegateRef));
        regType.Methods.Add(registerMethod);

        BuildRegisterBody(registerMethod, hooksAsm, specs, targets, unpackMethod);

        // 3. void Unregister(MethodBase target, Delegate manipulator)
        var unregisterMethod = new MethodDefinition("Unregister",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            voidRef);
        unregisterMethod.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, methodBaseRef));
        unregisterMethod.Parameters.Add(new ParameterDefinition("manipulator", ParameterAttributes.None, delegateRef));
        regType.Methods.Add(unregisterMethod);

        BuildUnregisterBody(unregisterMethod, hooksAsm, specs, targets, unpackMethod);

        // 4. void ClearModHooks(Assembly modAssembly)
        var clearModMethod = new MethodDefinition("ClearModHooks",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            voidRef);
        clearModMethod.Parameters.Add(new ParameterDefinition("modAssembly", ParameterAttributes.None, assemblyRef));
        regType.Methods.Add(clearModMethod);

        BuildClearModBody(clearModMethod, hooksAsm, specs, targets);

        // 5. void ClearAll()
        var clearAllMethod = new MethodDefinition("ClearAll",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            voidRef);
        regType.Methods.Add(clearAllMethod);

        BuildClearAllBody(clearAllMethod, hooksAsm, specs, targets);
    }

    private static void BuildUnpackManipulatorBody(MethodDefinition unpackMethod, AssemblyDefinition hooksAsm)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var il = unpackMethod.Body.GetILProcessor();

        var delegateRef = hooksModule.ImportReference(typeof(Delegate));
        var objectRef = hooksModule.TypeSystem.Object;
        var methodInfoRef = hooksModule.ImportReference(typeof(MethodInfo));
        var typeRef = hooksModule.ImportReference(typeof(Type));
        var fieldInfoRef = hooksModule.ImportReference(typeof(FieldInfo));
        var getMethodRef = hooksModule.ImportReference(typeof(Delegate).GetProperty("Method").GetGetMethod());
        var getTargetRef = hooksModule.ImportReference(typeof(Delegate).GetProperty("Target").GetGetMethod());
        var getTypeRef = hooksModule.ImportReference(typeof(object).GetMethod("GetType", Type.EmptyTypes));
        var getFieldsRef = hooksModule.ImportReference(typeof(Type).GetMethod("GetFields", new[] { typeof(BindingFlags) }));
        var getValueRef = hooksModule.ImportReference(typeof(FieldInfo).GetMethod("GetValue", new[] { typeof(object) }));

        unpackMethod.Body.Variables.Add(new VariableDefinition(methodInfoRef)); // 0: resultMethod
        unpackMethod.Body.Variables.Add(new VariableDefinition(objectRef));     // 1: target
        unpackMethod.Body.Variables.Add(new VariableDefinition(typeRef));       // 2: targetType
        unpackMethod.Body.Variables.Add(new VariableDefinition(new ArrayType(fieldInfoRef))); // 3: fields
        unpackMethod.Body.Variables.Add(new VariableDefinition(hooksModule.TypeSystem.Int32)); // 4: i
        unpackMethod.Body.Variables.Add(new VariableDefinition(fieldInfoRef));  // 5: field
        unpackMethod.Body.Variables.Add(new VariableDefinition(objectRef));     // 6: val
        unpackMethod.Body.InitLocals = true;
        unpackMethod.Body.MaxStackSize = 8;
        // resultMethod = manipulator.Method;
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getMethodRef));
        il.Append(il.Create(OpCodes.Stloc_0));

        // target = manipulator.Target; if (target == null) return resultMethod;
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getTargetRef));
        il.Append(il.Create(OpCodes.Stloc_1));
        var retDefault = il.Create(OpCodes.Ldloc_0);
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Brfalse, retDefault));

        // Check if target is itself a ManagedILEdit
        var targetIsEdit = il.Create(OpCodes.Nop);
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(Type).GetProperty("FullName").GetGetMethod())));
        il.Append(il.Create(OpCodes.Ldstr, "Luminance.Core.Hooking.ManagedILEdit"));
        il.Append(il.Create(OpCodes.Call, hooksModule.ImportReference(typeof(string).GetMethod("op_Equality", new[] { typeof(string), typeof(string) }))));
        var checkFields = il.Create(OpCodes.Nop);
        il.Append(il.Create(OpCodes.Brfalse_S, checkFields));

        // Target is ManagedILEdit: get EditingFunction.Method
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Ldstr, "EditingFunction"));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(Type).GetMethod("GetProperty", new[] { typeof(string) }))));
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(PropertyInfo).GetMethod("GetValue", new[] { typeof(object), typeof(object[]) }))));
        il.Append(il.Create(OpCodes.Castclass, delegateRef));
        il.Append(il.Create(OpCodes.Callvirt, getMethodRef));
        il.Append(il.Create(OpCodes.Ret));

        // Otherwise inspect closure fields:
        il.Append(checkFields);
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Ldc_I4, 60)); // BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
        il.Append(il.Create(OpCodes.Callvirt, getFieldsRef));
        il.Append(il.Create(OpCodes.Stloc_3));

        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, unpackMethod.Body.Variables[4]));

        var loopCheck = il.Create(OpCodes.Nop);
        var loopStart = il.Create(OpCodes.Nop);
        il.Append(il.Create(OpCodes.Br, loopCheck));

        il.Append(loopStart);
        il.Append(il.Create(OpCodes.Ldloc_3));
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[4]));
        il.Append(il.Create(OpCodes.Ldelem_Ref));
        il.Append(il.Create(OpCodes.Stloc, unpackMethod.Body.Variables[5]));

        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[5]));
        il.Append(il.Create(OpCodes.Ldloc_1));
        il.Append(il.Create(OpCodes.Callvirt, getValueRef));
        il.Append(il.Create(OpCodes.Stloc, unpackMethod.Body.Variables[6]));

        var nextIter = il.Create(OpCodes.Nop);
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[6]));
        il.Append(il.Create(OpCodes.Brfalse_S, nextIter));

        // Check if val.GetType().FullName == "Luminance.Core.Hooking.ManagedILEdit"
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[6]));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(Type).GetProperty("FullName").GetGetMethod())));
        il.Append(il.Create(OpCodes.Ldstr, "Luminance.Core.Hooking.ManagedILEdit"));
        il.Append(il.Create(OpCodes.Call, hooksModule.ImportReference(typeof(string).GetMethod("op_Equality", new[] { typeof(string), typeof(string) }))));
        il.Append(il.Create(OpCodes.Brfalse_S, nextIter));

        // Extract EditingFunction.Method
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[6]));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Ldstr, "EditingFunction"));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(Type).GetMethod("GetProperty", new[] { typeof(string) }))));
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[6]));
        il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Callvirt, hooksModule.ImportReference(typeof(PropertyInfo).GetMethod("GetValue", new[] { typeof(object), typeof(object[]) }))));
        il.Append(il.Create(OpCodes.Castclass, delegateRef));
        il.Append(il.Create(OpCodes.Callvirt, getMethodRef));
        il.Append(il.Create(OpCodes.Ret));

        il.Append(nextIter);
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[4]));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, unpackMethod.Body.Variables[4]));

        il.Append(loopCheck);
        il.Append(il.Create(OpCodes.Ldloc, unpackMethod.Body.Variables[4]));
        il.Append(il.Create(OpCodes.Ldloc_3));
        il.Append(il.Create(OpCodes.Ldlen));
        il.Append(il.Create(OpCodes.Conv_I4));
        il.Append(il.Create(OpCodes.Blt, loopStart));

        il.Append(retDefault);
        il.Append(il.Create(OpCodes.Ret));
    }

    private static void BuildRegisterBody(
        MethodDefinition regMethod,
        AssemblyDefinition hooksAsm,
        List<LoweredEditSpec> specs,
        List<IGrouping<string, LoweredEditSpec>> targets,
        MethodDefinition unpackMethod)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var il = regMethod.Body.GetILProcessor();

        var methodBaseRef = new TypeReference("System.Reflection", "MethodBase", hooksModule, sysRuntimeAsm);
        var delegateRef = new TypeReference("System", "Delegate", hooksModule, sysRuntimeAsm);
        var typeRef = new TypeReference("System", "Type", hooksModule, sysRuntimeAsm);
        var moduleRef = new TypeReference("System.Reflection", "Module", hooksModule, sysRuntimeAsm);
        var guidRef = hooksModule.ImportReference(typeof(Guid));
        var stringRef = hooksModule.TypeSystem.String;
        var boolRef = hooksModule.TypeSystem.Boolean;

        var getMethodNameRef = new MethodReference("get_Name", stringRef, methodBaseRef) { HasThis = true };
        var getDelegateMethodRef = new MethodReference("get_Method", new TypeReference("System.Reflection", "MethodInfo", hooksModule, sysRuntimeAsm), delegateRef) { HasThis = true };
        var getDeclaringTypeRef = new MethodReference("get_DeclaringType", typeRef, methodBaseRef) { HasThis = true };
        var getTypeFullNameRef = new MethodReference("get_FullName", stringRef, typeRef) { HasThis = true };
        var getModuleRef = new MethodReference("get_Module", moduleRef, typeRef) { HasThis = true };
        var getMvidRef = new MethodReference("get_ModuleVersionId", guidRef, moduleRef) { HasThis = true };
        var guidToStringRef = hooksModule.ImportReference(typeof(Guid).GetMethod("ToString", Type.EmptyTypes));
        var getAssemblyRef = new MethodReference("get_Assembly", new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeAsm), typeRef) { HasThis = true };
        var stringEqRef = hooksModule.ImportReference(
            new MethodReference("op_Equality", boolRef, stringRef)
            {
                Parameters = { new ParameterDefinition(stringRef), new ParameterDefinition(stringRef) }
            });

        var notSupportedCtor = hooksModule.ImportReference(
            new MethodReference(".ctor", hooksModule.TypeSystem.Void,
                new TypeReference("System", "NotSupportedException", hooksModule, sysRuntimeAsm))
            {
                HasThis = true,
                Parameters = { new ParameterDefinition(stringRef) }
            });

        var stringConcatRef = hooksModule.ImportReference(
            typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) }));

        // Locals:
        // 0: string targetName
        // 1: string manipDeclTypeName
        // 2: string manipMethodName
        // 3: string manipMvid
        // 4: Assembly manipAssembly
        regMethod.Body.Variables.Add(new VariableDefinition(stringRef));
        regMethod.Body.Variables.Add(new VariableDefinition(stringRef));
        regMethod.Body.Variables.Add(new VariableDefinition(stringRef));
        regMethod.Body.Variables.Add(new VariableDefinition(stringRef));
        regMethod.Body.Variables.Add(new VariableDefinition(new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeAsm)));
        regMethod.Body.InitLocals = true;

        var checkTargetNull = il.Create(OpCodes.Ldarg_0);
        il.Append(checkTargetNull);
        var notLoweredLabel = il.Create(OpCodes.Nop);
        il.Append(il.Create(OpCodes.Brfalse, notLoweredLabel));

        var checkManipNull = il.Create(OpCodes.Ldarg_1);
        il.Append(checkManipNull);
        il.Append(il.Create(OpCodes.Brfalse, notLoweredLabel));

        // targetName = target.Name
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getMethodNameRef));
        il.Append(il.Create(OpCodes.Stloc_0));

        // MethodInfo dMethod = UnpackManipulator(manipulator)
        // manipDeclTypeName = dMethod.DeclaringType.FullName
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Call, unpackMethod));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Callvirt, getDeclaringTypeRef));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Callvirt, getTypeFullNameRef));
        il.Append(il.Create(OpCodes.Stloc_1));

        // manipAssembly = dMethod.DeclaringType.Assembly
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Callvirt, getAssemblyRef));
        il.Append(il.Create(OpCodes.Stloc, regMethod.Body.Variables[4]));
        // manipMvid = dMethod.DeclaringType.Module.ModuleVersionId.ToString()
        il.Append(il.Create(OpCodes.Callvirt, getModuleRef));
        var mvidBox = new VariableDefinition(guidRef);
        regMethod.Body.Variables.Add(mvidBox);
        il.Append(il.Create(OpCodes.Callvirt, getMvidRef));
        il.Append(il.Create(OpCodes.Stloc, mvidBox));
        il.Append(il.Create(OpCodes.Ldloca, mvidBox));
        il.Append(il.Create(OpCodes.Call, guidToStringRef));
        il.Append(il.Create(OpCodes.Stloc_3));

        // manipMethodName = dMethod.Name
        il.Append(il.Create(OpCodes.Callvirt, getMethodNameRef));
        il.Append(il.Create(OpCodes.Stloc_2));

        var endLabel = il.Create(OpCodes.Ret);
        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);

        // Generate dispatch per spec
        foreach (var spec in specs)
        {
            var nextSpecLabel = il.Create(OpCodes.Nop);

            // Check targetName == spec.TargetMethod and declaring type (same bare names exist on
            // different types, e.g. two .ctor hooks); selector fields use the qualified key.
            // Reflection reports constructors as ".ctor"/".cctor", so compare metadata names.
            il.Append(il.Create(OpCodes.Ldloc_0));
            il.Append(il.Create(OpCodes.Ldstr, spec.ReflectionTargetName));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextSpecLabel));

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, getDeclaringTypeRef));
            il.Append(il.Create(OpCodes.Callvirt, getTypeFullNameRef));
            il.Append(il.Create(OpCodes.Ldstr, spec.TargetType));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextSpecLabel));

            // Check manipDeclTypeName == spec.ManipulatorDeclaringType
            il.Append(il.Create(OpCodes.Ldloc_1));
            il.Append(il.Create(OpCodes.Ldstr, spec.ManipulatorDeclaringType));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextSpecLabel));

            // Check manipMethodName == spec.ManipulatorMethodName
            il.Append(il.Create(OpCodes.Ldloc_2));
            il.Append(il.Create(OpCodes.Ldstr, spec.ManipulatorMethodName));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextSpecLabel));

            // Check manipMvid == spec.ModMvid
            il.Append(il.Create(OpCodes.Ldloc_3));
            il.Append(il.Create(OpCodes.Ldstr, spec.ModMvid));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextSpecLabel));

            // Matched! Bind slots per their rules
            foreach (var rule in spec.SlotRules)
            {
                var slotField = slotsType.Fields.First(f => f.Name == rule.SlotName);

                if (rule.Kind == "StaticMethod")
                {
                    // Slot = (DelegateType)Delegate.CreateDelegate(typeof(DelegateType), manipAssembly.GetType(DeclaringType).GetMethod(MethodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    // Emit reflection lookup and bind
                    EmitBindStaticDelegateSlot(il, hooksAsm, slotField, rule, regMethod.Body.Variables[4]);
                }
                else if (rule.Kind == "DisplayClass")
                {
                    // Re-materialize the display class over the build-time capture snapshot, then
                    // bind the slot delegate to (display instance, cell method).
                    EmitBindDisplayClassSlot(il, hooksAsm, slotField, rule, regMethod.Body.Variables[4]);
                }
                else if (rule.Kind == "StatelessClosure")
                {
                    // Slot = (DelegateType)Delegate.CreateDelegate(typeof(DelegateType),
                    //     Activator.CreateInstance(manipAssembly.GetType(DeclaringType)),
                    //     manipAssembly.GetType(DeclaringType).GetMethod(MethodName, 60))
                    // The declaring type was proven to have no instance fields at lower time, so a
                    // fresh instance is behaviorally identical to the singleton the mod bound.
                    EmitBindStatelessClosureSlot(il, hooksAsm, slotField, rule, regMethod.Body.Variables[4]);
                }
                else
                {
                    throw new NotSupportedException($"Slot {rule.SlotName} has unknown kind {rule.Kind}. Fail closed.");
                }
            }

            // Increment RegisteredCount_<TargetMethod>
            var countField = slotsType.Fields.First(f => f.Name == "RegisteredCount_" + spec.TargetFieldKey);
            il.Append(il.Create(OpCodes.Ldsfld, countField));
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Add));
            il.Append(il.Create(OpCodes.Stsfld, countField));

            // Check if all expected edits for TargetMethod are registered
            int expectedCount = targets.First(t => t.Key == spec.TargetFieldKey).Count();
            var activeField = slotsType.Fields.First(f => f.Name == "IsActive_" + spec.TargetFieldKey);

            il.Append(il.Create(OpCodes.Ldsfld, countField));
            il.Append(il.Create(OpCodes.Ldc_I4, expectedCount));
            var notAllLabel = il.Create(OpCodes.Nop);
            il.Append(il.Create(OpCodes.Blt_S, notAllLabel));

            // IsActive = true
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Stsfld, activeField));

            il.Append(notAllLabel);
            il.Append(il.Create(OpCodes.Ret));

            il.Append(nextSpecLabel);
        }

        // If no spec matched: throw NotSupportedException
        il.Append(notLoweredLabel);
        il.Append(il.Create(OpCodes.Ldstr, "Runtime ILHook registration rejected: target method or manipulator identity mismatch. Target: "));
        il.Append(il.Create(OpCodes.Ldarg_0));
        var methodToStringRef = new MethodReference("ToString", stringRef, methodBaseRef) { HasThis = true };
        il.Append(il.Create(OpCodes.Callvirt, methodToStringRef));
        il.Append(il.Create(OpCodes.Call, stringConcatRef));
        il.Append(il.Create(OpCodes.Ldstr, ", Manipulator: "));
        il.Append(il.Create(OpCodes.Call, stringConcatRef));
        il.Append(il.Create(OpCodes.Ldarg_1));
        var objToStringRef = new MethodReference("ToString", stringRef, hooksModule.TypeSystem.Object) { HasThis = true };
        il.Append(il.Create(OpCodes.Callvirt, objToStringRef));
        il.Append(il.Create(OpCodes.Call, stringConcatRef));
        il.Append(il.Create(OpCodes.Newobj, notSupportedCtor));
        il.Append(il.Create(OpCodes.Throw));
    }

    private static void EmitBindStaticDelegateSlot(
        ILProcessor il,
        AssemblyDefinition hooksAsm,
        FieldDefinition slotField,
        SlotBindingRule rule,
        VariableDefinition manipAsmVar)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");

        var assemblyRef = new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeAsm);
        var typeRef = new TypeReference("System", "Type", hooksModule, sysRuntimeAsm);
        var methodInfoRef = new TypeReference("System.Reflection", "MethodInfo", hooksModule, sysRuntimeAsm);
        var delegateRef = new TypeReference("System", "Delegate", hooksModule, sysRuntimeAsm);
        var intRef = hooksModule.TypeSystem.Int32;
        var stringRef = hooksModule.TypeSystem.String;

        var getTypeRef = hooksModule.ImportReference(typeof(Assembly).GetMethod("GetType", new[] { typeof(string) }));
        var getMethodRef = hooksModule.ImportReference(typeof(Type).GetMethod("GetMethod", new[] { typeof(string), typeof(BindingFlags) }));
        var createDelegateRef = hooksModule.ImportReference(typeof(Delegate).GetMethod("CreateDelegate", new[] { typeof(Type), typeof(MethodInfo) }));

        var getTypeFromHandleRef = hooksModule.ImportReference(
            typeof(Type).GetMethod("GetTypeFromHandle", new[] { typeof(RuntimeTypeHandle) }));

        // typeof(DelegateType)
        il.Append(il.Create(OpCodes.Ldtoken, slotField.FieldType));
        il.Append(il.Create(OpCodes.Call, getTypeFromHandleRef));

        // manipAsm.GetType(DeclaringType)
        il.Append(il.Create(OpCodes.Ldloc, manipAsmVar));
        il.Append(il.Create(OpCodes.Ldstr, rule.DeclaringType));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));

        // .GetMethod(MethodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) -> 4 | 8 | 32 = 44 (0x2c) or 60 (0x3c)
        il.Append(il.Create(OpCodes.Ldstr, rule.MethodName));
        il.Append(il.Create(OpCodes.Ldc_I4, 60)); // Public | NonPublic | Static | Instance
        il.Append(il.Create(OpCodes.Callvirt, getMethodRef));

        // Delegate.CreateDelegate(typeof(DelegateType), methodInfo)
        il.Append(il.Create(OpCodes.Call, createDelegateRef));
        il.Append(il.Create(OpCodes.Castclass, slotField.FieldType));

        // stsfld slotField
        il.Append(il.Create(OpCodes.Stsfld, slotField));
    }

    private static void EmitBindStatelessClosureSlot(
        ILProcessor il,
        AssemblyDefinition hooksAsm,
        FieldDefinition slotField,
        SlotBindingRule rule,
        VariableDefinition manipAsmVar)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");

        var assemblyRef = new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeAsm);
        var typeRef = new TypeReference("System", "Type", hooksModule, sysRuntimeAsm);
        var methodInfoRef = new TypeReference("System.Reflection", "MethodInfo", hooksModule, sysRuntimeAsm);

        var getTypeRef = hooksModule.ImportReference(typeof(Assembly).GetMethod("GetType", new[] { typeof(string) }));
        var getMethodRef = hooksModule.ImportReference(typeof(Type).GetMethod("GetMethod", new[] { typeof(string), typeof(BindingFlags) }));
        var createDelegateRef = hooksModule.ImportReference(
            typeof(Delegate).GetMethod("CreateDelegate", new[] { typeof(Type), typeof(object), typeof(MethodInfo) }));
        var createInstanceRef = hooksModule.ImportReference(
            typeof(Activator).GetMethod("CreateInstance", new[] { typeof(Type) }));
        var getTypeFromHandleRef = hooksModule.ImportReference(
            typeof(Type).GetMethod("GetTypeFromHandle", new[] { typeof(RuntimeTypeHandle) }));

        // typeof(DelegateType)
        il.Append(il.Create(OpCodes.Ldtoken, slotField.FieldType));
        il.Append(il.Create(OpCodes.Call, getTypeFromHandleRef));

        // target = Activator.CreateInstance(manipAsm.GetType(DeclaringType))
        il.Append(il.Create(OpCodes.Ldloc, manipAsmVar));
        il.Append(il.Create(OpCodes.Ldstr, rule.DeclaringType));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Call, createInstanceRef));

        // method = manipAsm.GetType(DeclaringType).GetMethod(MethodName, 60)
        il.Append(il.Create(OpCodes.Ldloc, manipAsmVar));
        il.Append(il.Create(OpCodes.Ldstr, rule.DeclaringType));
        il.Append(il.Create(OpCodes.Callvirt, getTypeRef));
        il.Append(il.Create(OpCodes.Ldstr, rule.MethodName));
        il.Append(il.Create(OpCodes.Ldc_I4, 60)); // Public | NonPublic | Static | Instance
        il.Append(il.Create(OpCodes.Callvirt, getMethodRef));

        // (DelegateType)Delegate.CreateDelegate(type, target, method)
        il.Append(il.Create(OpCodes.Call, createDelegateRef));
        il.Append(il.Create(OpCodes.Castclass, slotField.FieldType));
        il.Append(il.Create(OpCodes.Stsfld, slotField));
    }

    // Emitted runtime rebuild of a closure display class. The build-time capture snapshot is
    // constants / null / closures over fieldless holders, so the class is reconstructible with
    // reflection: Assembly.GetType(+MakeGenericType) -> Activator.CreateInstance -> SetField for
    // each capture -> Delegate.CreateDelegate. Same reflection surface the other slot binders use.
    private static void EmitBindDisplayClassSlot(
        ILProcessor il,
        AssemblyDefinition hooksAsm,
        FieldDefinition slotField,
        SlotBindingRule rule,
        VariableDefinition manipAsmVar)
    {
        var ctx = new CaptureEmitContext(hooksAsm, il, manipAsmVar);

        // displayType
        ctx.EmitClosedTypePush(rule.DisplayType, rule.DisplayGenericArgs);
        var displayTypeVar = ctx.NewLocal(hooksAsm.MainModule.TypeSystem.Object, "displayType");
        il.Append(il.Create(OpCodes.Stloc, displayTypeVar));

        // display = Activator.CreateInstance(displayType)
        il.Append(il.Create(OpCodes.Ldloc, displayTypeVar));
        il.Append(il.Create(OpCodes.Call, ctx.CreateInstance));
        var displayObjVar = ctx.NewLocal(hooksAsm.MainModule.TypeSystem.Object, "displayObj");
        il.Append(il.Create(OpCodes.Stloc, displayObjVar));

        // each capture: displayType.GetField(name, 60).SetValue(display, <rebuilt value>)
        foreach (var capture in rule.Captures)
            ctx.EmitFieldSet(displayTypeVar, displayObjVar, capture);

        // slot = (DelegateType)Delegate.CreateDelegate(typeof(DelegateType), display,
        //     displayType.GetMethod(rule.MethodName, 60))
        il.Append(il.Create(OpCodes.Ldtoken, slotField.FieldType));
        il.Append(il.Create(OpCodes.Call, ctx.GetTypeFromHandle));
        il.Append(il.Create(OpCodes.Ldloc, displayObjVar));
        EmitClosedTypeMethodLookup(il, ctx, displayTypeVar, rule.MethodName);
        il.Append(il.Create(OpCodes.Call, ctx.CreateDelegateTarget));
        il.Append(il.Create(OpCodes.Castclass, slotField.FieldType));
        il.Append(il.Create(OpCodes.Stsfld, slotField));
    }

    private static void EmitClosedTypeMethodLookup(ILProcessor il, CaptureEmitContext ctx, VariableDefinition typeVar, string methodName)
    {
        il.Append(il.Create(OpCodes.Ldloc, typeVar));
        il.Append(il.Create(OpCodes.Ldstr, methodName));
        il.Append(il.Create(OpCodes.Ldc_I4, 60)); // Public|NonPublic|Instance|Static
        il.Append(il.Create(OpCodes.Callvirt, ctx.GetMethod));
    }

    // Reflection handles and locals shared by the capture-rebuild emitters.
    private sealed class CaptureEmitContext
    {
        public readonly ModuleDefinition Module;
        public readonly ILProcessor Il;
        public readonly VariableDefinition ManipAsmVar;
        public readonly MethodReference GetTypeFromHandle;
        public readonly MethodReference MakeGenericType;
        public readonly MethodReference CreateInstance;
        public readonly MethodReference GetType;
        public readonly MethodReference GetMethod;
        public readonly MethodReference GetField;
        public readonly MethodReference SetValue;
        public readonly MethodReference CreateDelegateTarget;
        public readonly TypeReference TypeRef;
        public readonly TypeReference DelegateRef;
        private readonly MethodDefinition ownerMethod;
        private int nextVar = -1;

        public CaptureEmitContext(AssemblyDefinition hooksAsm, ILProcessor il, VariableDefinition manipAsmVar)
        {
            Module = hooksAsm.MainModule;
            Il = il;
            ManipAsmVar = manipAsmVar;
            ownerMethod = il.Body.Method;
            TypeRef = Module.ImportReference(typeof(Type));
            DelegateRef = Module.ImportReference(typeof(Delegate));
            GetTypeFromHandle = Module.ImportReference(typeof(Type).GetMethod("GetTypeFromHandle", new[] { typeof(RuntimeTypeHandle) }));
            MakeGenericType = Module.ImportReference(typeof(Type).GetMethod("MakeGenericType", new[] { typeof(Type[]) }));
            CreateInstance = Module.ImportReference(typeof(Activator).GetMethod("CreateInstance", new[] { typeof(Type) }));
            GetType = Module.ImportReference(typeof(Assembly).GetMethod("GetType", new[] { typeof(string) }));
            GetMethod = Module.ImportReference(typeof(Type).GetMethod("GetMethod", new[] { typeof(string), typeof(BindingFlags) }));
            GetField = Module.ImportReference(typeof(Type).GetMethod("GetField", new[] { typeof(string), typeof(BindingFlags) }));
            SetValue = Module.ImportReference(typeof(FieldInfo).GetMethod("SetValue", new[] { typeof(object), typeof(object) }));
            CreateDelegateTarget = Module.ImportReference(typeof(Delegate).GetMethod("CreateDelegate", new[] { typeof(Type), typeof(object), typeof(MethodInfo) }));
        }

        public VariableDefinition NewLocal(TypeReference type, string name)
        {
            var v = new VariableDefinition(type);
            ownerMethod.Body.Variables.Add(v);
            nextVar = ownerMethod.Body.Variables.Count - 1;
            return v;
        }

        // Push the Type for `openName` (Assembly.GetType), closed over `args` when given.
        public void EmitClosedTypePush(string openName, List<Type> args)
        {
            Il.Append(Il.Create(OpCodes.Ldloc, ManipAsmVar));
            Il.Append(Il.Create(OpCodes.Ldstr, openName));
            Il.Append(Il.Create(OpCodes.Callvirt, GetType));
            if (args == null || args.Count == 0) return;
            Il.Append(Il.Create(OpCodes.Ldc_I4, args.Count));
            Il.Append(Il.Create(OpCodes.Newarr, TypeRef));
            for (int a = 0; a < args.Count; a++)
            {
                Il.Append(Il.Create(OpCodes.Dup));
                Il.Append(Il.Create(OpCodes.Ldc_I4, a));
                Il.Append(Il.Create(OpCodes.Ldtoken, Module.ImportReference(args[a])));
                Il.Append(Il.Create(OpCodes.Call, GetTypeFromHandle));
                Il.Append(Il.Create(OpCodes.Stelem_Ref));
            }
            Il.Append(Il.Create(OpCodes.Callvirt, MakeGenericType));
        }

        // typeVar.GetField(capture.FieldName, 60).SetValue(objVar, <rebuilt value>)
        public void EmitFieldSet(VariableDefinition typeVar, VariableDefinition objVar, CaptureBinding capture)
        {
            Il.Append(Il.Create(OpCodes.Ldloc, typeVar));
            Il.Append(Il.Create(OpCodes.Ldstr, capture.FieldName));
            Il.Append(Il.Create(OpCodes.Ldc_I4, 60));
            Il.Append(Il.Create(OpCodes.Callvirt, GetField));
            Il.Append(Il.Create(OpCodes.Ldloc, objVar));
            EmitValuePush(capture);
            Il.Append(Il.Create(OpCodes.Callvirt, SetValue));
        }

        public void EmitValuePush(CaptureBinding capture)
        {
            switch (capture.Kind)
            {
                case "Null":
                    Il.Append(Il.Create(OpCodes.Ldnull));
                    return;
                case "Constant":
                    EmitConstantPush(capture.Value);
                    return;
                case "StaticDelegate":
                case "StatelessClosure":
                case "NestedDisplay":
                    EmitDelegatePush(capture);
                    return;
                default:
                    throw new NotSupportedException($"Capture {capture.FieldName} has unknown kind {capture.Kind}. Fail closed.");
            }
        }

        private void EmitConstantPush(object value)
        {
            switch (value)
            {
                case bool b: Il.Append(Il.Create(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(bool)))); return;
                case byte v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(byte)))); return;
                case sbyte v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(sbyte)))); return;
                case short v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(short)))); return;
                case ushort v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(ushort)))); return;
                case int v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(int)))); return;
                case uint v: Il.Append(Il.Create(OpCodes.Ldc_I4, unchecked((int)v))); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(uint)))); return;
                case long v: Il.Append(Il.Create(OpCodes.Ldc_I8, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(long)))); return;
                case ulong v: Il.Append(Il.Create(OpCodes.Ldc_I8, unchecked((long)v))); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(ulong)))); return;
                case char v: Il.Append(Il.Create(OpCodes.Ldc_I4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(char)))); return;
                case float v: Il.Append(Il.Create(OpCodes.Ldc_R4, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(float)))); return;
                case double v: Il.Append(Il.Create(OpCodes.Ldc_R8, v)); Il.Append(Il.Create(OpCodes.Box, Module.ImportReference(typeof(double)))); return;
                case string s: Il.Append(Il.Create(OpCodes.Ldstr, s)); return;
                default:
                    throw new NotSupportedException($"Capture constant of type {value.GetType()} cannot be emitted. Fail closed.");
            }
        }

        // Push the rebuilt delegate: CreateDelegate(closed delegate type, target, method).
        public void EmitDelegatePush(CaptureBinding capture)
        {
            var holderTypeVar = NewLocal(TypeRef, "holderType");
            EmitClosedTypePush(capture.DeclaringType ?? capture.DisplayType, capture.GenericArgs ?? capture.DisplayGenericArgs);
            Il.Append(Il.Create(OpCodes.Stloc, holderTypeVar));

            // typeof(delegate type)
            Il.Append(Il.Create(OpCodes.Ldtoken, Module.ImportReference(capture.DelegateType)));
            Il.Append(Il.Create(OpCodes.Call, GetTypeFromHandle));

            // target
            if (capture.Kind == "StaticDelegate") Il.Append(Il.Create(OpCodes.Ldnull));
            else if (capture.Kind == "StatelessClosure")
            {
                Il.Append(Il.Create(OpCodes.Ldloc, holderTypeVar));
                Il.Append(Il.Create(OpCodes.Call, CreateInstance));
            }
            else EmitDisplayInstancePush(capture, holderTypeVar); // NestedDisplay

            // method
            Il.Append(Il.Create(OpCodes.Ldloc, holderTypeVar));
            Il.Append(Il.Create(OpCodes.Ldstr, capture.MethodName));
            Il.Append(Il.Create(OpCodes.Ldc_I4, 60));
            Il.Append(Il.Create(OpCodes.Callvirt, GetMethod));

            Il.Append(Il.Create(OpCodes.Call, CreateDelegateTarget));
        }

        // Push a rebuilt display instance for a nested display class (its type is already in `holderTypeVar`).
        private void EmitDisplayInstancePush(CaptureBinding capture, VariableDefinition holderTypeVar)
        {
            Il.Append(Il.Create(OpCodes.Ldloc, holderTypeVar));
            Il.Append(Il.Create(OpCodes.Call, CreateInstance));
            var objVar = NewLocal(Module.TypeSystem.Object, "nestedDisplay");
            Il.Append(Il.Create(OpCodes.Stloc, objVar));
            foreach (var sub in capture.Captures)
                EmitFieldSet(holderTypeVar, objVar, sub);
            Il.Append(Il.Create(OpCodes.Ldloc, objVar));
        }
    }

    private static void BuildUnregisterBody(
        MethodDefinition unregMethod,
        AssemblyDefinition hooksAsm,
        List<LoweredEditSpec> specs,
        List<IGrouping<string, LoweredEditSpec>> targets,
        MethodDefinition unpackMethod)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var il = unregMethod.Body.GetILProcessor();

        var methodBaseRef = new TypeReference("System.Reflection", "MethodBase", hooksModule, sysRuntimeAsm);
        var delegateRef = new TypeReference("System", "Delegate", hooksModule, sysRuntimeAsm);
        var typeRef = new TypeReference("System", "Type", hooksModule, sysRuntimeAsm);
        var stringRef = hooksModule.TypeSystem.String;
        var boolRef = hooksModule.TypeSystem.Boolean;

        var getMethodNameRef = new MethodReference("get_Name", stringRef, methodBaseRef) { HasThis = true };
        var getDelegateMethodRef = new MethodReference("get_Method", new TypeReference("System.Reflection", "MethodInfo", hooksModule, sysRuntimeAsm), delegateRef) { HasThis = true };
        var getDeclaringTypeRef = new MethodReference("get_DeclaringType", typeRef, methodBaseRef) { HasThis = true };
        var getTypeFullNameRef = new MethodReference("get_FullName", stringRef, typeRef) { HasThis = true };
        var stringEqRef = hooksModule.ImportReference(
            new MethodReference("op_Equality", boolRef, stringRef)
            {
                Parameters = { new ParameterDefinition(stringRef), new ParameterDefinition(stringRef) }
            });

        unregMethod.Body.Variables.Add(new VariableDefinition(stringRef)); // 0: targetName
        unregMethod.Body.Variables.Add(new VariableDefinition(stringRef)); // 1: manipDeclTypeName
        unregMethod.Body.Variables.Add(new VariableDefinition(stringRef)); // 2: manipMethodName
        unregMethod.Body.InitLocals = true;

        var retLabel = il.Create(OpCodes.Ret);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Brfalse, retLabel));
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Brfalse, retLabel));

        // targetName = target.Name
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getMethodNameRef));
        il.Append(il.Create(OpCodes.Stloc_0));

        // MethodInfo dMethod = UnpackManipulator(manipulator)
        il.Append(il.Create(OpCodes.Ldarg_1));
        il.Append(il.Create(OpCodes.Call, unpackMethod));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Callvirt, getDeclaringTypeRef));
        il.Append(il.Create(OpCodes.Callvirt, getTypeFullNameRef));
        il.Append(il.Create(OpCodes.Stloc_1));

        il.Append(il.Create(OpCodes.Callvirt, getMethodNameRef));
        il.Append(il.Create(OpCodes.Stloc_2));

        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);

        foreach (var spec in specs)
        {
            var nextLabel = il.Create(OpCodes.Nop);

            il.Append(il.Create(OpCodes.Ldloc_0));
            il.Append(il.Create(OpCodes.Ldstr, spec.ReflectionTargetName));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextLabel));

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, getDeclaringTypeRef));
            il.Append(il.Create(OpCodes.Callvirt, getTypeFullNameRef));
            il.Append(il.Create(OpCodes.Ldstr, spec.TargetType));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextLabel));

            il.Append(il.Create(OpCodes.Ldloc_1));
            il.Append(il.Create(OpCodes.Ldstr, spec.ManipulatorDeclaringType));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextLabel));

            il.Append(il.Create(OpCodes.Ldloc_2));
            il.Append(il.Create(OpCodes.Ldstr, spec.ManipulatorMethodName));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextLabel));

            // Deactivate selector and clear slots
            var activeField = slotsType.Fields.First(f => f.Name == "IsActive_" + spec.TargetFieldKey);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, activeField));

            var countField = slotsType.Fields.First(f => f.Name == "RegisteredCount_" + spec.TargetFieldKey);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, countField));

            foreach (var rule in spec.SlotRules)
            {
                var slotField = slotsType.Fields.First(f => f.Name == rule.SlotName);
                il.Append(il.Create(OpCodes.Ldnull));
                il.Append(il.Create(OpCodes.Stsfld, slotField));
            }

            il.Append(il.Create(OpCodes.Ret));
            il.Append(nextLabel);
        }

        il.Append(retLabel);
    }

    private static void BuildClearModBody(
        MethodDefinition clearModMethod,
        AssemblyDefinition hooksAsm,
        List<LoweredEditSpec> specs,
        List<IGrouping<string, LoweredEditSpec>> targets)
    {
        var hooksModule = hooksAsm.MainModule;
        var sysRuntimeAsm = hooksModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var il = clearModMethod.Body.GetILProcessor();

        var assemblyRef = new TypeReference("System.Reflection", "Assembly", hooksModule, sysRuntimeAsm);
        var moduleRef = new TypeReference("System.Reflection", "Module", hooksModule, sysRuntimeAsm);
        var guidRef = hooksModule.ImportReference(typeof(Guid));
        var stringRef = hooksModule.TypeSystem.String;
        var boolRef = hooksModule.TypeSystem.Boolean;

        var getManifestModuleRef = new MethodReference("get_ManifestModule", moduleRef, assemblyRef) { HasThis = true };
        var getMvidRef = new MethodReference("get_ModuleVersionId", guidRef, moduleRef) { HasThis = true };
        var guidToStringRef = new MethodReference("ToString", stringRef, guidRef) { HasThis = true };
        var stringEqRef = hooksModule.ImportReference(
            new MethodReference("op_Equality", boolRef, stringRef)
            {
                Parameters = { new ParameterDefinition(stringRef), new ParameterDefinition(stringRef) }
            });

        clearModMethod.Body.Variables.Add(new VariableDefinition(stringRef)); // 0: modMvid
        clearModMethod.Body.Variables.Add(new VariableDefinition(guidRef));   // 1: guidBox
        clearModMethod.Body.InitLocals = true;

        var retLabel = il.Create(OpCodes.Ret);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Brfalse, retLabel));

        // modMvid = modAssembly.ManifestModule.ModuleVersionId.ToString()
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, getManifestModuleRef));
        il.Append(il.Create(OpCodes.Callvirt, getMvidRef));
        il.Append(il.Create(OpCodes.Stloc_1));
        il.Append(il.Create(OpCodes.Ldloca, clearModMethod.Body.Variables[1]));
        il.Append(il.Create(OpCodes.Call, guidToStringRef));
        il.Append(il.Create(OpCodes.Stloc_0));

        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);

        foreach (var spec in specs)
        {
            var nextLabel = il.Create(OpCodes.Nop);

            il.Append(il.Create(OpCodes.Ldloc_0));
            il.Append(il.Create(OpCodes.Ldstr, spec.ModMvid));
            il.Append(il.Create(OpCodes.Call, stringEqRef));
            il.Append(il.Create(OpCodes.Brfalse, nextLabel));

            // Deactivate and clear
            var activeField = slotsType.Fields.First(f => f.Name == "IsActive_" + spec.TargetFieldKey);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, activeField));

            var countField = slotsType.Fields.First(f => f.Name == "RegisteredCount_" + spec.TargetFieldKey);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, countField));

            foreach (var rule in spec.SlotRules)
            {
                var slotField = slotsType.Fields.First(f => f.Name == rule.SlotName);
                il.Append(il.Create(OpCodes.Ldnull));
                il.Append(il.Create(OpCodes.Stsfld, slotField));
            }

            il.Append(nextLabel);
        }

        il.Append(retLabel);
    }

    private static void BuildClearAllBody(
        MethodDefinition clearAllMethod,
        AssemblyDefinition hooksAsm,
        List<LoweredEditSpec> specs,
        List<IGrouping<string, LoweredEditSpec>> targets)
    {
        var il = clearAllMethod.Body.GetILProcessor();
        var slotsType = GetOrCreateLoweredILSlotsType(hooksAsm);

        foreach (var target in targets)
        {
            var activeField = slotsType.Fields.First(f => f.Name == "IsActive_" + target.Key);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, activeField));

            var countField = slotsType.Fields.First(f => f.Name == "RegisteredCount_" + target.Key);
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stsfld, countField));
        }

        foreach (var spec in specs)
        {
            foreach (var rule in spec.SlotRules)
            {
                var slotField = slotsType.Fields.First(f => f.Name == rule.SlotName);
                il.Append(il.Create(OpCodes.Ldnull));
                il.Append(il.Create(OpCodes.Stsfld, slotField));
            }
        }

        il.Append(il.Create(OpCodes.Ret));
    }

    private static void PatchRuntimeDetour(AssemblyDefinition detourAsm, AssemblyDefinition patchedHooksAsm)
    {
        var regTypeDef = patchedHooksAsm.MainModule.GetType("TerrariaHooks.LoweredILRegistry")
            ?? throw new InvalidOperationException("LoweredILRegistry not found in patched TerrariaHooks!");

        var isLoweredDef = regTypeDef.Methods.First(m => m.Name == "IsLoweredTarget");
        var regDef = regTypeDef.Methods.First(m => m.Name == "Register");
        var unregDef = regTypeDef.Methods.First(m => m.Name == "Unregister");

        var isLoweredRef = detourAsm.MainModule.ImportReference(isLoweredDef);
        var regRef = detourAsm.MainModule.ImportReference(regDef);
        var unregRef = detourAsm.MainModule.ImportReference(unregDef);

        var sysRuntimeAsm = detourAsm.MainModule.AssemblyReferences.First(a => a.Name == "System.Runtime");
        var notSupportedCtor = detourAsm.MainModule.ImportReference(
            new MethodReference(".ctor", detourAsm.MainModule.TypeSystem.Void,
                new TypeReference("System", "NotSupportedException", detourAsm.MainModule, sysRuntimeAsm))
            {
                HasThis = true,
                Parameters = { new ParameterDefinition(detourAsm.MainModule.TypeSystem.String) }
            });

        // 1. ILHook never reaches MonoMod.Core. Stock constructors call DetourContext.GetDefaultFactory()
        //    and PlatformTriple.Current.GetIdentifiable(method), and build DetourManager state; on the
        //    Switch MonoMod.Core has no platform, so DetourFactory's type initializer throws before Apply
        //    runs (tmod20 hardware: Luminance's IL_Main.add_DoDraw). The lowered hook keeps only the
        //    target, manipulator and config; Apply/Undo drive LoweredILRegistry and an __applied flag.
        var ilHookType = detourAsm.MainModule.GetType("MonoMod.RuntimeDetour.ILHook");
        var module = detourAsm.MainModule;
        var appliedField = new FieldDefinition("__applied", FieldAttributes.Private, module.TypeSystem.Boolean);
        ilHookType.Fields.Add(appliedField);
        var methodField = ilHookType.Fields.Single(f => f.Name == "<Method>k__BackingField");
        var manipField = ilHookType.Fields.Single(f => f.Name == "<Manipulator>k__BackingField");
        var configField = ilHookType.Fields.Single(f => f.Name == "<Config>k__BackingField");
        var factoryField = ilHookType.Fields.Single(f => f.Name == "factory");
        var disposedField = ilHookType.Fields.Single(f => f.Name == "disposedValue");
        var checkDisposed = ilHookType.Methods.Single(m => m.Name == "CheckDisposed");
        var applyMethod = ilHookType.Methods.Single(m => m.Name == "Apply" && m.Parameters.Count == 0);
        var undoMethod = ilHookType.Methods.Single(m => m.Name == "Undo" && m.Parameters.Count == 0);
        var objectCtor = module.ImportReference(new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true });
        var argumentNullCtor = module.ImportReference(
            new MethodReference(".ctor", module.TypeSystem.Void,
                new TypeReference("System", "ArgumentNullException", module, sysRuntimeAsm))
            {
                HasThis = true,
                Parameters = { new ParameterDefinition(module.TypeSystem.String) }
            });

        void ResetBody(MethodDefinition method)
        {
            method.Body.Instructions.Clear();
            method.Body.Variables.Clear();
            method.Body.ExceptionHandlers.Clear();
            method.Body.InitLocals = true;
        }

        var getDefaultFactory = module.GetType("MonoMod.RuntimeDetour.DetourContext").Methods.Single(m => m.Name == "GetDefaultFactory");
        foreach (var ctor in ilHookType.Methods.Where(m => m.IsConstructor && !m.IsStatic))
            foreach (var instruction in ctor.Body.Instructions.Where(i => i.Operand is MethodReference m && m.FullName == getDefaultFactory.FullName).ToList())
            {
                instruction.OpCode = OpCodes.Ldnull;
                instruction.Operand = null;
            }

        var coreCtor = ilHookType.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 5
            && m.Parameters[2].ParameterType.FullName == "MonoMod.Core.IDetourFactory");
        ResetBody(coreCtor);
        var ilCtor = coreCtor.Body.GetILProcessor();
        ilCtor.Append(ilCtor.Create(OpCodes.Ldarg_0));
        ilCtor.Append(ilCtor.Create(OpCodes.Call, objectCtor));
        foreach (var (parameter, name) in new[] { (coreCtor.Parameters[0], "method"), (coreCtor.Parameters[1], "manipulator") })
        {
            var present = ilCtor.Create(OpCodes.Nop);
            ilCtor.Append(ilCtor.Create(OpCodes.Ldarg, parameter));
            ilCtor.Append(ilCtor.Create(OpCodes.Brtrue, present));
            ilCtor.Append(ilCtor.Create(OpCodes.Ldstr, name));
            ilCtor.Append(ilCtor.Create(OpCodes.Newobj, argumentNullCtor));
            ilCtor.Append(ilCtor.Create(OpCodes.Throw));
            ilCtor.Append(present);
        }
        foreach (var (parameter, field) in new[] { (coreCtor.Parameters[0], methodField), (coreCtor.Parameters[1], manipField),
                                                   (coreCtor.Parameters[2], factoryField), (coreCtor.Parameters[3], configField) })
        {
            ilCtor.Append(ilCtor.Create(OpCodes.Ldarg_0));
            ilCtor.Append(ilCtor.Create(OpCodes.Ldarg, parameter));
            ilCtor.Append(ilCtor.Create(OpCodes.Stfld, field));
        }
        var ctorDone = ilCtor.Create(OpCodes.Ret);
        ilCtor.Append(ilCtor.Create(OpCodes.Ldarg, coreCtor.Parameters[4]));
        ilCtor.Append(ilCtor.Create(OpCodes.Brfalse, ctorDone));
        ilCtor.Append(ilCtor.Create(OpCodes.Ldarg_0));
        ilCtor.Append(ilCtor.Create(OpCodes.Call, applyMethod));
        ilCtor.Append(ctorDone);

        // Apply: if disposed throw; if applied return; lowered target -> Register, applied = true;
        // otherwise NotSupportedException (fail closed, never MonoMod.Core).
        ResetBody(applyMethod);
        var ilApply = applyMethod.Body.GetILProcessor();
        var applyDone = ilApply.Create(OpCodes.Ret);
        var notLoweredApply = ilApply.Create(OpCodes.Ldstr,
            "Runtime ILHook on target method is unsupported on Nintendo Switch (no JIT). Target method must be lowered at build time.");
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Call, checkDisposed));
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Ldfld, appliedField));
        ilApply.Append(ilApply.Create(OpCodes.Brtrue, applyDone));
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Ldfld, methodField));
        ilApply.Append(ilApply.Create(OpCodes.Call, isLoweredRef));
        ilApply.Append(ilApply.Create(OpCodes.Brfalse, notLoweredApply));
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Ldfld, methodField));
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Ldfld, manipField));
        ilApply.Append(ilApply.Create(OpCodes.Call, regRef));
        ilApply.Append(ilApply.Create(OpCodes.Ldarg_0));
        ilApply.Append(ilApply.Create(OpCodes.Ldc_I4_1));
        ilApply.Append(ilApply.Create(OpCodes.Stfld, appliedField));
        ilApply.Append(ilApply.Create(OpCodes.Ret));
        ilApply.Append(notLoweredApply);
        ilApply.Append(ilApply.Create(OpCodes.Newobj, notSupportedCtor));
        ilApply.Append(ilApply.Create(OpCodes.Throw));
        ilApply.Append(applyDone);

        // Undo: only an applied hook unregisters, so repeated Undo/Dispose cannot unbalance the registry.
        ResetBody(undoMethod);
        var ilUndo = undoMethod.Body.GetILProcessor();
        var undoDone = ilUndo.Create(OpCodes.Ret);
        ilUndo.Append(ilUndo.Create(OpCodes.Ldarg_0));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldfld, appliedField));
        ilUndo.Append(ilUndo.Create(OpCodes.Brfalse, undoDone));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldarg_0));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldc_I4_0));
        ilUndo.Append(ilUndo.Create(OpCodes.Stfld, appliedField));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldarg_0));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldfld, methodField));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldarg_0));
        ilUndo.Append(ilUndo.Create(OpCodes.Ldfld, manipField));
        ilUndo.Append(ilUndo.Create(OpCodes.Call, unregRef));
        ilUndo.Append(undoDone);

        var isApplied = ilHookType.Methods.Single(m => m.Name == "get_IsApplied");
        ResetBody(isApplied);
        var ilIsApplied = isApplied.Body.GetILProcessor();
        ilIsApplied.Append(ilIsApplied.Create(OpCodes.Ldarg_0));
        ilIsApplied.Append(ilIsApplied.Create(OpCodes.Ldfld, appliedField));
        ilIsApplied.Append(ilIsApplied.Create(OpCodes.Ret));

        var hookInfo = ilHookType.Methods.Single(m => m.Name == "get_HookInfo");
        ResetBody(hookInfo);
        var ilHookInfo = hookInfo.Body.GetILProcessor();
        ilHookInfo.Append(ilHookInfo.Create(OpCodes.Ldstr, "ILHook.HookInfo is unavailable for build-time lowered IL hooks on Nintendo Switch."));
        ilHookInfo.Append(ilHookInfo.Create(OpCodes.Newobj, notSupportedCtor));
        ilHookInfo.Append(ilHookInfo.Create(OpCodes.Throw));

        // 3. Patch ILHookInfo.ApplyCore and UndoCore
        var hookInfoType = detourAsm.MainModule.GetType("MonoMod.RuntimeDetour.ILHookInfo");
        var detourBaseType = detourAsm.MainModule.GetType("MonoMod.RuntimeDetour.DetourBase");
        var getMethodMethod = detourBaseType.Methods.First(m => m.Name == "get_Method");
        var methodDetourInfoType = detourAsm.MainModule.GetType("MonoMod.RuntimeDetour.MethodDetourInfo");
        var getMethodBaseMethod = methodDetourInfoType.Methods.First(m => m.Name == "get_Method");

        var getManipMethod = hookInfoType.Methods.FirstOrDefault(m => m.Name.Contains("Manip"))
            ?? hookInfoType.Methods.First();

        var applyCore = hookInfoType.Methods.First(m => m.Name == "ApplyCore");
        applyCore.Body.Instructions.Clear();
        applyCore.Body.Variables.Clear();
        applyCore.Body.ExceptionHandlers.Clear();
        applyCore.Body.InitLocals = true;

        var ilApplyCore = applyCore.Body.GetILProcessor();
        var notLoweredCore = ilApplyCore.Create(OpCodes.Nop);

        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Ldarg_0));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Call, getMethodMethod));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Callvirt, getMethodBaseMethod));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Dup));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Call, isLoweredRef));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Brfalse, notLoweredCore));

        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Ldarg_0));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Call, getManipMethod));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Call, regRef));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Ret));

        ilApplyCore.Append(notLoweredCore);
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Pop));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Ldstr, "Runtime ILHook on target method is unsupported on Nintendo Switch (no JIT). Target method must be lowered at build time."));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Newobj, notSupportedCtor));
        ilApplyCore.Append(ilApplyCore.Create(OpCodes.Throw));

        var undoCore = hookInfoType.Methods.First(m => m.Name == "UndoCore");
        undoCore.Body.Instructions.Clear();
        undoCore.Body.Variables.Clear();
        undoCore.Body.ExceptionHandlers.Clear();
        undoCore.Body.InitLocals = true;

        var ilUndoCore = undoCore.Body.GetILProcessor();
        var retUndoCore = ilUndoCore.Create(OpCodes.Ret);

        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Ldarg_0));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Call, getMethodMethod));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Callvirt, getMethodBaseMethod));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Dup));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Call, isLoweredRef));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Brfalse, retUndoCore));

        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Ldarg_0));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Call, getManipMethod));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Call, unregRef));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Ret));

        ilUndoCore.Append(retUndoCore);
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Pop));
        ilUndoCore.Append(ilUndoCore.Create(OpCodes.Ret));

        // 4. Patch ILHook.Dispose(bool) and Finalize()
        var dispMethod = ilHookType.Methods.FirstOrDefault(m => m.Name == "Dispose" && m.Parameters.Count == 1);
        if (dispMethod != null)
        {
            dispMethod.Body.Instructions.Clear();
            dispMethod.Body.Variables.Clear();
            dispMethod.Body.ExceptionHandlers.Clear();
            dispMethod.Body.InitLocals = true;
            var ilDisp = dispMethod.Body.GetILProcessor();
            ilDisp.Append(ilDisp.Create(OpCodes.Ldarg_0));
            ilDisp.Append(ilDisp.Create(OpCodes.Call, undoMethod));
            ilDisp.Append(ilDisp.Create(OpCodes.Ldarg_0));
            ilDisp.Append(ilDisp.Create(OpCodes.Ldc_I4_1));
            ilDisp.Append(ilDisp.Create(OpCodes.Stfld, disposedField));
            ilDisp.Append(ilDisp.Create(OpCodes.Ret));
        }

        var finalizeMethod = ilHookType.Methods.FirstOrDefault(m => m.Name == "Finalize");
        if (finalizeMethod != null)
        {
            finalizeMethod.Body.Instructions.Clear();
            finalizeMethod.Body.Variables.Clear();
            finalizeMethod.Body.ExceptionHandlers.Clear();
            finalizeMethod.Body.InitLocals = true;
            var ilFin = finalizeMethod.Body.GetILProcessor();
            ilFin.Append(ilFin.Create(OpCodes.Ret));
        }

        // 5. Patch DetourManager.ManagedDetourState AddILHook and RemoveILHook
        var detManager = detourAsm.MainModule.GetType("MonoMod.RuntimeDetour.DetourManager");
        var mds = detManager.NestedTypes.FirstOrDefault(t => t.Name == "ManagedDetourState");
        if (mds != null)
        {
            var addILHook = mds.Methods.FirstOrDefault(m => m.Name == "AddILHook");
            if (addILHook != null)
            {
                addILHook.Body.Instructions.Clear();
                addILHook.Body.Variables.Clear();
                addILHook.Body.ExceptionHandlers.Clear();
                addILHook.Body.InitLocals = true;
                var ilAddIL = addILHook.Body.GetILProcessor();
                ilAddIL.Append(ilAddIL.Create(OpCodes.Ret));
            }

            var removeILHook = mds.Methods.FirstOrDefault(m => m.Name == "RemoveILHook");
            if (removeILHook != null)
            {
                removeILHook.Body.Instructions.Clear();
                removeILHook.Body.Variables.Clear();
                removeILHook.Body.ExceptionHandlers.Clear();
                removeILHook.Body.InitLocals = true;
                var ilRemIL = removeILHook.Body.GetILProcessor();
                ilRemIL.Append(ilRemIL.Create(OpCodes.Ret));
            }
        }

        Console.WriteLine("Patched MonoMod.RuntimeDetour ILHook, ILHookInfo, Dispose, Finalize, and DetourManager ILHook methods.");
    }

    private static Instruction LdargHelper(ILProcessor il, int index, ParameterDefinition p)
    {
        return index switch
        {
            0 => il.Create(OpCodes.Ldarg_0),
            1 => il.Create(OpCodes.Ldarg_1),
            2 => il.Create(OpCodes.Ldarg_2),
            3 => il.Create(OpCodes.Ldarg_3),
            _ => il.Create(OpCodes.Ldarg, p)
        };
    }

    private static MethodDefinition CloneMethodBody(MethodDefinition src, string newName, TypeDefinition targetType)
    {
        var dst = new MethodDefinition(
            newName,
            MethodAttributes.Private | (src.Attributes & MethodAttributes.Static) | MethodAttributes.HideBySig,
            src.ReturnType
        );

        foreach (var p in src.Parameters)
        {
            var newP = new ParameterDefinition(p.Name, p.Attributes, p.ParameterType);
            if (p.HasConstant) newP.Constant = p.Constant;
            dst.Parameters.Add(newP);
        }

        var srcBody = src.Body;
        var dstBody = dst.Body;
        dstBody.InitLocals = srcBody.InitLocals;
        dstBody.MaxStackSize = srcBody.MaxStackSize;

        var varMap = new Dictionary<VariableDefinition, VariableDefinition>();
        foreach (var v in srcBody.Variables)
        {
            var newV = new VariableDefinition(v.VariableType);
            dstBody.Variables.Add(newV);
            varMap[v] = newV;
        }

        var paramMap = new Dictionary<ParameterDefinition, ParameterDefinition>();
        for (int i = 0; i < src.Parameters.Count; i++)
        {
            paramMap[src.Parameters[i]] = dst.Parameters[i];
        }

        var instrMap = new Dictionary<Instruction, Instruction>();
        foreach (var instr in srcBody.Instructions)
        {
            Instruction newInstr;
            if (instr.Operand is VariableDefinition vd)
            {
                newInstr = Instruction.Create(instr.OpCode, varMap[vd]);
            }
            else if (instr.Operand is ParameterDefinition pd)
            {
                newInstr = Instruction.Create(instr.OpCode, paramMap[pd]);
            }
            else if (instr.Operand is Instruction)
            {
                newInstr = Instruction.Create(instr.OpCode, Instruction.Create(OpCodes.Nop));
            }
            else if (instr.Operand is Instruction[])
            {
                newInstr = Instruction.Create(instr.OpCode, new Instruction[0]);
            }
            else if (instr.Operand == null)
            {
                newInstr = Instruction.Create(instr.OpCode);
            }
            else if (instr.Operand is byte b) newInstr = Instruction.Create(instr.OpCode, b);
            else if (instr.Operand is sbyte sb) newInstr = Instruction.Create(instr.OpCode, sb);
            else if (instr.Operand is int intVal) newInstr = Instruction.Create(instr.OpCode, intVal);
            else if (instr.Operand is long longVal) newInstr = Instruction.Create(instr.OpCode, longVal);
            else if (instr.Operand is float f) newInstr = Instruction.Create(instr.OpCode, f);
            else if (instr.Operand is double d) newInstr = Instruction.Create(instr.OpCode, d);
            else if (instr.Operand is string s) newInstr = Instruction.Create(instr.OpCode, s);
            else if (instr.Operand is FieldReference fr) newInstr = Instruction.Create(instr.OpCode, fr);
            else if (instr.Operand is MethodReference mr) newInstr = Instruction.Create(instr.OpCode, mr);
            else if (instr.Operand is TypeReference tr) newInstr = Instruction.Create(instr.OpCode, tr);
            else if (instr.Operand is CallSite cs) newInstr = Instruction.Create(instr.OpCode, cs);
            else throw new NotSupportedException($"Unsupported operand type: {instr.Operand.GetType()}");

            dstBody.Instructions.Add(newInstr);
            instrMap[instr] = newInstr;
        }

        for (int i = 0; i < srcBody.Instructions.Count; i++)
        {
            var srcInstr = srcBody.Instructions[i];
            var dstInstr = dstBody.Instructions[i];

            if (srcInstr.Operand is Instruction targetInstr)
            {
                dstInstr.Operand = instrMap[targetInstr];
            }
            else if (srcInstr.Operand is Instruction[] targetInstrs)
            {
                dstInstr.Operand = targetInstrs.Select(ti => instrMap[ti]).ToArray();
            }
        }

        foreach (var eh in srcBody.ExceptionHandlers)
        {
            var newEh = new ExceptionHandler(eh.HandlerType)
            {
                CatchType = eh.CatchType,
                TryStart = eh.TryStart != null ? instrMap[eh.TryStart] : null,
                TryEnd = eh.TryEnd != null ? instrMap[eh.TryEnd] : null,
                HandlerStart = eh.HandlerStart != null ? instrMap[eh.HandlerStart] : null,
                HandlerEnd = eh.HandlerEnd != null ? instrMap[eh.HandlerEnd] : null,
                FilterStart = eh.FilterStart != null ? instrMap[eh.FilterStart] : null
            };
            dstBody.ExceptionHandlers.Add(newEh);
        }

        targetType.Methods.Add(dst);
        return dst;
    }

    private static void LowerModUnsafeAccessors(List<string> modsDirs, AssemblyDefinition tmlAsm, string outDir)
    {
        Console.WriteLine("\n--- Lowering Mod UnsafeAccessor Methods ---");
        var processedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in modsDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var dllPath in Directory.GetFiles(dir, "*.dll"))
            {
                string fileName = Path.GetFileName(dllPath);
                if (processedAssemblies.Contains(fileName)) continue;

                var resolver = new DefaultAssemblyResolver();
                resolver.AddSearchDirectory(dir);
                resolver.AddSearchDirectory(Path.GetDirectoryName(tmlAsm.MainModule.FileName) ?? "");
                foreach (var d in modsDirs) if (Directory.Exists(d)) resolver.AddSearchDirectory(d);

                AssemblyDefinition modAsm;
                try
                {
                    modAsm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
                }
                catch
                {
                    continue;
                }

                bool modified = false;
                foreach (var type in modAsm.MainModule.GetTypes())
                {
                    foreach (var method in type.Methods)
                    {
                        var unsafeAttr = method.CustomAttributes.FirstOrDefault(ca => ca.AttributeType.Name == "UnsafeAccessorAttribute");
                        if (unsafeAttr != null && method.HasBody && method.Body.Instructions.Count == 0)
                        {
                            // UnsafeAccessorKind:
                            // 0 = Constructor, 1 = Method, 2 = StaticMethod, 3 = Field, 4 = StaticField
                            int kind = 0;
                            if (unsafeAttr.ConstructorArguments.Count > 0 && unsafeAttr.ConstructorArguments[0].Value is int k)
                            {
                                kind = k;
                            }

                            string targetMemberName = null;
                            var nameProp = unsafeAttr.Properties.FirstOrDefault(p => p.Name == "Name");
                            if (nameProp.Name != null) targetMemberName = nameProp.Argument.Value?.ToString();
                            if (string.IsNullOrEmpty(targetMemberName)) targetMemberName = method.Name;

                            Console.WriteLine($"Found UnsafeAccessor: {type.FullName}::{method.Name} (Kind={kind}, TargetMember={targetMemberName})");

                            if (kind == 3) // Field
                            {
                                if (method.Parameters.Count != 1)
                                    throw new NotSupportedException($"UnsafeAccessor field getter {method.FullName} expected 1 parameter (target instance), found {method.Parameters.Count}");

                                var targetTypeRef = method.Parameters[0].ParameterType;
                                var targetType = tmlAsm.MainModule.GetType(targetTypeRef.FullName)
                                    ?? modAsm.MainModule.GetType(targetTypeRef.FullName)
                                    ?? throw new InvalidOperationException($"Target type {targetTypeRef.FullName} not found!");

                                var targetField = targetType.Fields.FirstOrDefault(f => f.Name == targetMemberName)
                                    ?? throw new InvalidOperationException($"Field {targetMemberName} not found on {targetType.FullName}!");

                                var il = method.Body.GetILProcessor();
                                il.Append(il.Create(OpCodes.Ldarg_0));
                                var importedField = modAsm.MainModule.ImportReference(targetField);
                                il.Append(il.Create(OpCodes.Ldflda, importedField));
                                il.Append(il.Create(OpCodes.Ret));

                                method.Body.InitLocals = true;
                                method.Body.MaxStackSize = 8;
                                modified = true;
                                Console.WriteLine($"Synthesized field accessor body for {method.FullName} -> ldflda {targetField.FullName}");
                            }
                            else
                            {
                                throw new NotSupportedException($"UnsafeAccessor kind {kind} on {method.FullName} not supported yet.");
                            }
                        }
                    }
                }

                if (modified)
                {
                    string modOutPath = Path.Combine(outDir, fileName);
                    SetContentDerivedMvid(modAsm, modOutPath);
                    Console.WriteLine($"Saved lowered mod assembly to {modOutPath}");
                    processedAssemblies.Add(fileName);
                }
            }
        }
    }

    private static void SetContentDerivedMvid(AssemblyDefinition asm, string outPath)
    {
        asm.MainModule.Mvid = Guid.Empty;
        var writerParams = new WriterParameters { Timestamp = 0 };

        using (var ms = new MemoryStream())
        {
            asm.Write(ms, writerParams);
            byte[] bytes = ms.ToArray();
            byte[] hash = SHA256.HashData(bytes);
            byte[] guidBytes = new byte[16];
            Array.Copy(hash, 0, guidBytes, 0, 16);
            asm.MainModule.Mvid = new Guid(guidBytes);
        }

        asm.Write(outPath, writerParams);
        Console.WriteLine($"Saved {outPath} with deterministic content-derived MVID: {asm.MainModule.Mvid}");
    }
}
