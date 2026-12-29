using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

// Autosave collections traced on a Switch Lite at stock clocks (NX_GC_TRACE, Fargo's Souls,
// 4200x1200 world): one autosave made five forced serial majors of about 480 ms (2.4 s). Four of
// them started at large-object allocations in TileIO.IOImpl.SaveData, once for tiles and once for
// walls: the 8 MiB step of its MemoryStream, which starts at 256 bytes and doubles to 16 MiB, and
// the 10 MB ToArray copy (2 bytes per tile plus a few for each modded tile or wall).
// SaveData now creates the MemoryStream with room for 2 bytes per tile plus 1/8 slack and 4 KiB,
// so a world whose modded tiles fit the slack allocates one buffer and its exact-length copy instead
// of the whole doubling chain. Larger amounts of modded data still grow the stream as before.
// The bytes written and the returned array are unchanged. On hardware the autosave had three
// majors (1.4 s); most of its frame stall is not GC (docs/testing.md).
static class WorldSaveBufferPatch
{
    public static void Apply(ModuleDefinition module)
    {
        var impl = module.GetTypes().Single(t => t.FullName == "Terraria.ModLoader.IO.TileIO/IOImpl`2");
        var save = impl.Methods.Single(m => m.Name == "SaveData" && m.HasBody);
        var body = save.Body;
        var first = body.Instructions[0];
        var main = module.GetType("Terraria.Main") ?? throw new InvalidOperationException("Terraria.Main not found");
        var maxX = main.Fields.Single(f => f.Name == "maxTilesX" && f.IsStatic && f.FieldType.MetadataType == MetadataType.Int32);
        var maxY = main.Fields.Single(f => f.Name == "maxTilesY" && f.IsStatic && f.FieldType.MetadataType == MetadataType.Int32);
        var sizedCtor = module.GetMemberReferences().OfType<MethodReference>()
            .FirstOrDefault(r => r.FullName == "System.Void System.IO.MemoryStream::.ctor(System.Int32)")
            ?? throw new InvalidOperationException("tModLoader.dll has no MemoryStream(int) reference");
        if (first.OpCode != OpCodes.Newobj || first.Operand is not MethodReference ctor
            || ctor.FullName != "System.Void System.IO.MemoryStream::.ctor()"
            || first.Next.OpCode != OpCodes.Stloc_0 || body.Variables[0].VariableType.FullName != "System.IO.MemoryStream"
            || body.Instructions.Count(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference r && r.DeclaringType.FullName == "System.IO.MemoryStream") != 1
            || body.Instructions.Count(i => i.Operand is MethodReference r && r.FullName == "System.Byte[] System.IO.MemoryStream::ToArray()") != 1
            || body.ExceptionHandlers.Count != 1 || body.ExceptionHandlers[0].TryStart == first
            || body.Instructions.Any(i => i.Operand == first))
            throw new InvalidOperationException("unexpected TileIO.IOImpl.SaveData shape");

        // capacity = 2 * maxTilesX * maxTilesY + maxTilesX * maxTilesY / 8 + 4096
        var il = body.GetILProcessor();
        foreach (var i in new[] {
            il.Create(OpCodes.Ldsfld, maxX), il.Create(OpCodes.Ldsfld, maxY), il.Create(OpCodes.Mul),
            il.Create(OpCodes.Ldc_I4_2), il.Create(OpCodes.Mul),
            il.Create(OpCodes.Ldsfld, maxX), il.Create(OpCodes.Ldsfld, maxY), il.Create(OpCodes.Mul),
            il.Create(OpCodes.Ldc_I4_3), il.Create(OpCodes.Shr), il.Create(OpCodes.Add),
            il.Create(OpCodes.Ldc_I4, 4096), il.Create(OpCodes.Add),
        })
            il.InsertBefore(first, i);
        first.Operand = sizedCtor;
        var problems = new List<string>();
        if (UnderflowingPops(save, problems).Count != 0 || problems.Count != 0)
            throw new InvalidOperationException("TileIO.IOImpl.SaveData: stack check failed: " + string.Join("; ", problems));
        VerifyPatched(save, body.Instructions[13] == first && first.Operand == sizedCtor, "MemoryStream capacity not set");
        Console.WriteLine("FIX TileIO.IOImpl.SaveData: MemoryStream sized for 2 bytes per tile plus 1/8 slack instead of doubling from 256 bytes");
    }
}
