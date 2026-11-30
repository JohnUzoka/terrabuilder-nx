using Mono.Cecil;
using Mono.Cecil.Cil;
using static VanillaPerformanceIl;

// FNA stores Volume/Pitch/Pan in managed fields. Play applies Volume/Pitch to a new
// voice, but leaves its default matrix when Pan is zero: apply Pan at least once.
static class VanillaSoundSetterPatch
{
    public static void Apply(ModuleDefinition module)
    {
        var activeSound = module.GetType("Terraria.Audio.ActiveSound")
            ?? throw new InvalidOperationException("Terraria.Audio.ActiveSound not found");
        var update = activeSound.Methods.Single(m => m.Name == "Update" && m.HasBody);
        var volume = activeSound.Methods.Single(m => m.Name == "DetermineIntendedVolume" && m.HasBody);
        if (update.IsStatic || update.HasParameters || !IsVoid(update.ReturnType)
            || volume.IsStatic || volume.HasParameters || volume.ReturnType.MetadataType != MetadataType.Single)
            throw new InvalidOperationException("unexpected ActiveSound update/volume signature");
        var setters = new[] { update, volume }.SelectMany(method => method.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference
                { Name: "set_Pan" or "set_Volume" or "set_Pitch", DeclaringType.FullName: "Microsoft.Xna.Framework.Audio.SoundEffectInstance" })
            .Select(call => (Method: method, Call: call))).ToList();
        if (setters.Count != 3 || setters.Select(s => ((MethodReference)s.Call.Operand).Name).Distinct().Count() != 3
            || setters.Count(s => s.Method == update) != 2
            || setters.Single(s => s.Method == volume).Call.Operand is not MethodReference { Name: "set_Pan" }
            || update.Body.Instructions.Count(i => i.Operand is MethodReference { Name: "DetermineIntendedVolume", DeclaringType.FullName: "Terraria.Audio.ActiveSound" }) != 1)
            throw new InvalidOperationException("ActiveSound: expected Volume/Pitch in Update and Pan in DetermineIntendedVolume");
        if (activeSound.Fields.Any(f => f.Name == "_vanillaPanApplied")
            || activeSound.Methods.Any(m => m.Name.StartsWith("VanillaSet", StringComparison.Ordinal)))
            throw new InvalidOperationException("ActiveSound sound setters already patched");

