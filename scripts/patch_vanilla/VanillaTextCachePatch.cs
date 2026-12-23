// Vanilla 1.4.5.8 already replaced the old Regex.Split draw path with LayoutSnippets and
// DynamicSpriteFont.CreateWrappedText. Only the applicable ParseMessage optimization is ported.
// Cache immutable regex captures, not TextSnippets: every call still creates fresh snippets,
// resolves each current tag handler, parses item tags, and applies that call's base color.
// Entries are direct-mapped (512 slots, strings <= 512 chars), keyed by complete normalized text.
// Escaped closing brackets in captured text are unescaped exactly as in the original parser.
// Publication/acquisition barriers make filled entries safe for concurrent ARM64 readers.
using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

static class VanillaTextCachePatch
{
    const int CacheSlots = 512; // a power of two: the slot is the text's hash code masked by CacheSlots - 1
    const int MaxCachedLength = 512;

    // ParseMessage as shipped in vanilla 1.4.5.8; NxFormatParts and the replayed loop reproduce it.
    const string ParseMessageShape = """
        ldarg.0; ldstr \r; ldstr ; callvirt String::Replace/2; starg.s text; ldsfld Regexes::Format; ldarg.0;
        callvirt Regex::Matches/1; newobj List`1::.ctor/0; stloc.0; ldc.i4.0; stloc.1;
        callvirt MatchCollection::GetEnumerator/0; stloc.2; br @86; ldloc.2; callvirt IEnumerator::get_Current/0;
        castclass Match; stloc.3; ldloc.3; callvirt Capture::get_Index/0; ldloc.1; ble.s @34; ldloc.0; ldarg.0; ldloc.1;
        ldloc.3; callvirt Capture::get_Index/0; ldloc.1; sub; callvirt String::Substring/2; ldarg.1;
        newobj TextSnippet::.ctor/2; callvirt List`1::Add/1; ldloc.3; callvirt Capture::get_Index/0; ldloc.3;
        callvirt Capture::get_Length/0; add; stloc.1; ldloc.3; callvirt Match::get_Groups/0; ldstr tag;
        callvirt GroupCollection::get_Item/1; callvirt Capture::get_Value/0; ldloc.3; callvirt Match::get_Groups/0;
        ldstr text; callvirt GroupCollection::get_Item/1; callvirt Capture::get_Value/0; ldstr \]; ldstr ];
        callvirt String::Replace/2; stloc.s V_4; ldloc.3;
        callvirt Match::get_Groups/0; ldstr options; callvirt GroupCollection::get_Item/1;
        callvirt Capture::get_Value/0; stloc.s V_5; call ChatManager::GetHandler/1; stloc.s V_6; ldloc.s V_6;
        brfalse.s @81; ldloc.0; ldloc.s V_6; ldloc.s V_4; ldarg.1; ldloc.s V_5; callvirt ITagHandler::Parse/3;
        callvirt List`1::Add/1; ldloc.0; ldloc.0; callvirt List`1::get_Count/0; ldc.i4.1; sub;
        callvirt List`1::get_Item/1; ldloc.3; callvirt Object::ToString/0; stfld TextSnippet::TextOriginal; br.s @86;
        ldloc.0; ldloc.s V_4; ldarg.1; newobj TextSnippet::.ctor/2; callvirt List`1::Add/1; ldloc.2;
        callvirt IEnumerator::MoveNext/0; brtrue @15; leave.s @98; ldloc.2; isinst IDisposable; stloc.s V_7;
        ldloc.s V_7; brfalse.s @97; ldloc.s V_7; callvirt IDisposable::Dispose/0; endfinally; ldarg.0;
        callvirt String::get_Length/0; ldloc.1; ble.s @113; ldloc.0; ldarg.0; ldloc.1; ldarg.0;
        callvirt String::get_Length/0; ldloc.1; sub; callvirt String::Substring/2; ldarg.1;
        newobj TextSnippet::.ctor/2; callvirt List`1::Add/1; ldloc.0; ret
        """;

    public static void Apply(ModuleDefinition module)
    {
        var chat = module.GetType("Terraria.UI.Chat.ChatManager")
            ?? throw new InvalidOperationException("Terraria.UI.Chat.ChatManager not found");
        if (chat.Methods.Any(m => m.Name == "NxFormatParts")
            || chat.Fields.Any(f => f.Name == "_nxFormatParts"))
            throw new InvalidOperationException("ChatManager already contains text performance helpers");
        PatchParseMessage(module, chat);
    }



