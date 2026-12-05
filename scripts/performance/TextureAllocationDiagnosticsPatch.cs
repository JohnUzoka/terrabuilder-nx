using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class ViewAndPacingPatch
{
    static (MethodReference Configure, MethodReference Flush) PatchTextureAllocationDiagnostics(ModuleDefinition game, ModuleDefinition fna)
    {
        var probe = new TypeDefinition("FNA.NX", "TextureAllocationDiagnostics",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            fna.TypeSystem.Object);
        fna.Types.Add(probe);
        var runtime = InjectRuntime(fna, probe, typeof(TextureAllocationDiagnosticsTemplate));
        var enabled = probe.Fields.Single(f => f.Name == "_NXPerfTextureEnabled");
        var request = runtime["_NXPerfTextureRequest"];
        var enabledInGame = game.ImportReference(enabled);
        var requestInGame = game.ImportReference(request);
        var changed = new HashSet<MethodDefinition>();

        void Track(MethodDefinition method, Instruction site, TextureAllocationSite kind, int elementSize = 1)
        {
            Require(site.Previous?.OpCode.OpCodeType != OpCodeType.Prefix, "unsupported texture allocation prefix in " + method.FullName);
            // Keep the branch/EH anchor, receiver, argument and original operation. On
            // the disabled path this reaches the same newarr/callvirt without a probe
            // call, timing query or allocation. Enabled probes count attempts, not success.
            var original = site.OpCode == OpCodes.Newarr
                ? Instruction.Create(site.OpCode, (TypeReference)site.Operand)
                : Instruction.Create(site.OpCode, (MethodReference)site.Operand);
            bool inFna = method.Module == fna;
            site.OpCode = OpCodes.Volatile;
            site.Operand = null;
            InsertAfter(method, site,
                Instruction.Create(OpCodes.Ldsfld, inFna ? enabled : enabledInGame),
                Instruction.Create(OpCodes.Brfalse, original), Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Ldc_I4, elementSize), Instruction.Create(OpCodes.Ldc_I4, (int)kind),
                Instruction.Create(OpCodes.Call, inFna ? request : requestInGame), original);
            changed.Add(method);
        }

        static Instruction[] Arrays(MethodDefinition method, string element) => method.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Newarr && i.Operand is TypeReference t && t.FullName == element).ToArray();
        static Instruction[] Reads(MethodDefinition method) => Calls(method, "System.IO.BinaryReader", "ReadBytes")
            .Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference m && m.HasThis &&
                m.ReturnType.FullName == "System.Byte[]" && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32).ToArray();
        void TrackByteArray(MethodDefinition method, TextureAllocationSite kind)
        {
            var sites = Arrays(method, "System.Byte");
            Require(sites.Length == 1, "unexpected byte array requests in " + method.FullName);
            Track(method, sites[0], kind);
        }

        const string content = "Microsoft.Xna.Framework.Content.";
        const string graphics = "Microsoft.Xna.Framework.Graphics.";
        var xnb = Method(fna.GetType(content + "ContentManager"), "GetContentReaderFromXnb", content + "ContentReader",
            "System.String", "System.IO.Stream&", "System.IO.BinaryReader", "System.Char", "System.Action`1<System.IDisposable>");
        var xnbBuffers = Arrays(xnb, "System.Byte");
        Require(xnbBuffers.Length == 2 && xnbBuffers.All(i => i.Next?.Next?.Next?.Next?.Next?.Operand is MethodReference ctor &&
            ctor.FullName == "System.Void System.IO.MemoryStream::.ctor(System.Byte[],System.Int32,System.Int32,System.Boolean,System.Boolean)"),
            "unexpected decoded/compressed XNB buffers");
        Track(xnb, xnbBuffers[1], TextureAllocationSite.XnbCompressed);

        var decoder = fna.GetType(content + "LzxDecoder");
        var decoderCtor = Method(decoder, ".ctor", "System.Void", "System.Int32");
        var window = Arrays(decoderCtor, "System.Byte").Single(i => i.Next.OpCode == OpCodes.Stfld &&
            i.Next.Operand is FieldReference field && field.Name == "window");
        var windowField = (FieldReference)window.Next.Operand;
        var tables = Arrays(decoderCtor, "System.UInt16").Where(i => i.Next.OpCode == OpCodes.Stfld &&
            i.Next.Operand is FieldReference field && (field.Name == "MAINTREE_table" || field.Name == "LENGTH_table")).ToArray();
        Require(tables.Length == 2, "unexpected large LZX Huffman tables");
        var scratch = new[] { window, tables.Single(i => ((FieldReference)i.Next.Operand).Name == "MAINTREE_table"),
            tables.Single(i => ((FieldReference)i.Next.Operand).Name == "LENGTH_table") };
        var decoderState = decoder.Fields.Single(f => f.Name == "m_state");
        var pooled = new VariableDefinition(fna.TypeSystem.Object);
        decoderCtor.Body.Variables.Add(pooled);
        var ctorIl = decoderCtor.Body.GetILProcessor();
        var recycle = new MethodDefinition("_NXPerfRecycleLzxScratch", MethodAttributes.Assembly, fna.TypeSystem.Void);
        decoder.Methods.Add(recycle);
        var recycleIl = recycle.Body.GetILProcessor();
        for (int slot = 0; slot < scratch.Length; ++slot)
        {
            var allocation = scratch[slot];
            var store = allocation.Next;
            var field = (FieldReference)store.Operand;
            Require(field.DeclaringType.FullName == decoderState.FieldType.FullName && field.FieldType is ArrayType &&
                !decoderCtor.Body.HasExceptionHandlers &&
                !decoderCtor.Body.Instructions.Any(i => i.Operand == allocation ||
                    i.Operand is Instruction[] targets && targets.Contains(allocation)),
                "unsupported LZX scratch allocation control flow");
            var miss = Instruction.Create(OpCodes.Pop);
            foreach (var instruction in new[] {
                Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldc_I4, slot),
                Instruction.Create(OpCodes.Call, runtime["_NXPerfLzxTake"]), Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Brfalse, miss), Instruction.Create(OpCodes.Stloc, pooled),
                Instruction.Create(OpCodes.Pop), Instruction.Create(OpCodes.Ldloc, pooled),
                Instruction.Create(OpCodes.Castclass, field.FieldType), Instruction.Create(OpCodes.Br, store), miss,
            }) ctorIl.InsertBefore(allocation, instruction);
            Track(decoderCtor, allocation, field == windowField ? TextureAllocationSite.LzxWindow : TextureAllocationSite.LzxTrees,
                field == windowField ? 1 : 2);

            recycleIl.Emit(OpCodes.Ldarg_0);
            recycleIl.Emit(OpCodes.Ldflda, decoderState);
            recycleIl.Emit(OpCodes.Ldfld, field);
            recycleIl.Emit(OpCodes.Ldc_I4, slot);
            recycleIl.Emit(OpCodes.Call, runtime["_NXPerfLzxReturn"]);
        }
        recycleIl.Emit(OpCodes.Ret);

        var createDecoder = xnb.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference m && m.DeclaringType.FullName == decoder.FullName);
        var readers = xnb.Body.Instructions.Where(i => i.OpCode == OpCodes.Newobj &&
            i.Operand is MethodReference m && m.DeclaringType.FullName == content + "ContentReader").ToArray();
        var decompress = Calls(xnb, decoder.FullName, "Decompress").Single();
        Require(readers.Length == 2 && readers[0].Offset > decompress.Offset &&
            createDecoder.Next.Operand is VariableDefinition decoderLocal && decoderLocal.VariableType.FullName == decoder.FullName,
            "unexpected compressed XNB reader lifetime");
        PoolDecodedXnb(xnb, xnbBuffers[0], readers[0], readers[1], runtime, changed);
        // The decoder has written into a different MemoryStream. The resulting
        // ContentReader owns that output, never the decoder's scratch arrays.
        // Failed decodes publish no scratch; the original exception path is unchanged.
        InsertAfter(xnb, readers[0], Instruction.Create(OpCodes.Ldloc, (VariableDefinition)createDecoder.Next.Operand),
            Instruction.Create(OpCodes.Call, recycle));
        TrackByteArray(Method(decoder, "Decompress", "System.Int32", "System.IO.Stream", "System.Int32", "System.IO.Stream", "System.Int32"),
            TextureAllocationSite.LzxRawBlock);

        var textureRead = Method(fna.GetType(content + "Texture2DReader"), "Read", graphics + "Texture2D",
            content + "ContentReader", graphics + "Texture2D");
        var mipReads = Reads(textureRead);
        var getBuffer = Calls(textureRead, "Microsoft.Xna.Framework.FNAInternalExtensions", "TryGetBuffer");
        Require(mipReads.Length == 6 && mipReads.Take(4).All(i =>
            IsCall(i.Next, graphics + "X360TexUtil", "SwapColor") ||
            (i.Next?.Next?.Next?.Operand is MethodReference swap && swap.DeclaringType.FullName == graphics + "X360TexUtil" &&
                (swap.Name == "SwapDxt1" || swap.Name == "SwapDxt3" || swap.Name == "SwapDxt5"))) &&
            getBuffer.Length == 1 && getBuffer[0].Next.Operand is Instruction fallback && fallback == mipReads[5].Previous.Previous,
            "unexpected texture mip staging");
        for (int i = 0; i < 4; i++) Track(textureRead, mipReads[i], TextureAllocationSite.MipXboxRead);
        Track(textureRead, mipReads[4], TextureAllocationSite.MipDxtRead);
        Track(textureRead, mipReads[5], TextureAllocationSite.MipRead);

        var dxt = fna.GetType(graphics + "DxtUtil");
        var xbox = fna.GetType(graphics + "X360TexUtil");
        foreach (var format in new[] { "Dxt1", "Dxt3", "Dxt5" })
        {
            TrackByteArray(Method(dxt, "Decompress" + format, "System.Byte[]", "System.IO.Stream", "System.Int32", "System.Int32"),
                TextureAllocationSite.DxtRgba);
            TrackByteArray(Method(xbox, "Swap" + format, "System.Byte[]", "System.IO.Stream", "System.Int32", "System.Int32", "System.Int32"),
                TextureAllocationSite.XboxSwap);
        }
        TrackByteArray(Method(xbox, "SwapColor", "System.Byte[]", "System.IO.Stream", "System.Int32"), TextureAllocationSite.XboxSwap);

        // The tML .rawimg reader calls ReadRaw before the main-thread GPU upload.
        var raw = Method(game.GetType("Terraria.ModLoader.IO.ImageIO"), "ReadRaw", "System.Byte[]",
            "System.IO.Stream", "System.Int32&", "System.Int32&");
        Track(raw, Reads(raw).Single(), TextureAllocationSite.RawImgRgba);

        foreach (var method in changed) WidenBranches(method);
        Console.WriteLine("FIX XNB decoded buffer reuse and opt-in XNB/LZX/mip/rawimg allocation request counters");
        return (game.ImportReference(runtime["_NXPerfTextureConfigure"]), game.ImportReference(runtime["_NXPerfTextureFlush"]));
    }

    static void PoolDecodedXnb(MethodDefinition xnb, Instruction allocation, Instruction compressedReader,
        Instruction rawReader, Dictionary<string, MethodDefinition> runtime, HashSet<MethodDefinition> changed)
    {
        var module = xnb.Module;
        var readerType = module.GetType(((MethodReference)compressedReader.Operand).DeclaringType.FullName);
        var rawStore = rawReader.Next;
        var compressedStore = compressedReader.Next;
        var compressedExit = compressedStore.Next;
        var rawStart = compressedExit.Next;
        var tryStart = allocation.Previous;
        Require(!xnb.Body.HasExceptionHandlers && xnb.Body.InitLocals &&
            tryStart.OpCode.Code == Code.Ldloc_S && tryStart.Operand is VariableDefinition length &&
            length.VariableType.MetadataType == MetadataType.Int32 &&
            compressedStore.OpCode == OpCodes.Stloc_2 && rawStore.OpCode == OpCodes.Stloc_2 &&
            (compressedExit.OpCode == OpCodes.Br || compressedExit.OpCode == OpCodes.Br_S) &&
            compressedExit.Operand == rawStore.Next &&
            xnb.Body.Instructions.Count(i => i.Operand == rawStart &&
                (i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S)) == 1,
            "unexpected decoded XNB control flow");

        // The factory is private to ReadAsset<T>, which encloses the returned
        // reader and its synchronous ReadAsset<T>() / uploads in a using/finally.
        var readerCtor = ((MethodReference)compressedReader.Operand).FullName;
        var callers = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        Require(xnb.IsPrivate && readerType.IsSealed &&
            callers.Where(m => m.Body.Instructions.Any(i => i.Operand is MethodReference r &&
                r.Name == ".ctor" && r.FullName == readerCtor)).SequenceEqual(new[] { xnb }),
            "unexpected ContentReader constructor consumers");
        var caller = callers.Single(m => m.Body.Instructions.Any(i => IsCall(i, xnb.DeclaringType.FullName, xnb.Name)));
        var read = Calls(caller, readerType.FullName, "ReadAsset").Single();
        var close = Calls(caller, "System.IDisposable", "Dispose").First();
        Require(caller.DeclaringType == xnb.DeclaringType && caller.Name == "ReadAsset" &&
            caller.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally &&
                h.TryStart.Offset <= read.Offset && read.Offset < h.TryEnd.Offset &&
                h.HandlerStart.Offset <= close.Offset && close.Offset < h.HandlerEnd.Offset),
            "unexpected ContentReader disposal path");
        var ctor = readerType.Methods.Single(m => m.FullName == readerCtor);
        Require(readerType.BaseType.FullName == "System.IO.BinaryReader" &&
            Calls(ctor, readerType.BaseType.FullName, ".ctor").Single().Operand is MethodReference baseCtor &&
            baseCtor.Parameters.Count == 1 && baseCtor.Parameters[0].ParameterType.FullName == "System.IO.Stream" &&
            !readerType.Methods.Any(m => m.Name == "Dispose"), "unexpected ContentReader ownership");

        var owner = new FieldDefinition("_NXPerfXnbLease", FieldAttributes.Assembly, module.TypeSystem.Object);
        readerType.Fields.Add(owner);
        var lease = new VariableDefinition(module.TypeSystem.Object);
        xnb.Body.Variables.Add(lease);
        // Keep the exact MemoryStream type, flags, length and backing array length.
        // BinaryReader tests for that exact type; Texture2DReader gets its array via TryGetBuffer.
        allocation.OpCode = OpCodes.Ldloca;
        allocation.Operand = lease;
        InsertAfter(xnb, allocation, Instruction.Create(OpCodes.Call, runtime["_NXPerfXnbTake"]));
        InsertAfter(xnb, compressedReader, Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldloc, lease),
            Instruction.Create(OpCodes.Stfld, owner), Instruction.Create(OpCodes.Ldnull), Instruction.Create(OpCodes.Stloc, lease));

        // Only the compressed path takes a lease. If decode or construction fails
        // before ownership transfers, no consumer has seen the stream or its array.
        var handlerStart = Instruction.Create(OpCodes.Ldloc, lease);
        compressedExit.OpCode = OpCodes.Leave;
        InsertAfter(xnb, compressedExit, handlerStart,
            Instruction.Create(OpCodes.Call, runtime["_NXPerfXnbReturn"]), Instruction.Create(OpCodes.Endfinally));
        xnb.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart, TryEnd = handlerStart, HandlerStart = handlerStart, HandlerEnd = rawStart,
        });

        var dispose = new MethodDefinition("Dispose", MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        dispose.Parameters.Add(new ParameterDefinition("disposing", ParameterAttributes.None, module.TypeSystem.Boolean));
        readerType.Methods.Add(dispose);
        var baseDispose = new MethodReference("Dispose", module.TypeSystem.Void, readerType.BaseType) { HasThis = true };
        baseDispose.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        var il = dispose.Body.GetILProcessor();
        var done = Instruction.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, baseDispose);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, owner);
        il.Emit(OpCodes.Call, runtime["_NXPerfXnbRelease"]);
        il.Append(done);

        // All type readers, including registered creators and cached readers,
        // pass this point before Initialize/Read or shared resource fixups.
        var content = readerType.Namespace + ".";
        var loadReaders = Method(module.GetType(content + "ContentTypeReaderManager"), "LoadAssetReaders",
            content + "ContentTypeReader[]", readerType.FullName);
        var targetType = Calls(loadReaders, content + "ContentTypeReader", "get_TargetType");
        Require(targetType.Length == 2 && targetType[0].Previous.OpCode == OpCodes.Ldelem_Ref,
            "unexpected ContentTypeReader registration path");
        var getTargetType = Instruction.Create(targetType[0].OpCode, (MethodReference)targetType[0].Operand);
        targetType[0].OpCode = OpCodes.Dup;
        targetType[0].Operand = null;
        InsertAfter(loadReaders, targetType[0],
            Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldflda, owner),
            Instruction.Create(OpCodes.Call, runtime["_NXPerfXnbDisownIfCustom"]), getTargetType);

        changed.Add(xnb);
        changed.Add(loadReaders);
    }
}