        var soundType = ((MethodReference)setters[0].Call.Operand).DeclaringType;
        var fnaType = soundType.Resolve() ?? throw new InvalidOperationException("SoundEffectInstance does not resolve");
        var disposed = fnaType.Methods.Single(m => m.Name == "get_IsDisposed" && !m.IsStatic && !m.HasParameters);
        if (disposed.ReturnType.MetadataType != MetadataType.Boolean || !disposed.IsPublic)
            throw new InvalidOperationException("unexpected SoundEffectInstance.IsDisposed getter");
        var play = fnaType.Methods.Single(m => m.Name == "Play" && !m.IsStatic && !m.HasParameters && m.HasBody);
        if (!play.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "FAudioVoice_SetVolume" })
            || !play.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "UpdatePitch" })
            || !play.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "get_Pan" }))
            throw new InvalidOperationException("unexpected FNA SoundEffectInstance.Play voice initialization");

        // Reset first-Pan state if vanilla assigns a replacement instance (including another Play).
        var assign = activeSound.Methods.Single(m => m.Name == "set_Sound" && m.HasBody);
        var a = assign.Body.Instructions;
        if (assign.IsStatic || !IsVoid(assign.ReturnType) || assign.Parameters.Count != 1
            || assign.Parameters[0].ParameterType.FullName != soundType.FullName || a.Count != 4
            || a[0].OpCode != OpCodes.Ldarg_0 || a[1].OpCode != OpCodes.Ldarg_1
            || a[2].OpCode != OpCodes.Stfld || a[2].Operand is not FieldReference { Name: "<Sound>k__BackingField" }
            || a[3].OpCode != OpCodes.Ret || assign.Body.ExceptionHandlers.Count != 0)
            throw new InvalidOperationException("unexpected ActiveSound.set_Sound body");
        var panApplied = new FieldDefinition("_vanillaPanApplied", FieldAttributes.Private, module.TypeSystem.Boolean);
        activeSound.Fields.Add(panApplied);
        var assignIl = assign.Body.GetILProcessor();
        var first = a[0];
        assignIl.InsertBefore(first, assignIl.Create(OpCodes.Ldarg_0));
        assignIl.InsertBefore(first, assignIl.Create(OpCodes.Ldc_I4_0));
        assignIl.InsertBefore(first, assignIl.Create(OpCodes.Stfld, panApplied));

        // Play computes volume (and Pan) before creating the FNA voice in 1.4.5.8.
        // A pre-Play zero Pan must not suppress the first post-Play matrix update.
        var starts = activeSound.Methods.Where(m => m.Name is "Play" or "PlayLooped").ToList();
        if (starts.Count != 2)
            throw new InvalidOperationException("expected ActiveSound.Play and PlayLooped");
        foreach (var start in starts)
        {
            if (start.IsStatic || !start.HasBody || !IsVoid(start.ReturnType) || start.Body.ExceptionHandlers.Count != 0)
                throw new InvalidOperationException("unexpected ActiveSound playback method: " + start.FullName);
            var voiceCalls = start.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference
                { Name: "Play", HasThis: true, Parameters.Count: 0, DeclaringType.FullName: "Microsoft.Xna.Framework.Audio.SoundEffectInstance" }).ToList();
            if (voiceCalls.Count != 1 || voiceCalls[0].Next?.OpCode != OpCodes.Ldloc_0
                || voiceCalls[0].Next?.Next?.Operand is not MethodReference
                    { Name: "Track", DeclaringType.FullName: "Terraria.Audio.SoundInstanceGarbageCollector" })
                throw new InvalidOperationException("unexpected ActiveSound voice start/track sequence: " + start.FullName);
            WidenShortBranches(start.Body);
            var startIl = start.Body.GetILProcessor();
            var trackLoad = voiceCalls[0].Next;
            startIl.InsertBefore(trackLoad, startIl.Create(OpCodes.Ldarg_0));
            startIl.InsertBefore(trackLoad, startIl.Create(OpCodes.Ldc_I4_0));
            startIl.InsertBefore(trackLoad, startIl.Create(OpCodes.Stfld, panApplied));
            VerifyPatched(start, true, "");
        }

        WidenShortBranches(update.Body);
        WidenShortBranches(volume.Body);
        foreach (var site in setters)
        {
            var il = site.Method.Body.GetILProcessor();
            var call = site.Call;
            var setter = (MethodReference)call.Operand;
            var name = setter.Name.Substring("set_".Length);
            if (!setter.HasThis || setter.Parameters.Count != 1 || setter.Parameters[0].ParameterType.MetadataType != MetadataType.Single
                || !IsVoid(setter.ReturnType))
                throw new InvalidOperationException("unexpected SoundEffectInstance setter: " + setter.FullName);
            var resolved = fnaType.Methods.Single(m => m.Name == "get_" + name && !m.IsStatic && !m.HasParameters);
            var g = resolved.Body.Instructions;
            if (!resolved.IsPublic || resolved.ReturnType.MetadataType != MetadataType.Single || g.Count != 3
                || g[0].OpCode != OpCodes.Ldarg_0 || g[1].OpCode != OpCodes.Ldfld
                || g[1].Operand is not FieldReference field || field.Name != "INTERNAL_" + name.ToLowerInvariant()
                || field.FieldType.MetadataType != MetadataType.Single || g[2].OpCode != OpCodes.Ret)
                throw new InvalidOperationException("unexpected FNA managed getter: " + resolved.FullName);
            var getter = new MethodReference(resolved.Name, module.TypeSystem.Single, soundType) { HasThis = true };
            bool pan = name == "Pan";
            var helper = new MethodDefinition("VanillaSet" + name,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Void);
            helper.Parameters.Add(new ParameterDefinition("sound", ParameterAttributes.None, soundType));
            helper.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, module.TypeSystem.Single));
            if (pan)
                helper.Parameters.Add(new ParameterDefinition("activeSound", ParameterAttributes.None, activeSound));
            var h = helper.Body.GetILProcessor();
            var set = h.Create(OpCodes.Ldarg_0);
            var skip = h.Create(OpCodes.Ret);
            if (pan)
            {
                // The Pan setter throws on disposal even when its managed value is unchanged.
                h.Append(h.Create(OpCodes.Ldarg_0));
                h.Append(h.Create(OpCodes.Callvirt, new MethodReference("get_IsDisposed", module.TypeSystem.Boolean, soundType) { HasThis = true }));
                h.Append(h.Create(OpCodes.Brtrue, set));
                h.Append(h.Create(OpCodes.Ldarg_2));
                h.Append(h.Create(OpCodes.Ldfld, panApplied));
                h.Append(h.Create(OpCodes.Brfalse, set));
            }
            h.Append(h.Create(OpCodes.Ldarg_0));
            h.Append(h.Create(OpCodes.Callvirt, getter));
            h.Append(h.Create(OpCodes.Ldarg_1));
            h.Append(h.Create(OpCodes.Beq, skip)); // Unordered (NaN) values still reach FNA.
            h.Append(set);
            h.Append(h.Create(OpCodes.Ldarg_1));
            h.Append(h.Create(OpCodes.Callvirt, setter));
            if (pan)
            {
                h.Append(h.Create(OpCodes.Ldarg_2));
                h.Append(h.Create(OpCodes.Ldc_I4_1));
                h.Append(h.Create(OpCodes.Stfld, panApplied));
            }
            h.Append(skip);
            activeSound.Methods.Add(helper);
            VerifyPatched(helper, true, "");
            call.OpCode = OpCodes.Call;
            call.Operand = helper;
            if (pan)
                il.InsertBefore(call, il.Create(OpCodes.Ldarg_0));
        }
        VerifyPatched(assign, true, "");
        VerifyPatched(update, true, "");
        VerifyPatched(volume, true, "");
        Console.WriteLine("FIX vanilla ActiveSound setters: skip unchanged values; first post-Play Pan always reaches FNA");
    }
}
