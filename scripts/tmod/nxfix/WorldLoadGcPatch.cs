using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

// World load stalls traced on a Switch Lite at stock clocks (NX_GC_TRACE, Fargo's Souls, 4200x1200
// world). With the managed heap above SGen's soft limit, every major collection is a forced serial
// one of about 490 ms.
//
// WorldIO.Load reads the .twld file into a byte[] and calls TagIO.FromStream, which inflates it into
// a MemoryStream that starts at 1 MiB and doubles: 2, 4, 8, 16 and 32 MiB buffers for a 20-30 MB
// world tag. The 16 and 32 MiB large-object allocations each started a forced major in every trace.
// WorldIO.Load now calls TagIO.NxFromGzipBuffer, the same GZipStream -> MemoryStream -> TagIO.Read
// sequence with the MemoryStream sized once from the gzip footer (ISIZE, the uncompressed length
// mod 2^32). The size is only a capacity: a wrong footer value makes the stream grow or leaves spare
// capacity, it cannot change what is read. Values outside (1 MiB, 1 GiB] or above the deflate limit
// of 1032x the file size fall back to 1 MiB. Other FromStream callers (player files, item tags,
// mods) are unchanged. On hardware the load's traced pauses went from 7 (2.98 s) to 5 (1.97 s).
//
// Interface.ResetData's forced full GC.Collect on world entry is kept: removing it saved about
// 0.5 s of the first frame in the world, but the same forced major then ran about 95 s into
// gameplay instead (470 ms, mid-route), because the heap stays above the soft limit.
static class WorldLoadGcPatch
{
    const int DefaultCapacity = 1 << 20;   // TagIO.FromStream's MemoryStream capacity
    const int MaxCapacity = 1 << 30;
    const long DeflateMaxRatio = 1032;

    public static void Apply(ModuleDefinition module) => PresizeWorldTag(module);

    static void PresizeWorldTag(ModuleDefinition module)
    {
        var tagIO = module.GetType("Terraria.ModLoader.IO.TagIO") ?? throw new InvalidOperationException("TagIO not found");
        var worldIO = module.GetType("Terraria.ModLoader.IO.WorldIO") ?? throw new InvalidOperationException("WorldIO not found");
        var fromStream = tagIO.Methods.Single(m => m.Name == "FromStream" && m.HasBody && m.Parameters.Count == 2);
        var load = worldIO.Methods.Single(m => m.Name == "Load" && m.HasBody && m.Parameters.Count == 2);
        if (tagIO.Methods.Any(m => m.Name == "NxFromGzipBuffer"))
            throw new InvalidOperationException("TagIO.NxFromGzipBuffer already exists (input already patched?)");

        var expected = new[] {
            "ldarg.1", "brfalse",
            "ldarg.0", "ldc.i4.1",
            "newobj System.Void Ionic.Zlib.GZipStream::.ctor(System.IO.Stream,Ionic.Zlib.CompressionMode)",
            "starg.s stream",
            "ldc.i4 1048576",
            "newobj System.Void System.IO.MemoryStream::.ctor(System.Int32)",
            "stloc.0",
            "ldarg.0", "ldloc.0", "callvirt System.Void System.IO.Stream::CopyTo(System.IO.Stream)",
            "ldloc.0", "ldc.i4.0", "conv.i8", "callvirt System.Void System.IO.Stream::set_Position(System.Int64)",
            "ldloc.0", "starg.s stream",
            "ldarg.0",
            "newobj System.Void Terraria.ModLoader.IO.BigEndianReader::.ctor(System.IO.Stream)",
            "call Terraria.ModLoader.IO.TagCompound Terraria.ModLoader.IO.TagIO::Read(System.IO.BinaryReader)",
            "ret",
        };
        var text = Text(fromStream);
        if (!fromStream.IsStatic || !text.SequenceEqual(expected) || fromStream.Body.HasExceptionHandlers)
            throw new InvalidOperationException("unexpected TagIO.FromStream shape:\n  " + string.Join("\n  ", text));
        var src = fromStream.Body.Instructions;
        var gzipCtor = (MethodReference)src[4].Operand;
        var memoryStreamCtor = (MethodReference)src[7].Operand;
        var memoryStream = fromStream.Body.Variables[0].VariableType;
        var copyTo = (MethodReference)src[11].Operand;
        var setPosition = (MethodReference)src[15].Operand;
        var readerCtor = (MethodReference)src[19].Operand;
        var read = (MethodReference)src[20].Operand;

        // WorldIO.Load: ldloc.0 (the file bytes); ldc.i4.0; call ToMemoryStream; ldc.i4.1; call FromStream
        var body = load.Body.Instructions;
        var calls = body.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference r && r.FullName == fromStream.FullName).ToList();
        if (calls.Count != 1)
            throw new InvalidOperationException($"WorldIO.Load: expected one TagIO.FromStream call, found {calls.Count}");
        var call = calls[0];
        int at = body.IndexOf(call);
        var site = body.Skip(at - 4).Take(4).ToList();
        if (at < 4 || site[0].OpCode != OpCodes.Ldloc_0 || site[1].OpCode != OpCodes.Ldc_I4_0
            || site[2].Operand is not MethodReference toMemoryStream
            || toMemoryStream.FullName != "System.IO.MemoryStream Terraria.ModLoader.IO.BinaryIO::ToMemoryStream(System.Byte[],System.Boolean)"
            || site[3].OpCode != OpCodes.Ldc_I4_1
            || load.Body.Variables[0].VariableType.FullName != "System.Byte[]")
            throw new InvalidOperationException("unexpected WorldIO.Load call to TagIO.FromStream");
        var removed = site.Skip(1).ToList();
        if (body.Any(i => removed.Contains(i.Operand as Instruction) || i.Operand is Instruction[] t && t.Intersect(removed).Any())
            || load.Body.ExceptionHandlers.Any(h => removed.Contains(h.TryStart) || removed.Contains(h.TryEnd)
                || removed.Contains(h.HandlerStart) || removed.Contains(h.HandlerEnd) || removed.Contains(h.FilterStart) || call == h.TryStart))
            throw new InvalidOperationException("WorldIO.Load: the TagIO.FromStream arguments are branch or handler targets");

