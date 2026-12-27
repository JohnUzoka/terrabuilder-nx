// Remove the unused generated hook plumbing of TerrariaHooks.dll so the assembly can
// be AOT-compiled at all.
//
// The stock assembly carries 1,047 On_* container families and their IL_* twins: one
// pair per hookable class, each with one add_/remove_/Hook_/orig_/hook_ group per
// hookable method - 25,668 delegate types and 154,324 methods. Hooks on NESTED
// vanilla classes live in holder types under the container: On_ItemDropRules
// .Conditions/FrostMoonDropGatingChance/hook_CanDrop. The offline-lowered set
// registers ~162 On_ events (inventory on_hooks, keyed by that holder: hook_type
// "Terraria.GameContent.ItemDropRules.On_Conditions/FrostMoonDropGatingChance",
// event "CanDrop"); unlowered registrations throw at load ("hook not lowered at
// build time"), so the rest is dead weight that full AOT still pays for. Build 30:
// untrimmed = 160 MB object, ld dies on R_AARCH64_CALL26 reach. The image already
// runs within ~3 MB of the 128 MiB ±reach limit (link map, build 28/33), so the
// TerrariaHooks .text must stay under it: only per-GROUP trimming fits.
//
// A group (plumbing owner O = any On_/IL_ container or nested holder, plus event
// suffix S: nested hook_S/orig_S delegate types, add_/remove_S accessors, Hook_S
// field, ClearHooks_S method) stays when something demands it:
//   - the build-time inventory registers the event (on_hooks; hook_type names O); or
//   - an external assembly (lowered tModLoader.dll, the mod DLLs,
//     MonoMod.RuntimeDetour) names its nested hook_/orig_ delegate, its add_/
//     remove_ accessor or its Hook_ field; or
//   - a NON-plumbing type inside TerrariaHooks.dll itself (the TerrariaHooks.Lowered
//     detour factories) names its delegates.
// References between the assembly's own plumbing never demand: On_X and IL_X are
// twins for the same target class (family "X"), their cctors and ClearHooks_* touch
// their own groups, and stock IL_X.add_S forwards to On_X.add_S; same-family
// same-suffix links are plumbing. Undemanded members are deleted; field references
// in kept container cctors (ldnull; stfld Hook_S) are stripped, and the final pass
// scans every kept body/type for a reference to a deleted member and refuses to
// write if one remains.
//
// Usage: hook_trim <hooks-in> <hooks-out> [--ref <assembly>]... [--ref-dir <dir>]...
//        [--inventory <file>]...
// A changed assembly gets a content-derived MVID, like ModTuning's output.
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string Usage = "usage: hook_trim <hooks-in> <hooks-out> [--ref <assembly>]... [--ref-dir <dir>]... [--inventory <file>]...";
if (args.Length < 2) { Console.Error.WriteLine(Usage); return 2; }
string input = args[0], output = args[1];
if (Path.GetFullPath(input) == Path.GetFullPath(output)) { Console.Error.WriteLine("hook_trim: output must differ from input"); return 2; }

var refPaths = new List<string>();
var refDirs = new List<string>();
var inventoryPaths = new List<string>();
for (int a = 2; a < args.Length; a++)
{
    if (args[a] == "--ref") refPaths.Add(args[++a]);
    else if (args[a] == "--ref-dir") refDirs.Add(args[++a]);
    else if (args[a] == "--inventory") inventoryPaths.Add(args[++a]);
    else { Console.Error.WriteLine(Usage); return 2; }
}
foreach (var p in refPaths) if (!File.Exists(p)) { Console.Error.WriteLine("missing --ref " + p); return 2; }

var hooksAsm = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { ReadWrite = false });
var module = hooksAsm.MainModule;

