using Mono.Cecil;
using Mono.Cecil.Cil;
using static NxIl;

// BC7 mod textures. tModLoader reads a mod's .rawimg through ImageIO.ReadRaw (version 1: width,
// height, width*height*4 RGBA bytes) and RawImgReader.FromStream builds an RGBA8 Texture2D from
// it. scripts/tmod/texture_compress.py rewrites large images as version 2 (`<i32 2><i32 w><i32 h>
// <i32 payload length>` then BC7 blocks), a quarter of the memory: Fargo's Souls 2.0's 495 MB of
// textures took the newlib heap to 95% in hardware runs 10 and 11.
//
// 1. ImageIO.ReadRaw accepts version 1 or 2. For version 2 the byte count is the stored payload
//    length instead of w*h*4; everything else (the allocation diagnostics, the single ReadBytes) is
//    untouched.
// 2. RawImgReader.FromStream creates its texture through RawImgReader.NxCreate(device, w, h, data):
//    data.Length == w*h*4 is RGBA8 exactly as before (new Texture2D(device, w, h) + SetData), any
//    other length is the BC7 payload (new Texture2D(device, w, h, false, SurfaceFormat.Bc7EXT)).
//    The texture keeps its real width and height, so frames, origins and draw scale do not change.
//    FNA's Texture2D.SetData passes the whole array length to FNA3D, and its "enough data" check
//    needs only w*h bytes for BC7, which a payload rounded up to whole blocks always has.
// No other tModLoader or ReLogic code reads asset textures back (Texture2D.GetData is called only by
// CaptureCamera's screenshots) and none of the five Fargo mods does either.
static class TextureFormatPatch
{
    // SurfaceFormat.Bc7EXT, written into the IL below; checked against the FNA.dll NxFix patches.
    const int Bc7Ext = 23;

    public static void Apply(ModuleDefinition module, ModuleDefinition fna)
    {
        var format = fna.GetType("Microsoft.Xna.Framework.Graphics.SurfaceFormat")
            ?? throw new InvalidOperationException("SurfaceFormat not found in FNA.dll");
        Require(format.Fields.SingleOrDefault(f => f.Name == "Bc7EXT")?.Constant is int value && value == Bc7Ext,
            "SurfaceFormat.Bc7EXT is not " + Bc7Ext + " in FNA.dll");

        var imageIo = module.GetType("Terraria.ModLoader.IO.ImageIO")
            ?? throw new InvalidOperationException("ImageIO not found");
        var readRaw = imageIo.Methods.Single(m => m.Name == "ReadRaw" && m.HasBody && m.IsStatic);
        PatchReadRaw(readRaw);

        var reader = module.GetType("Terraria.ModLoader.Assets.RawImgReader")
            ?? throw new InvalidOperationException("RawImgReader not found");
        var moveNext = reader.NestedTypes.Single(t => t.Name.StartsWith("<FromStream>d__"))
            .Methods.Single(m => m.Name == "MoveNext" && m.HasBody);
        PatchCreation(module, reader, moveNext);
        Console.WriteLine("FIX RawImgReader: version 2 .rawimg images are BC7 (Bc7EXT) textures; version 1 is RGBA8 as before");
    }