        var helper = new MethodDefinition("NxFromGzipBuffer",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, fromStream.ReturnType);
        var buf = new ParameterDefinition("buf", ParameterAttributes.None, load.Body.Variables[0].VariableType);
        helper.Parameters.Add(buf);
        tagIO.Methods.Add(helper);
        var h = helper.Body;
        h.InitLocals = true;
        var capacity = new VariableDefinition(module.TypeSystem.Int32);
        var length = new VariableDefinition(module.TypeSystem.Int32);
        var size = new VariableDefinition(module.TypeSystem.UInt32);
        var ms = new VariableDefinition(memoryStream);
        foreach (var v in new[] { capacity, length, size, ms }) h.Variables.Add(v);
        var il = h.GetILProcessor();
        var inflate = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldc_I4, DefaultCapacity); il.Emit(OpCodes.Stloc, capacity);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Ldloc, length); il.Emit(OpCodes.Ldc_I4, 18); il.Emit(OpCodes.Blt, inflate); // gzip header + footer
        // size = buf[n-4] | buf[n-3] << 8 | buf[n-2] << 16 | buf[n-1] << 24
        for (int k = 0; k < 4; k++)
        {
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, length); il.Emit(OpCodes.Ldc_I4, 4 - k); il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldelem_U1);
            if (k > 0) { il.Emit(OpCodes.Ldc_I4, 8 * k); il.Emit(OpCodes.Shl); il.Emit(OpCodes.Or); }
        }
        il.Emit(OpCodes.Stloc, size);
        il.Emit(OpCodes.Ldloc, size); il.Emit(OpCodes.Ldc_I4, DefaultCapacity); il.Emit(OpCodes.Ble_Un, inflate);
        il.Emit(OpCodes.Ldloc, size); il.Emit(OpCodes.Ldc_I4, MaxCapacity); il.Emit(OpCodes.Bgt_Un, inflate);
        il.Emit(OpCodes.Ldloc, size); il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ldloc, length); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Ldc_I8, DeflateMaxRatio); il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Bgt_Un, inflate);
        il.Emit(OpCodes.Ldloc, size); il.Emit(OpCodes.Stloc, capacity);
        // TagIO.FromStream(buf.ToMemoryStream(), true) with MemoryStream(capacity)
        il.Append(inflate);
        il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Call, toMemoryStream);
        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Newobj, gzipCtor);          // Ionic CompressionMode.Decompress, as FromStream
        il.Emit(OpCodes.Ldloc, capacity); il.Emit(OpCodes.Newobj, memoryStreamCtor); il.Emit(OpCodes.Stloc, ms);
        il.Emit(OpCodes.Ldloc, ms); il.Emit(OpCodes.Callvirt, copyTo);
        il.Emit(OpCodes.Ldloc, ms); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Callvirt, setPosition);
        il.Emit(OpCodes.Ldloc, ms); il.Emit(OpCodes.Newobj, readerCtor); il.Emit(OpCodes.Call, read);
        il.Emit(OpCodes.Ret);
        var problems = new List<string>();
        if (UnderflowingPops(helper, problems).Count != 0 || problems.Count != 0)
            throw new InvalidOperationException("TagIO.NxFromGzipBuffer: stack check failed: " + string.Join("; ", problems));

        var lp = load.Body.GetILProcessor();
        foreach (var i in removed) lp.Remove(i);
        call.Operand = helper;
        VerifyPatched(load, Text(load).Count(t => t.Contains("TagIO::FromStream")) == 0
            && body[body.IndexOf(call) - 1].OpCode == OpCodes.Ldloc_0, "WorldIO.Load call not replaced");
        Console.WriteLine($"FIX WorldIO.Load: TagIO.NxFromGzipBuffer inflates the world tag into a MemoryStream sized from the gzip footer ({helper.Body.Instructions.Count} instructions) instead of one doubling from 1 MiB");
    }

    static List<string> Text(MethodDefinition method) => method.Body.Instructions.Select(i => i.Operand is Instruction
        ? i.OpCode.Name.Replace(".s", "") : i.ToString().Substring(i.ToString().IndexOf(':') + 2)).ToList();
}