// Plumbing family of an owner: "…Drawing.On_TileDrawing" and its "…IL_TileDrawing"
// twin (and holders under either) give the same key.
static string FamilyOf(string fullName)
{
    var segs = fullName.Split('/');
    var head = segs[0];
    int dot = head.LastIndexOf('.');
    if (dot < 0) return fullName;
    var ns = head[..dot];
    var name = head[(dot + 1)..];
    if (name.StartsWith("On_") || name.StartsWith("IL_")) name = name[3..];
    var rest = string.Join("/", segs[1..]);
    return rest.Length > 0 ? ns + "." + name + "/" + rest : ns + "." + name;
}
static bool IsPlumbingName(string name) => name.StartsWith("On_") || name.StartsWith("IL_");
// Is any segment of this owner/container path a plumbing type name? The first
// segment carries the namespace ("Terraria.On_Main"), so match its last dotted
// component; later segments are holder names ("FrostMoonDropGatingChance").
static bool IsPlumbing(string fullTypeName) => fullTypeName.Split('/').Any(seg =>
{
    int dot = seg.LastIndexOf('.');
    return IsPlumbingName(dot < 0 ? seg : seg[(dot + 1)..]);
});
// Group suffix a nested plumbing type or member name belongs to, "" when none.
static string SuffixOf(string nestedOrMember)
{
    if (nestedOrMember.StartsWith("orig_") || nestedOrMember.StartsWith("hook_")) return nestedOrMember[5..];
    if (nestedOrMember.StartsWith("add_") || nestedOrMember.StartsWith("remove_")) return nestedOrMember[(nestedOrMember.IndexOf('_') + 1)..];
    if (nestedOrMember.StartsWith("Hook_")) return nestedOrMember[5..];
    return "";
}
// Owner of a nested type full name: strip the trailing hook_/orig_ segment.
static (string owner, string suffix) OwnerOf(string fullNested)
{
    int slash = fullNested.LastIndexOf('/');
    if (slash < 0) return ("", "");
    var last = fullNested[(slash + 1)..];
    var suffix = SuffixOf(last);
    return suffix.Length == 0 ? ("", "") : (fullNested[..slash], suffix);
}

// demanded[owner full name] = kept event suffixes.
var demanded = new Dictionary<string, HashSet<string>>();
var Trace = new List<string>();
void Need(string owner, string suffix, string why)
{
    if (owner.Length == 0 || suffix.Length == 0) return;
    if (!demanded.TryGetValue(owner, out var set)) demanded[owner] = set = new HashSet<string>();
    if (set.Add(suffix) && Trace.Count < 500) Trace.Add($"{owner}/{suffix} <- {why}");
}

foreach (var path in inventoryPaths)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    if (doc.RootElement.TryGetProperty("on_hooks", out var on))
        foreach (var hook in on.EnumerateArray())
            Need(hook.GetProperty("hook_type").GetString()!, hook.GetProperty("event").GetString()!,
                 $"inventory {Path.GetFileName(path)}");
    Console.WriteLine($"inventory {Path.GetFileName(path)}: {demanded.Count} owners");
}

// External demand: the lowered tModLoader, the mod assemblies, the detour library.
// Bare container/holder type refs demand nothing (they only locate a member); nested
// delegate refs and accessors name exact (owner, suffix) groups.
void ScanExternal(ModuleDefinition rm, string label)
{
    foreach (var type in rm.GetTypeReferences())
    {
        var full = type.FullName;
        if (!IsPlumbing(full)) continue;
        var (owner, suffix) = OwnerOf(full);
        if (owner.Length > 0) Need(owner, suffix, $"ref {label} type {full}");
    }
    foreach (var member in rm.GetMemberReferences())
    {
        var owner = member?.DeclaringType?.FullName ?? "";
        if (!IsPlumbing(owner)) continue;
        Need(owner, SuffixOf(member!.Name), $"ref {label} member {owner}::{member.Name}");
    }
    Console.WriteLine($"external {label}: {demanded.Count} owners");
}
foreach (var path in refPaths)
{
    using var reference = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { ReadWrite = false });
    ScanExternal(reference.MainModule, Path.GetFileName(path));
}