    static void PatchReadRaw(MethodDefinition readRaw)
    {
        Require(readRaw.Parameters.Count == 3, "unexpected ReadRaw shape");
        var body = readRaw.Body;
        var code = body.Instructions;
        var version = body.Variables[1];
        Require(body.Variables[0].VariableType.FullName == "System.IO.BinaryReader" &&
                version.VariableType.MetadataType == MetadataType.Int32, "unexpected ReadRaw locals");
        Require(!code.Any(i => i.OpCode == OpCodes.Sub), "ReadRaw already patched");

        // `if (version != 1) throw ...`: ldloc.1; ldc.i4.1; beq OK  ->  (version - 1) <= 1 (unsigned), i.e. 1 or 2.
        var gate = code.Single(i => i.OpCode == OpCodes.Beq && i.Previous?.OpCode == OpCodes.Ldc_I4_1 &&
                                    i.Previous.Previous?.OpCode == OpCodes.Ldloc_1);
        var il = body.GetILProcessor();
        il.InsertBefore(gate, Instruction.Create(OpCodes.Sub));
        il.InsertBefore(gate, Instruction.Create(OpCodes.Ldc_I4_1));
        gate.OpCode = OpCodes.Ble_Un;

        // `ReadBytes(width * height * 4)`: after that multiplication, version 2 reads the payload length.
        var readInt32 = code.Single(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "ReadInt32" } &&
                                         i.Next?.OpCode == OpCodes.Stloc_1).Operand;
        var times4 = code.Single(i => i.OpCode == OpCodes.Mul && i.Previous?.OpCode == OpCodes.Ldc_I4_4);
        var afterCount = times4.Next;
        Require(afterCount != null && code.Count(i => i.Operand is MethodReference { Name: "ReadBytes" }) == 1,
            "unexpected ReadRaw byte read");
        var tail = times4;
        foreach (var instruction in new[]
        {
            Instruction.Create(OpCodes.Ldloc, version),
            Instruction.Create(OpCodes.Ldc_I4_2),
            Instruction.Create(OpCodes.Bne_Un, afterCount),
            Instruction.Create(OpCodes.Pop),
            Instruction.Create(OpCodes.Ldloc_0),
            Instruction.Create(OpCodes.Callvirt, (MethodReference)readInt32),
        })
        {
            il.InsertAfter(tail, instruction);
            tail = instruction;
        }
        WidenShortBranches(body);
        VerifyPatched(readRaw, true, "");
    }

    static void PatchCreation(ModuleDefinition module, TypeDefinition reader, MethodDefinition moveNext)
    {
        Require(!reader.Methods.Any(m => m.Name == "NxCreate"), "RawImgReader texture creation already patched");
        var code = moveNext.Body.Instructions;
        bool IsTexture2DCtor(Instruction i, int parameters) => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference { Name: ".ctor" } m &&
            m.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.Texture2D" && m.Parameters.Count == parameters;

        // newobj Texture2D(device, w, h); dup; ldarg.0; ldfld <data>; callvirt SetData<byte>(byte[])
        var create = code.Single(i => IsTexture2DCtor(i, 3));
        var dup = create.Next;
        var loadThis = dup.Next;
        var loadData = loadThis.Next;
        var setData = loadData.Next;
        Require(dup.OpCode == OpCodes.Dup && loadThis.OpCode == OpCodes.Ldarg_0 && loadData.OpCode == OpCodes.Ldfld &&
                loadData.Operand is FieldReference { Name: "<data>5__2" } &&
                setData.OpCode == OpCodes.Callvirt && setData.Operand is GenericInstanceMethod { Name: "SetData" } set &&
                set.GenericArguments.Single().MetadataType == MetadataType.Byte,
            "unexpected RawImgReader.FromStream texture creation");
        var ctor3 = (MethodReference)create.Operand;
        var dataField = (FieldReference)loadData.Operand;
        var setBytes = (MethodReference)setData.Operand;
        var ctor5 = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Where(i => IsTexture2DCtor(i, 5))
            .Select(i => (MethodReference)i.Operand)
            .FirstOrDefault(m => m.Parameters[3].ParameterType.MetadataType == MetadataType.Boolean &&
                                 m.Parameters[4].ParameterType.Name == "SurfaceFormat")
            ?? throw new InvalidOperationException("Texture2D(device, w, h, mipMap, format) is not referenced by tModLoader");

        // static Texture2D NxCreate(GraphicsDevice device, int width, int height, byte[] data)
        var helper = new MethodDefinition("NxCreate", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            ctor3.DeclaringType);
        helper.Parameters.Add(new ParameterDefinition("device", ParameterAttributes.None, ctor3.Parameters[0].ParameterType));
        helper.Parameters.Add(new ParameterDefinition("width", ParameterAttributes.None, module.TypeSystem.Int32));
        helper.Parameters.Add(new ParameterDefinition("height", ParameterAttributes.None, module.TypeSystem.Int32));
        helper.Parameters.Add(new ParameterDefinition("data", ParameterAttributes.None, new ArrayType(module.TypeSystem.Byte)));
        helper.Body.InitLocals = true;
        var texture = new VariableDefinition(ctor3.DeclaringType);
        helper.Body.Variables.Add(texture);
        var il = helper.Body.GetILProcessor();
        var compressed = Instruction.Create(OpCodes.Ldarg_0);
        var upload = Instruction.Create(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Bne_Un, compressed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Newobj, ctor3);
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Br, upload);
        il.Append(compressed);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4, Bc7Ext);
        il.Emit(OpCodes.Newobj, ctor5);
        il.Emit(OpCodes.Stloc_0);
        il.Append(upload);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Callvirt, setBytes);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ret);
        reader.Methods.Add(helper);

        // Reuse the five instruction slots: [device, w, h] + this.data -> NxCreate -> Texture2D.
        create.OpCode = OpCodes.Ldarg_0;
        create.Operand = null;
        dup.OpCode = OpCodes.Ldfld;
        dup.Operand = dataField;
        loadThis.OpCode = OpCodes.Call;
        loadThis.Operand = helper;
        loadData.OpCode = OpCodes.Nop;
        loadData.Operand = null;
        setData.OpCode = OpCodes.Nop;
        setData.Operand = null;
        VerifyPatched(moveNext, true, "");
        VerifyPatched(helper, true, "");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