    static void PatchParseMessage(ModuleDefinition module, TypeDefinition chat)
    {
        var parse = chat.Methods.Single(m => m.Name == "ParseMessage" && m.IsStatic && m.HasBody && m.Parameters.Count == 2
            && m.Parameters[0].ParameterType.MetadataType == MetadataType.String
            && m.Parameters[1].ParameterType.FullName == "Microsoft.Xna.Framework.Color"
            && m.ReturnType.FullName == "System.Collections.Generic.List`1<Terraria.UI.Chat.TextSnippet>");
        var body = parse.Body;
        var code = body.Instructions;
        var shape = string.Join("; ", code.Select(i => Shape(body, i)));
        var expected = string.Join(" ", ParseMessageShape.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (shape != expected || body.ExceptionHandlers.Count != 1 || body.ExceptionHandlers[0].HandlerType != ExceptionHandlerType.Finally
            || body.Variables.Count != 8 || body.ExceptionHandlers[0].TryStart != code[14]
            || body.ExceptionHandlers[0].TryEnd != code[90] || body.ExceptionHandlers[0].HandlerStart != code[90]
            || body.ExceptionHandlers[0].HandlerEnd != code[98] || body.ExceptionHandlers[0].FilterStart != null)
            throw new InvalidOperationException("unexpected ChatManager.ParseMessage shape: " + shape);
        // The shape is fixed above, so each (type, name, arity) below names a single member.
        MethodReference Called(string type, string name, int parameters) => (MethodReference)code.First(i => i.Operand is MethodReference m
            && m.DeclaringType.Name == type && m.Name == name && m.Parameters.Count == parameters).Operand;
        var format = (FieldReference)code.First(i => i.OpCode == OpCodes.Ldsfld).Operand;
        if (format.Resolve() is not { IsStatic: true, IsInitOnly: true })
            throw new InvalidOperationException("ChatManager.Regexes.Format must remain a static readonly regex");
        var matches = Called("Regex", "Matches", 1);
        var matchType = (TypeReference)code.First(i => i.OpCode == OpCodes.Castclass).Operand;
        var index = Called("Capture", "get_Index", 0);
        var length = Called("Capture", "get_Length", 0);
        var groups = Called("Match", "get_Groups", 0);
        var group = Called("GroupCollection", "get_Item", 1);
        var value = Called("Capture", "get_Value", 0);
        var toString = Called("Object", "ToString", 0);
        var substring = Called("String", "Substring", 2);
        var stringLength = Called("String", "get_Length", 0);
        var newList = Called("List`1", ".ctor", 0);
        var newSnippet = Called("TextSnippet", ".ctor", 2);
        var add = Called("List`1", "Add", 1);
        var count = Called("List`1", "get_Count", 0);
        var item = Called("List`1", "get_Item", 1);
        var getHandler = Called("ChatManager", "GetHandler", 1);
        var tagParse = Called("ITagHandler", "Parse", 3);
        var textOriginal = (FieldReference)code.First(i => i.OpCode == OpCodes.Stfld).Operand;
        var listType = body.Variables[0].VariableType;
        var handlerType = body.Variables[6].VariableType;
        var matchCollection = matches.ReturnType;
        var matchCount = module.ImportReference(new MethodReference("get_Count", module.TypeSystem.Int32, matchCollection) { HasThis = true });
        var matchAt = new MethodReference("get_Item", matchType, matchCollection) { HasThis = true };
        matchAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        matchAt = module.ImportReference(matchAt);
        var parts = AddFormatParts(module, chat, format, matches, matchCount, matchAt, matchType, index, length, groups, group,
            value, toString, substring, stringLength, Called("String", "Replace", 2));

        // text = text.Replace("\r", "") stays; the rest replays the original loop over NxFormatParts(text).
        var t = module.TypeSystem;
        while (code.Count > 5)
            code.RemoveAt(code.Count - 1);
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        var scan = Var(body, new ArrayType(t.String));
        var list = Var(body, listType);
        var i = Var(body, t.Int32);
        var last = Var(body, t.Int32);
        var handler = Var(body, handlerType);
        var il = body.GetILProcessor();
        void Part(int offset)
        {
            il.Append(il.Create(OpCodes.Ldloc, scan));
            il.Append(il.Create(OpCodes.Ldloc, i));
            if (offset != 0)
            {
                il.Append(il.Create(OpCodes.Ldc_I4, offset));
                il.Append(il.Create(OpCodes.Add));
            }
            il.Append(il.Create(OpCodes.Ldelem_Ref));
        }
        void AddPlain(Action loadText)
        {
            il.Append(il.Create(OpCodes.Ldloc, list));
            loadText();
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Newobj, newSnippet));
            il.Append(il.Create(OpCodes.Callvirt, add));
        }
        var loopTest = il.Create(OpCodes.Ldloc, i);
        var loopBody = il.Create(OpCodes.Nop);
        var noPlain = il.Create(OpCodes.Nop);
        var noHandler = il.Create(OpCodes.Nop);
        var next = il.Create(OpCodes.Ldloc, i);
        var done = il.Create(OpCodes.Ldloc, list);

        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, parts));
        il.Append(il.Create(OpCodes.Stloc, scan));
        il.Append(il.Create(OpCodes.Newobj, newList));
        il.Append(il.Create(OpCodes.Stloc, list));
        il.Append(il.Create(OpCodes.Ldloc, scan));
        il.Append(il.Create(OpCodes.Ldlen));
        il.Append(il.Create(OpCodes.Conv_I4));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Stloc, last));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Stloc, i));
        il.Append(il.Create(OpCodes.Br, loopTest));
        // per match: plain text before it, then the tag through the current handler, else as plain text
        il.Append(loopBody);
        Part(0);
        il.Append(il.Create(OpCodes.Brfalse, noPlain));
        AddPlain(() => Part(0));
        il.Append(noPlain);
        Part(1);
        il.Append(il.Create(OpCodes.Call, getHandler));
        il.Append(il.Create(OpCodes.Stloc, handler));
        il.Append(il.Create(OpCodes.Ldloc, handler));
        il.Append(il.Create(OpCodes.Brfalse, noHandler));
        il.Append(il.Create(OpCodes.Ldloc, list));
        il.Append(il.Create(OpCodes.Ldloc, handler));
        Part(2);
        il.Append(il.Create(OpCodes.Ldarg_1));
        Part(3);
        il.Append(il.Create(OpCodes.Callvirt, tagParse));
        il.Append(il.Create(OpCodes.Callvirt, add));
        il.Append(il.Create(OpCodes.Ldloc, list));
        il.Append(il.Create(OpCodes.Ldloc, list));
        il.Append(il.Create(OpCodes.Callvirt, count));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Callvirt, item));
        Part(4);
        il.Append(il.Create(OpCodes.Stfld, textOriginal));
        il.Append(il.Create(OpCodes.Br, next));
        il.Append(noHandler);
        AddPlain(() => Part(2));
        il.Append(next);
        il.Append(il.Create(OpCodes.Ldc_I4_5));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, i));
        il.Append(loopTest);
        il.Append(il.Create(OpCodes.Ldloc, last));
        il.Append(il.Create(OpCodes.Blt, loopBody));
        // trailing plain text
        il.Append(il.Create(OpCodes.Ldloc, scan));
        il.Append(il.Create(OpCodes.Ldloc, last));
        il.Append(il.Create(OpCodes.Ldelem_Ref));
        il.Append(il.Create(OpCodes.Brfalse, done));
        AddPlain(() =>
        {
            il.Append(il.Create(OpCodes.Ldloc, scan));
            il.Append(il.Create(OpCodes.Ldloc, last));
            il.Append(il.Create(OpCodes.Ldelem_Ref));
        });
        il.Append(done);
        il.Append(il.Create(OpCodes.Ret));
        VerifyPatched(parse, true, "");
        Console.WriteLine($"FIX ChatManager.ParseMessage: Format regex scan memoized per text ({CacheSlots} slots, texts <= {MaxCachedLength} chars); "
            + "new snippets and tag handler calls on every call");
    }

    // string[] NxFormatParts(string text): ParseMessage's scan of text, from the cache when the text was seen.
    static MethodDefinition AddFormatParts(ModuleDefinition module, TypeDefinition chat, FieldReference format,
        MethodReference matches, MethodReference matchCount, MethodReference matchAt, TypeReference matchType,
        MethodReference index, MethodReference length, MethodReference groups, MethodReference group, MethodReference value,
        MethodReference toString, MethodReference substring, MethodReference stringLength, MethodReference replace)
    {
        var t = module.TypeSystem;
        var entryType = new ArrayType(t.String);
        var cacheField = new FieldDefinition("_nxFormatParts", FieldAttributes.Private | FieldAttributes.Static, new ArrayType(entryType));
        chat.Fields.Add(cacheField);
        var hashCode = module.ImportReference(new MethodReference("GetHashCode", t.Int32, t.Object) { HasThis = true });
        var equality = StringMethod(module, "op_Equality", "System.String", "System.String");
        var thread = module.GetTypeReferences().Single(t => t.FullName == "System.Threading.Thread");
        var barrier = new MethodReference("MemoryBarrier", t.Void, thread);
        var method = new MethodDefinition("NxFormatParts", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, entryType);
        method.Parameters.Add(new ParameterDefinition("text", ParameterAttributes.None, t.String));
        var body = method.Body;
        body.InitLocals = true;
        var slots = Var(body, cacheField.FieldType);
        var slot = Var(body, t.Int32);
        var parts = Var(body, entryType);
        var all = Var(body, matchCount.DeclaringType);
        var found = Var(body, t.Int32);
        var m = Var(body, t.Int32);
        var match = Var(body, matchType);
        var num = Var(body, t.Int32);
        var at = Var(body, t.Int32);
        var cacheable = Var(body, t.Boolean);
        var il = body.GetILProcessor();
        var haveSlots = il.Create(OpCodes.Stloc, slots);
        var scan = il.Create(OpCodes.Ldsfld, format);
        var matchTest = il.Create(OpCodes.Ldloc, m);
        var matchBody = il.Create(OpCodes.Ldloc, all);
        var noPlain = il.Create(OpCodes.Ldloc, match);
        var noTail = il.Create(OpCodes.Ldloc, cacheable);
        var result = il.Create(OpCodes.Ldloc, parts);
        void Group(int offset, string name)
        {
            il.Append(il.Create(OpCodes.Ldloc, parts));
            il.Append(il.Create(OpCodes.Ldloc, at));
            il.Append(il.Create(OpCodes.Ldc_I4, offset));
            il.Append(il.Create(OpCodes.Add));
            il.Append(il.Create(OpCodes.Ldloc, match));
            il.Append(il.Create(OpCodes.Callvirt, groups));
            il.Append(il.Create(OpCodes.Ldstr, name));
            il.Append(il.Create(OpCodes.Callvirt, group));
            il.Append(il.Create(OpCodes.Callvirt, value));
            if (name == "text")
            {
                il.Append(il.Create(OpCodes.Ldstr, "\\]"));
                il.Append(il.Create(OpCodes.Ldstr, "]"));
                il.Append(il.Create(OpCodes.Callvirt, replace));
            }
            il.Append(il.Create(OpCodes.Stelem_Ref));
        }

        // cacheable = text.Length <= MaxCachedLength; slots = _nxFormatParts ??= new string[CacheSlots][]
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, stringLength));
        il.Append(il.Create(OpCodes.Ldc_I4, MaxCachedLength));
        il.Append(il.Create(OpCodes.Cgt));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ceq));
        il.Append(il.Create(OpCodes.Stloc, cacheable));
        il.Append(il.Create(OpCodes.Ldsfld, cacheField));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Brtrue, haveSlots));
        il.Append(il.Create(OpCodes.Pop));
        il.Append(il.Create(OpCodes.Ldc_I4, CacheSlots));
        il.Append(il.Create(OpCodes.Newarr, entryType));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Stsfld, cacheField));
        il.Append(haveSlots);
        // if (cacheable && slots[slot = hash & mask] is { } entry && entry[0] == text) return entry
        il.Append(il.Create(OpCodes.Ldloc, cacheable));
        il.Append(il.Create(OpCodes.Brfalse, scan));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, hashCode));
        il.Append(il.Create(OpCodes.Ldc_I4, CacheSlots - 1));
        il.Append(il.Create(OpCodes.And));
        il.Append(il.Create(OpCodes.Stloc, slot));
        il.Append(il.Create(OpCodes.Ldloc, slots));
        il.Append(il.Create(OpCodes.Ldloc, slot));
        il.Append(il.Create(OpCodes.Ldelem_Ref));
        il.Append(il.Create(OpCodes.Stloc, parts));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Brfalse, scan));
        // Pair with publication below before inspecting any element of a cached entry on ARM64.
        il.Append(il.Create(OpCodes.Call, barrier));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ldelem_Ref));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, equality));
        il.Append(il.Create(OpCodes.Brfalse, scan));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ret));
        // all = Regexes.Format.Matches(text); parts = new string[5 * all.Count + 2]; parts[0] = text
        il.Append(scan);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, matches));
        il.Append(il.Create(OpCodes.Stloc, all));
        il.Append(il.Create(OpCodes.Ldloc, all));
        il.Append(il.Create(OpCodes.Callvirt, matchCount));
        il.Append(il.Create(OpCodes.Stloc, found));
        il.Append(il.Create(OpCodes.Ldloc, found));
        il.Append(il.Create(OpCodes.Ldc_I4_5));
        il.Append(il.Create(OpCodes.Mul));
        il.Append(il.Create(OpCodes.Ldc_I4_2));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Newarr, t.String));
        il.Append(il.Create(OpCodes.Stloc, parts));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, num));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, m));
        il.Append(il.Create(OpCodes.Br, matchTest));
        // match = all[m]; at = 5 * m + 1; plain text before the match, as ParseMessage's `match.Index > num`
        il.Append(matchBody);
        il.Append(il.Create(OpCodes.Ldloc, m));
        il.Append(il.Create(OpCodes.Callvirt, matchAt));
        il.Append(il.Create(OpCodes.Stloc, match));
        il.Append(il.Create(OpCodes.Ldloc, m));
        il.Append(il.Create(OpCodes.Ldc_I4_5));
        il.Append(il.Create(OpCodes.Mul));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, at));
        il.Append(il.Create(OpCodes.Ldloc, match));
        il.Append(il.Create(OpCodes.Callvirt, index));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Ble, noPlain));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ldloc, at));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Ldloc, match));
        il.Append(il.Create(OpCodes.Callvirt, index));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Callvirt, substring));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        // num = match.Index + match.Length; the tag, text and options groups; the whole match
        il.Append(noPlain);
        il.Append(il.Create(OpCodes.Callvirt, index));
        il.Append(il.Create(OpCodes.Ldloc, match));
        il.Append(il.Create(OpCodes.Callvirt, length));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, num));
        Group(1, "tag");
        Group(2, "text");
        Group(3, "options");
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ldloc, at));
        il.Append(il.Create(OpCodes.Ldc_I4_4));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Ldloc, match));
        il.Append(il.Create(OpCodes.Callvirt, toString));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        il.Append(il.Create(OpCodes.Ldloc, m));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Stloc, m));
        il.Append(matchTest);
        il.Append(il.Create(OpCodes.Ldloc, found));
        il.Append(il.Create(OpCodes.Blt, matchBody));
        // trailing plain text, as ParseMessage's `text.Length > num`
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, stringLength));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Ble, noTail));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Ldloc, found));
        il.Append(il.Create(OpCodes.Ldc_I4_5));
        il.Append(il.Create(OpCodes.Mul));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Add));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Callvirt, stringLength));
        il.Append(il.Create(OpCodes.Ldloc, num));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Callvirt, substring));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        // publish the filled entry: the barrier orders its element stores before the slot store
        il.Append(noTail);
        il.Append(il.Create(OpCodes.Brfalse, result));
        il.Append(il.Create(OpCodes.Call, barrier));
        il.Append(il.Create(OpCodes.Ldloc, slots));
        il.Append(il.Create(OpCodes.Ldloc, slot));
        il.Append(il.Create(OpCodes.Ldloc, parts));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        il.Append(result);
        il.Append(il.Create(OpCodes.Ret));
        chat.Methods.Add(method);
        VerifyPatched(method, true, "");
        return method;
    }

    static MethodReference StringMethod(ModuleDefinition module, string name, params string[] parameters) =>
        module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(m => m.Name == name
            && m.DeclaringType.FullName == "System.String" && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters))
        ?? throw new InvalidOperationException($"no System.String::{name}({string.Join(", ", parameters)}) reference in the module");

    static VariableDefinition Var(MethodBody body, TypeReference type)
    {
        var variable = new VariableDefinition(type);
        body.Variables.Add(variable);
        return variable;
    }


    static string Shape(MethodBody body, Instruction i) => i.OpCode.Name + i.Operand switch
    {
        null => "",
        MethodReference m => $" {m.DeclaringType.Name}::{m.Name}/{m.Parameters.Count}",
        FieldReference f => $" {f.DeclaringType.Name}::{f.Name}",
        TypeReference type => " " + type.Name,
        string s => " " + s.Replace("\r", "\\r").Replace("\n", "\\n"),
        Instruction target => " @" + body.Instructions.IndexOf(target),
        VariableDefinition v => " V_" + v.Index,
        ParameterDefinition p => " " + p.Name,
        _ => " " + Convert.ToString(i.Operand, CultureInfo.InvariantCulture),
    };
}
