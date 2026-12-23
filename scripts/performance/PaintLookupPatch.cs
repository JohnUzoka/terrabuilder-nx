using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Every tile and wall drawn into a render target looks its texture up in one of TilePaintSystemV2's
// dictionaries, painted or not (TryGetTileAndRequestIfNotReady, TryGetWallAndRequestIfNotReady). The
// keys are structs with Equals(Key) but no IEquatable<Key>, so the dictionaries use
// ObjectEqualityComparer, which boxes a key on every hit. On a Switch Lite at stock clocks those
// lookups were 4.5% of each tile render-target refresh (2026-12-01 traversal profile), plus the
// garbage. Each dictionary keyed by a TilePaintSystemV2 struct now gets a comparer that calls the
// key's own Equals(Key) and GetHashCode(): the same results without an allocation.
internal static partial class ViewAndPacingPatch
{
    internal static void ApplyPaintLookup(ModuleDefinition module)
    {
        const string DictionaryName = "System.Collections.Generic.Dictionary`2";
        const string ComparerName = "System.Collections.Generic.IEqualityComparer`1";
        var paint = module.GetType("Terraria.GameContent.TilePaintSystemV2")
            ?? throw new InvalidOperationException("TilePaintSystemV2 missing");
        var ctor = paint.Methods.Single(m => m.IsConstructor && !m.IsStatic && !m.HasParameters);
        // The module's own Dictionary(IEqualityComparer<TKey>) reference supplies the comparer
        // parameter type in the module's reference scope.
        var withComparer = module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(r =>
            r.Name == ".ctor" && r.DeclaringType is GenericInstanceType g && g.ElementType.FullName == DictionaryName &&
            r.Parameters.Count == 1 && r.Parameters[0].ParameterType is GenericInstanceType p &&
            p.ElementType.FullName == ComparerName)
            ?? throw new InvalidOperationException("no Dictionary(IEqualityComparer<TKey>) reference to reuse");
        var comparerParameter = withComparer.Parameters[0].ParameterType;
        var comparerType = ((GenericInstanceType)comparerParameter).ElementType;
        var objectCtor = new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true };

        var sites = ctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference r &&
            r.DeclaringType is GenericInstanceType g && g.ElementType.FullName == DictionaryName && r.Parameters.Count == 0 &&
            g.GenericArguments[0].Resolve() is TypeDefinition k && k.IsValueType && k.DeclaringType == paint).ToList();
        Require(sites.Count >= 2, $"expected TilePaintSystemV2's struct-keyed dictionaries, found {sites.Count}");
        // One comparer type per key: the two tree-foliage dictionaries share TreeFoliageVariantKey.
        var comparers = new Dictionary<string, MethodDefinition>();
        MethodDefinition ComparerCtor(TypeReference keyRef)
        {
            var key = keyRef.Resolve();
            if (comparers.TryGetValue(key.FullName, out var existing))
                return existing;
            var equals = key.Methods.Single(m => m.Name == "Equals" && !m.IsStatic && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.FullName == key.FullName && m.ReturnType.MetadataType == MetadataType.Boolean);
            var hash = key.Methods.Single(m => m.Name == "GetHashCode" && !m.IsStatic && !m.HasParameters);
            var keyComparer = new GenericInstanceType(comparerType);
            keyComparer.GenericArguments.Add(keyRef);

            var type = new TypeDefinition("", "Nx" + key.Name + "Comparer",
                TypeAttributes.NestedPrivate | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, module.TypeSystem.Object);
            type.Interfaces.Add(new InterfaceImplementation(keyComparer));
            paint.NestedTypes.Add(type);
            const MethodAttributes Slot = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot |
                MethodAttributes.Virtual | MethodAttributes.Final;

            var init = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            var initIl = init.Body.GetILProcessor();
            initIl.Emit(OpCodes.Ldarg_0);
            initIl.Emit(OpCodes.Call, objectCtor);
            initIl.Emit(OpCodes.Ret);
            type.Methods.Add(init);

            var eq = new MethodDefinition("Equals", Slot, module.TypeSystem.Boolean);
            eq.Parameters.Add(new ParameterDefinition("x", ParameterAttributes.None, keyRef));
            eq.Parameters.Add(new ParameterDefinition("y", ParameterAttributes.None, keyRef));
            var eqIl = eq.Body.GetILProcessor();
            eqIl.Emit(OpCodes.Ldarga_S, eq.Parameters[0]);
            eqIl.Emit(OpCodes.Ldarg_2);
            eqIl.Emit(OpCodes.Call, equals);
            eqIl.Emit(OpCodes.Ret);
            type.Methods.Add(eq);

            var getHash = new MethodDefinition("GetHashCode", Slot, module.TypeSystem.Int32);
            getHash.Parameters.Add(new ParameterDefinition("obj", ParameterAttributes.None, keyRef));
            var hashIl = getHash.Body.GetILProcessor();
            hashIl.Emit(OpCodes.Ldarga_S, getHash.Parameters[0]);
            hashIl.Emit(OpCodes.Call, hash);
            hashIl.Emit(OpCodes.Ret);
            type.Methods.Add(getHash);
            comparers.Add(key.FullName, init);
            return init;
        }

        var il = ctor.Body.GetILProcessor();
        foreach (var site in sites)
        {
            var dictionary = (GenericInstanceType)((MethodReference)site.Operand).DeclaringType;
            var keyedCtor = new MethodReference(".ctor", module.TypeSystem.Void, dictionary) { HasThis = true };
            keyedCtor.Parameters.Add(new ParameterDefinition(comparerParameter));
            il.InsertBefore(site, Instruction.Create(OpCodes.Newobj, ComparerCtor(dictionary.GenericArguments[0])));
            site.Operand = keyedCtor;
            Console.WriteLine($"FIX TilePaintSystemV2: {dictionary.GenericArguments[0].Name} dictionary compares keys without boxing");
        }
    }
}