// Self demand: only NON-plumbing types (the Lowered detour factories) demand; a
// plumbing reference from the same family's plumbing to its own groups is plumbing.
void ScanBodySelf(MethodDefinition m, string fromFamily)
{
    if (!m.HasBody) return;
    foreach (var ins in m.Body.Instructions)
        switch (ins.Operand)
        {
            case MethodReference mr when mr.DeclaringType != null && IsPlumbing(mr.DeclaringType.FullName)
                && FamilyOf(mr.DeclaringType.FullName) != fromFamily:
                Need(mr.DeclaringType.FullName, SuffixOf(mr.Name), $"self {m.FullName}");
                break;
            case FieldReference fr when fr.DeclaringType != null && IsPlumbing(fr.DeclaringType.FullName)
                && FamilyOf(fr.DeclaringType.FullName) != fromFamily:
                Need(fr.DeclaringType.FullName, SuffixOf(fr.Name), $"self {m.FullName}");
                break;
            case TypeReference tr when IsPlumbing(tr.FullName) && FamilyOf(tr.FullName) != fromFamily:
                {
                    var (owner, suffix) = OwnerOf(tr.FullName);
                    if (owner.Length > 0) Need(owner, suffix, $"self {m.FullName}");
                    break;
                }
        }
}
void WalkSelf(TypeDefinition t, string family)
{
    var top = t;
    while (top.DeclaringType != null) top = top.DeclaringType;
    string fam = IsPlumbing(top.FullName) ? FamilyOf(top.FullName) : family;
    if (!IsPlumbing(top.FullName))
        foreach (var m in t.Methods) ScanBodySelf(m, fam);
    foreach (var n in t.NestedTypes) WalkSelf(n, fam);
}
foreach (var t in module.Types) WalkSelf(t, null);
Console.WriteLine($"demand: {demanded.Count} owners, {demanded.Values.Sum(s => s.Count)} groups");
foreach (var line in Trace) Console.WriteLine("  " + line);
if (demanded.Count == 0) { Console.Error.WriteLine("hook_trim: no demand found; refusing to trim"); return 3; }

bool Kept(string owner, string suffix) => demanded.TryGetValue(owner, out var s) && s.Contains(suffix);

// Cut undemanded groups at every plumbing owner: top-level containers AND nested
// holders (On_X/Nested/hook_Y). The nested hook_/orig_ delegate TYPES stay (stripped
// of every method): Mono resolves nested TypeRef scopes by raw typedef row numbers
// baked into other assemblies at AOT time (build 35 run 16: 'Invalid typedef token
// 2001ce7/2001f41/20046ef' - rows 7399/8001/18159 of the STOCK 60,640-row table,
// which a deleted-type numbering (3,756 rows) put out of bounds). Keeping the shells
// keeps every typedef row number stock-identical; deleting the ~150k methods is what
// makes the AOT object fit. An empty delegate class is inert: nothing instantiates
// unregistered hooks, and tML's HookEndpointManager enumerates by add_/remove_
// methods, which stay deleted.
var deleted = new HashSet<(string owner, string suffix)>();
int removedTypes = 0, removedMethods = 0, removedFields = 0, keptGroups = 0;
void Prune(TypeDefinition ownerType)
{
    var suffixes = new SortedSet<string>();
    foreach (var n in ownerType.NestedTypes)
        if (n.Name.StartsWith("orig_") || n.Name.StartsWith("hook_")) suffixes.Add(n.Name[5..]);
    foreach (var m in ownerType.Methods)
        if (m.Name.StartsWith("add_") || m.Name.StartsWith("remove_") || m.Name.StartsWith("orig_") || m.Name.StartsWith("ClearHooks_"))
        {
            var s = m.Name.StartsWith("ClearHooks_") ? m.Name[11..] : SuffixOf(m.Name);
            if (s.Length > 0) suffixes.Add(s);
        }
    foreach (var f in ownerType.Fields)
        if (f.Name.StartsWith("Hook_")) suffixes.Add(f.Name[5..]);
    foreach (var s in suffixes)
    {
        if (Kept(ownerType.FullName, s)) { keptGroups++; continue; }
        deleted.Add((ownerType.FullName, s));
        foreach (var n in ownerType.NestedTypes.Where(t => (t.Name.StartsWith("orig_") || t.Name.StartsWith("hook_")) && t.Name[5..] == s).ToList())
        {
            // Shell stays (typedef row must keep its stock number for raw tokens baked
            // into other assemblies); every method goes. A methodless delegate shell
            // segfaults mono-aot-cross, so the shell stops being delegate-shaped: its
            // base moves to System.Object. Nothing instantiates these shells (zero
            // registrations - that is why the group was pruned), and external images
            // bind them by typedef row plus name, which are untouched.
            n.BaseType = ownerType.Module.ImportReference(typeof(object));
            foreach (var m in n.Methods.ToList()) { n.Methods.Remove(m); removedMethods++; }
            removedTypes++;
        }
        foreach (var m in ownerType.Methods.Where(m =>
                 (m.Name == "add_" + s || m.Name == "remove_" + s || m.Name == "orig_" + s || m.Name.StartsWith("orig_" + s + "_")
                  || m.Name == "ClearHooks_" + s)).ToList())
        { ownerType.Methods.Remove(m); removedMethods++; }
        foreach (var f in ownerType.Fields.Where(f => f.Name == "Hook_" + s).ToList())
        {
            StripField(f);
            ownerType.Fields.Remove(f); removedFields++;
        }
    }
}
void StripField(FieldDefinition f)
{
    // Container cctors clear every group's static field with "ldnull; stfld
    // Hook_S", from the container body for holders' fields too. Scan all kept bodies
    // for that exact field; anything not a plain ldnull;stfld pair is left in place
    // so the DANGLING verifier trips instead of corrupting a body.
    void ScanType(TypeDefinition t)
    {
        foreach (var m in t.Methods)
        {
            if (!m.HasBody) continue;
            var ins = m.Body.Instructions;
            for (int i = ins.Count - 1; i >= 0; i--)
            {
                if (ins[i].OpCode != OpCodes.Stfld || ins[i].Operand is not FieldReference fr || fr.Name != f.Name
                    || fr.DeclaringType?.FullName != f.DeclaringType.FullName) continue;
                var il = m.Body.GetILProcessor();
                if (i > 0 && ins[i - 1].OpCode == OpCodes.Ldnull) il.Remove(ins[i - 1]);
                il.Remove(ins[i]);
            }
        }
        foreach (var n in t.NestedTypes) ScanType(n);
    }
    foreach (var t in module.Types) ScanType(t);
}
void WalkOwners(TypeDefinition t)
{
    if (IsPlumbing(t.FullName)) Prune(t);
    foreach (var n in t.NestedTypes) WalkOwners(n);
}
foreach (var t in module.Types) WalkOwners(t);
Console.WriteLine($"kept {keptGroups} groups; removed {removedTypes} delegate types, {removedMethods} methods, {removedFields} fields");

// Integrity: no kept member or type reference may name a deleted group member.
int dangling = 0;
bool Deleted(string declaringFullName, string memberName)
{
    var suffix = SuffixOf(memberName);
    return suffix.Length > 0 && deleted.Contains((declaringFullName, suffix));
}
void CheckMethod(MethodDefinition m)
{
    if (!m.HasBody) return;
    foreach (var ins in m.Body.Instructions)
    {
        switch (ins.Operand)
        {
            case MethodReference mr when mr.DeclaringType != null && IsPlumbing(mr.DeclaringType.FullName):
                if (Deleted(mr.DeclaringType.FullName, mr.Name)) { Console.WriteLine($"DANGLING M {mr.DeclaringType.FullName}::{mr.Name} from {m.FullName}"); dangling++; }
                break;
            case FieldReference fr when fr.DeclaringType != null && IsPlumbing(fr.DeclaringType.FullName):
                if (Deleted(fr.DeclaringType.FullName, fr.Name)) { Console.WriteLine($"DANGLING F {fr.DeclaringType.FullName}.{fr.Name} from {m.FullName}"); dangling++; }
                break;
            case TypeReference tr: CheckNestedTypeRef(tr, m.FullName); break;
        }
    }
}
void CheckNestedTypeRef(TypeReference tr, string where)
{
    if (tr == null || !IsPlumbing(tr.FullName)) return;
    var (owner, suffix) = OwnerOf(tr.FullName);
    if (owner.Length > 0 && deleted.Contains((owner, suffix)))
    { Console.WriteLine($"DANGLING T {tr.FullName} from {where}"); dangling++; }
}
void CheckType(TypeDefinition t)
{
    CheckNestedTypeRef(t.BaseType, t.FullName + " base");
    foreach (var i in t.Interfaces) CheckNestedTypeRef(i.InterfaceType, t.FullName + " iface");
    foreach (var f in t.Fields) CheckNestedTypeRef(f.FieldType, t.FullName + " field");
    foreach (var m in t.Methods)
    {
        CheckNestedTypeRef(m.MethodReturnType.ReturnType, m.FullName + " ret");
        foreach (var p in m.Parameters) CheckNestedTypeRef(p.ParameterType, m.FullName + " param");
        CheckMethod(m);
    }
    foreach (var n in t.NestedTypes) CheckType(n);
}
foreach (var t in module.Types) CheckType(t);
if (dangling > 0) { Console.Error.WriteLine($"hook_trim: {dangling} dangling references; refusing to write"); return 4; }

var oldMvid = module.Mvid;
module.Mvid = new Guid(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input)).AsSpan(0, 16));
hooksAsm.Write(output);
Console.WriteLine($"MVID {oldMvid} -> {module.Mvid}");
Console.WriteLine($"hook_trim wrote {output} ({new FileInfo(output).Length} bytes, input {new FileInfo(input).Length})");
return 0;
