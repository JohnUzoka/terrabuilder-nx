using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace HookScan;

public static class MethodBaseResolver
{
    public static Dictionary<Instruction, (int Entry, int Exit)> ComputeStackHeights(MethodDefinition method)
    {
        var dict = new Dictionary<Instruction, (int Entry, int Exit)>();
        if (!method.HasBody) return dict;

        int current = 0;
        foreach (var inst in method.Body.Instructions)
        {
            int entry = current;
            int pop = GetPopCount(inst);
            int push = GetPushCount(inst);
            current = Math.Max(0, current - pop + push);
            dict[inst] = (entry, current);
        }
        return dict;
    }

    public static Instruction? FindArgumentProducer(
        MethodDefinition method, 
        Instruction consumerInst, 
        int argIndex, 
        int totalArgs, 
        Dictionary<Instruction, (int Entry, int Exit)> heights)
    {
        if (!heights.TryGetValue(consumerInst, out var h)) return null;
        int targetSlot = h.Entry - totalArgs + argIndex;
        int targetExit = targetSlot + 1;

        var inst = consumerInst.Previous;
        while (inst != null)
        {
            if (heights.TryGetValue(inst, out var ih) && ih.Exit == targetExit)
            {
                return inst;
            }
            inst = inst.Previous;
        }
        return null;
    }

    public static bool TryResolveMethodBase(
        MethodDefinition method,
        Instruction? inst,
        Dictionary<Instruction, (int Entry, int Exit)> heights,
        out string targetType,
        out string targetMethod)
        => TryResolveMethodBase(method, inst, heights, out targetType, out targetMethod, out _);

    // predicate is set instead of targetMethod when the target is picked from a whole type by a
    // closed predicate over Type.GetMethods() (Case 6); the caller evaluates it against the type.
    public static bool TryResolveMethodBase(
        MethodDefinition method,
        Instruction? inst,
        Dictionary<Instruction, (int Entry, int Exit)> heights,
        out string targetType,
        out string targetMethod,
        out MethodDefinition? predicate)
    {
        targetType = "";
        targetMethod = "";
        predicate = null;
        if (inst == null) return false;

        // If inst is ldloc, find preceding stloc
        if (IsLdloc(inst, out int locIndex))
        {
            var stloc = FindPrecedingStloc(inst, locIndex);
            if (stloc != null)
            {
                var producer = FindArgumentProducer(method, stloc, 0, 1, heights);
                return TryResolveMethodBase(method, producer, heights, out targetType, out targetMethod, out predicate);
            }
        }

        // Handle stsfld
        if (inst.OpCode == OpCodes.Stsfld)
        {
            return TryResolveMethodBase(method, inst.Previous, heights, out targetType, out targetMethod, out predicate);
        }

        // Handle pop from delegate caching branch
        if (inst.OpCode == OpCodes.Pop)
        {
            var prev = inst.Previous;
            while (prev != null && (prev.OpCode == OpCodes.Pop || prev.OpCode == OpCodes.Nop || 
                   prev.OpCode.FlowControl == FlowControl.Branch || prev.OpCode.FlowControl == FlowControl.Cond_Branch ||
                   prev.OpCode == OpCodes.Dup || (prev.OpCode == OpCodes.Ldsfld && prev.Operand?.ToString()?.Contains("Method") != true)))
            {
                prev = prev.Previous;
            }
            if (prev != null)
            {
                if (TryResolveMethodBase(method, prev, heights, out targetType, out targetMethod, out predicate))
                    return true;
            }
            // A cached-delegate block (`ldsfld cache; dup; brtrue.s USE; pop; <construct>; dup;
            // stsfld cache; USE:`) pops its own dup, so this pop is not a producer at all: the stack
            // value the hook call consumes is produced at the branch target. The rewind above walks
            // past the branch and dead-ends, so retry at the target.
            var branch = inst.Previous;
            if (branch != null && branch.OpCode.FlowControl == FlowControl.Cond_Branch
                && branch.Operand is Instruction use)
            {
                return TryResolveMethodBase(method, use, heights, out targetType, out targetMethod, out predicate);
            }
        }

        // Handle dup
        if (inst.OpCode == OpCodes.Dup)
        {
            return TryResolveMethodBase(method, inst.Previous, heights, out targetType, out targetMethod);
        }

        // Handle ldsfld
        if (inst.OpCode == OpCodes.Ldsfld && inst.Operand is FieldReference sfr)
        {
            var fieldDef = sfr.Resolve();
            if (fieldDef != null)
            {
                foreach (var m in fieldDef.DeclaringType.Methods)
                {
                    if (!m.HasBody) continue;
                    var mHeights = ComputeStackHeights(m);
                    foreach (var i in m.Body.Instructions)
                    {
                        if (i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference sst && sst.FullName == sfr.FullName)
                        {
                            var producer = FindArgumentProducer(m, i, 0, 1, mHeights);
                            if (TryResolveMethodBase(m, producer, mHeights, out targetType, out targetMethod))
                                return true;
                        }
                    }
                }
            }
        }

        // If inst is ldfld, check if it's a compiler-generated closure field
        if (inst.OpCode == OpCodes.Ldfld && inst.Operand is FieldReference fr)
        {
            // Look for stfld to this field in the declaring type's methods or enclosing methods
            var fieldDef = fr.Resolve();
            if (fieldDef != null)
            {
                var searchTypes = new List<TypeDefinition> { fieldDef.DeclaringType };
                if (fieldDef.DeclaringType.DeclaringType != null) searchTypes.Add(fieldDef.DeclaringType.DeclaringType);
                foreach (var st in searchTypes)
                {
                    foreach (var m in st.Methods)
                    {
                        if (!m.HasBody) continue;
                        var mHeights = ComputeStackHeights(m);
                        foreach (var i in m.Body.Instructions)
                        {
                            if (i.OpCode == OpCodes.Stfld && i.Operand is FieldReference ssfr && ssfr.FullName == fr.FullName)
                            {
                                var producer = FindArgumentProducer(m, i, 1, 2, mHeights);
                                if (TryResolveMethodBase(m, producer, mHeights, out targetType, out targetMethod))
                                    return true;
                            }
                        }
                    }
                }
            }
        }
        // Case 1: call GetMethod
        if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt) && inst.Operand is MethodReference mr && mr.Name == "GetMethod")
        {
            int numArgs = mr.Parameters.Count + (mr.HasThis ? 1 : 0);
            var typeProducer = mr.HasThis ? FindArgumentProducer(method, inst, 0, numArgs, heights) : null;
            var nameProducer = FindArgumentProducer(method, inst, mr.HasThis ? 1 : 0, numArgs, heights);

            if (typeProducer != null)
            {
                // Trace type producer
                if ((typeProducer.OpCode == OpCodes.Call || typeProducer.OpCode == OpCodes.Callvirt) &&
                    typeProducer.Operand is MethodReference typeMr && typeMr.Name == "GetTypeFromHandle")
                {
                    var ldtoken = FindArgumentProducer(method, typeProducer, 0, 1, heights);
                    if (ldtoken != null && ldtoken.OpCode == OpCodes.Ldtoken && ldtoken.Operand is TypeReference tr)
                    {
                        targetType = tr.FullName;
                    }
                }
            }

            if (nameProducer != null && nameProducer.OpCode == OpCodes.Ldstr && nameProducer.Operand is string s)
            {
                targetMethod = s;
            }

            return !string.IsNullOrEmpty(targetType) && !string.IsNullOrEmpty(targetMethod);
        }

        // Case 2: ldtoken MethodReference -> GetMethodFromHandle
        if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt) && inst.Operand is MethodReference gmfh && gmfh.Name == "GetMethodFromHandle")
        {
            var ldtoken = FindArgumentProducer(method, inst, 0, gmfh.Parameters.Count, heights);
            if (ldtoken != null && ldtoken.OpCode == OpCodes.Ldtoken && ldtoken.Operand is MethodReference targetMr)
            {
                targetType = targetMr.DeclaringType.FullName;
                targetMethod = targetMr.Name;
                return true;
            }
        }

        // Case 3: ldtoken MethodReference directly
        if (inst.OpCode == OpCodes.Ldtoken && inst.Operand is MethodReference directMr)
        {
            targetType = directMr.DeclaringType.FullName;
            targetMethod = directMr.Name;
            return true;
        }

        // Case 4: the MethodBase comes from a non-public wrapper in the same assembly that calls
        // exactly one System.Type::GetMethod on a ldtoken'd type (Daybreak's C# local functions
        // around typeof(X).GetMethod(name, flags)). The wrapper's name operand must be a literal or
        // one of its parameters, which the call site supplies as a literal ldstr.
        if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt)
            && inst.Operand is MethodReference wrapperMr
            && wrapperMr.DeclaringType.Scope == method.DeclaringType.Scope
            && TryResolveReflectionWrapper(method, inst, heights, wrapperMr, out targetType, out targetMethod))
        {
            return true;
        }

        // Case 5: typeof(T).GetProperty(name).GetGetMethod() (or the cached-property variant): the
        // MethodBase is PropertyInfo::get_GetMethod/GetGetMethod, whose own operand is a
        // Type::GetProperty on a ldtoken'd type with a literal name; the target method is get_<name>.
        if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt)
            && inst.Operand is MethodReference getterCall
            && getterCall.DeclaringType.FullName == "System.Reflection.PropertyInfo"
            && (getterCall.Name == "get_GetMethod" || getterCall.Name == "GetGetMethod")
            && TryResolveGetProperty(method, inst, heights, out targetType, out string propName))
        {
            targetMethod = "get_" + propName;
            return true;
        }

        // Case 6: typeof(T).GetMethods().Single(predicate) (HookLoader's AddContent pick): resolve
        // the ldtoken'd type and evaluate the closed predicate over its methods; only a single match
        // proves which overload the mod takes at runtime. The declaring type of the candidate is
        // resolved by the scanner (it needs the tML assembly here), so this reports the search type.
        if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt)
            && inst.Operand is MethodReference linq && (linq.Name == "Single" || linq.Name == "FirstOrDefault")
            && linq.Parameters.Count == 2)
        {
            // The stack-height producer search can mis-pair the source through a cached-delegate
            // block sitting between the two arguments, so take the nearest preceding
            // Type::GetMethods call instead: emitted IL puts the sequence receiver first, and a
            // second GetMethods between it and the pick would be a different (nested-LINQ) shape
            // this resolver does not handle.
            var source = inst.Previous;
            while (source != null && !((source.OpCode == OpCodes.Call || source.OpCode == OpCodes.Callvirt)
                       && source.Operand is MethodReference candidate && candidate.DeclaringType.FullName == "System.Type"
                       && candidate.Name == "GetMethods"))
                source = source.Previous;
            if (source != null && source.Operand is MethodReference getMethods)
            {
                var typeProducer = getMethods.HasThis
                    ? FindArgumentProducer(method, source, 0, getMethods.Parameters.Count + 1, heights) : null;
                if (typeProducer != null
                    && (typeProducer.OpCode == OpCodes.Call || typeProducer.OpCode == OpCodes.Callvirt)
                    && typeProducer.Operand is MethodReference gth2 && gth2.Name == "GetTypeFromHandle")
                {
                    var token2 = FindArgumentProducer(method, typeProducer, 0, 1, heights);
                    if (token2 != null && token2.OpCode == OpCodes.Ldtoken && token2.Operand is TypeReference tr2)
                    {
                        targetType = tr2.FullName;
                        // Same mis-pairing reason as the source above: scan back for the delegate's
                        // ldftn, requiring the predicate signature (one reflection candidate in,
                        // Boolean out) so an unrelated lambda cannot be mistaken for the pick test.
                        MethodDefinition? predicateDef = null;
                        for (var probe = inst.Previous; probe != null && predicateDef == null; probe = probe.Previous)
                        {
                            if (probe.OpCode != OpCodes.Ldftn || probe.Operand is not MethodReference lr) continue;
                            if (lr.ReturnType.FullName != "System.Boolean" || lr.Parameters.Count != 1) continue;
                            if (!lr.Parameters[0].ParameterType.FullName.StartsWith("System.Reflection.Method", StringComparison.Ordinal)) continue;
                            predicateDef = lr.Resolve();
                        }
                        if (predicateDef != null)
                        {
                            predicate = predicateDef;
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    static bool TryResolveGetProperty(MethodDefinition caller, Instruction getPropertyUser,
        Dictionary<Instruction, (int Entry, int Exit)> heights, out string targetType, out string propertyName)
    {
        targetType = "";
        propertyName = "";
        var propProducer = FindArgumentProducer(caller, getPropertyUser, 0,
            getPropertyUser.Operand is MethodReference gm && gm.Name == "GetGetMethod"
                ? gm.Parameters.Count + (gm.HasThis ? 1 : 0) : 1, heights);
        if (propProducer == null || (propProducer.OpCode != OpCodes.Call && propProducer.OpCode != OpCodes.Callvirt)
            || propProducer.Operand is not MethodReference pg || pg.DeclaringType.FullName != "System.Type"
            || pg.Name != "GetProperty") return false;
        int pgArgs = pg.Parameters.Count + (pg.HasThis ? 1 : 0);
        var typeProducer = pg.HasThis ? FindArgumentProducer(caller, propProducer, 0, pgArgs, heights) : null;
        if (typeProducer == null
            || (typeProducer.OpCode != OpCodes.Call && typeProducer.OpCode != OpCodes.Callvirt)
            || typeProducer.Operand is not MethodReference gth || gth.Name != "GetTypeFromHandle") return false;
        var token = FindArgumentProducer(caller, typeProducer, 0, 1, heights);
        if (token == null || token.OpCode != OpCodes.Ldtoken || token.Operand is not TypeReference tr) return false;
        var nameProducer = FindArgumentProducer(caller, propProducer, pg.HasThis ? 1 : 0, pgArgs, heights);
        if (nameProducer == null || nameProducer.OpCode != OpCodes.Ldstr) return false;
        targetType = tr.FullName;
        propertyName = (string)nameProducer.Operand;
        return true;
    }

    static bool TryResolveReflectionWrapper(
        MethodDefinition caller, Instruction callInst,
        Dictionary<Instruction, (int Entry, int Exit)> heights, MethodReference wrapperMr,
        out string targetType, out string targetMethod)
    {
        targetType = "";
        targetMethod = "";
        var wrapper = wrapperMr.Resolve();
        if (wrapper == null || !wrapper.HasBody || wrapper.IsPublic) return false;
        var ret = wrapper.ReturnType.FullName;
        if (ret != "System.Reflection.MethodInfo" && ret != "System.Reflection.MethodBase"
            && ret != "System.Reflection.PropertyInfo") return false;

        var reflectionCalls = wrapper.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
                && i.Operand is MethodReference r && r.DeclaringType.FullName == "System.Type"
                && (r.Name == "GetMethod" || r.Name == "GetProperty"))
            .ToList();
        if (reflectionCalls.Count != 1) return false;
        var inner = reflectionCalls[0];
        var innerMr = (MethodReference)inner.Operand;
        var wrapperHeights = ComputeStackHeights(wrapper);
        int innerArgs = innerMr.Parameters.Count + (innerMr.HasThis ? 1 : 0);

        var typeProducer = innerMr.HasThis
            ? FindArgumentProducer(wrapper, inner, 0, innerArgs, wrapperHeights) : null;
        if (typeProducer == null
            || (typeProducer.OpCode != OpCodes.Call && typeProducer.OpCode != OpCodes.Callvirt)
            || typeProducer.Operand is not MethodReference typeMr || typeMr.Name != "GetTypeFromHandle")
            return false;
        var typeToken = FindArgumentProducer(wrapper, typeProducer, 0, 1, wrapperHeights);
        if (typeToken == null || typeToken.OpCode != OpCodes.Ldtoken || typeToken.Operand is not TypeReference tr)
            return false;

        var nameProducer = FindArgumentProducer(wrapper, inner, innerMr.HasThis ? 1 : 0, innerArgs, wrapperHeights);
        string? name = null;
        if (nameProducer != null && nameProducer.OpCode == OpCodes.Ldstr)
        {
            name = (string)nameProducer.Operand;
        }
        else if (nameProducer != null && IsLdarg(nameProducer, out int argSlot))
        {
            // Parameter index within the wrapper's declared parameters (ldarg.0 is `this` when HasThis);
            // at the call site that parameter is argument (index + 1) when the wrapper has an instance.
            int paramIndex = argSlot - (wrapperMr.HasThis ? 1 : 0);
            if (paramIndex < 0) return false;
            var outerProducer = FindArgumentProducer(caller, callInst,
                paramIndex + (wrapperMr.HasThis ? 1 : 0),
                wrapperMr.Parameters.Count + (wrapperMr.HasThis ? 1 : 0), heights);
            if (outerProducer != null && outerProducer.OpCode == OpCodes.Ldstr)
                name = (string)outerProducer.Operand;
        }
        if (name == null) return false;

        var after = inner.Next;
        bool propertyGetter = after != null
            && (after.OpCode == OpCodes.Callvirt || after.OpCode == OpCodes.Call)
            && after.Operand is MethodReference getterMr
            && getterMr.DeclaringType.FullName == "System.Reflection.PropertyInfo"
            && (getterMr.Name == "get_GetMethod" || getterMr.Name == "GetGetMethod");
        if (propertyGetter)
        {
            if (innerMr.Name != "GetProperty") return false;
            targetMethod = "get_" + name;
        }
        else
        {
            if (innerMr.Name != "GetMethod") return false;
            targetMethod = name;
        }
        targetType = tr.FullName;
        return true;
    }

    static bool IsLdarg(Instruction inst, out int slot)
    {
        slot = -1;
        var op = inst.OpCode;
        if (op == OpCodes.Ldarg_0) { slot = 0; return true; }
        if (op == OpCodes.Ldarg_1) { slot = 1; return true; }
        if (op == OpCodes.Ldarg_2) { slot = 2; return true; }
        if (op == OpCodes.Ldarg_3) { slot = 3; return true; }
        if ((op == OpCodes.Ldarg || op == OpCodes.Ldarg_S) && inst.Operand is ParameterDefinition p)
        {
            slot = p.Index + (p.Method?.HasThis ?? false ? 1 : 0);
            return true;
        }
        return false;
    }

    // A closed reflection predicate (Linq Single/FirstOrDefault over Type.GetMethods()): literal
    // tests over the candidate wired by a Roslyn `&&` short-circuit (`ldarg; <test>; brfalse <end>;
    // ...; ret`). Each segment is a reflection getter call plus either a string-literal equality
    // test or an optional `ldc.i4.0; ceq` negation; anything else is not a closed predicate. The
    // branch targets need no tracking: a failed segment routes to the false return, and evaluating
    // every test conjunctionally yields the runtime answer (Daybreak: Mod.GetMethods().Single(m =>
    // m.Name.Equals("AddContent") && !m.IsGenericMethod)).
    public static bool TryEvaluateClosedPredicate(MethodDefinition predicate, MethodDefinition candidate)
    {
        if (!predicate.HasBody || predicate.Parameters.Count != 1) return false;
        var ins = predicate.Body.Instructions;
        for (int i = 0; i < ins.Count; i++)
        {
            var inst = ins[i];
            if ((inst.OpCode != OpCodes.Call && inst.OpCode != OpCodes.Callvirt)
                || inst.Operand is not MethodReference mr) continue;
            switch (mr.DeclaringType.FullName)
            {
                case "System.Reflection.MemberInfo" when mr.Name == "get_Name":
                {
                    // Roslyn emits get_Name, then the literal, then String::Equals/op_Equality.
                    string? literal = null;
                    int step = 0;
                    if (i + 2 < ins.Count && ins[i + 1].OpCode == OpCodes.Ldstr
                        && ins[i + 2].Operand is MethodReference eq
                        && eq.DeclaringType.FullName == "System.String"
                        && (eq.Name == "Equals" || eq.Name == "op_Equality"))
                    {
                        literal = (string)ins[i + 1].Operand!;
                        step = 2;
                    }
                    if (literal == null) return false;
                    if (literal != candidate.Name) return false;
                    i += step;
                    break;
                }
                case "System.Reflection.MethodBase" when mr.Name is "get_IsGenericMethod" or "get_IsStatic" or "get_IsPublic":
                {
                    bool negated = false;
                    if (i + 2 < ins.Count && ins[i + 1].OpCode == OpCodes.Ldc_I4_0 && ins[i + 2].OpCode == OpCodes.Ceq)
                    {
                        negated = true;
                        i += 2;
                    }
                    bool actual = mr.Name switch
                    {
                        "get_IsGenericMethod" => candidate.HasGenericParameters,
                        "get_IsStatic" => candidate.IsStatic,
                        _ => candidate.IsPublic,
                    };
                    if (actual == negated) return false;
                    break;
                }
                default:
                    return false;
            }
        }
        return true;
    }

    public static MethodReference? ResolveDelegateMethod(
        MethodDefinition method, 
        Instruction? inst, 
        Dictionary<Instruction, (int Entry, int Exit)> heights)
    {
        if (inst == null) return null;

        if (inst.OpCode == OpCodes.Stsfld || inst.OpCode == OpCodes.Dup)
            return ResolveDelegateMethod(method, inst.Previous, heights);

        if (inst.OpCode == OpCodes.Ldftn && inst.Operand is MethodReference mr)
            return mr;

        if (inst.OpCode == OpCodes.Ldsfld && inst.Operand is FieldReference sfr)
        {
            var fieldDef = sfr.Resolve();
            if (fieldDef != null)
            {
                // Cache fields live in a nested <>c display class, but their stsfld runs in the
                // enclosing type's method; search both.
                var searchTypes = new List<TypeDefinition> { fieldDef.DeclaringType };
                if (fieldDef.DeclaringType.DeclaringType != null)
                    searchTypes.Add(fieldDef.DeclaringType.DeclaringType);
                foreach (var st in searchTypes)
                foreach (var m in st.Methods)
                {
                    if (!m.HasBody) continue;
                    var mHeights = ComputeStackHeights(m);
                    foreach (var i in m.Body.Instructions)
                    {
                        if (i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference sst && sst.FullName == sfr.FullName)
                        {
                            var producer = FindArgumentProducer(m, i, 0, 1, mHeights);
                            var res = ResolveDelegateMethod(m, producer, mHeights);
                            if (res != null) return res;
                        }
                    }
                }
            }
        }
        if (inst.OpCode == OpCodes.Newobj && inst.Operand is MethodReference ctorMr && 
            ctorMr.Parameters.Count == 2 && ctorMr.Parameters[1].ParameterType.FullName == "System.IntPtr")
        {
            // delegate ctor takes (object this, IntPtr method)
            var ftnProducer = FindArgumentProducer(method, inst, 1, 2, heights);
            if (ftnProducer != null && ftnProducer.OpCode == OpCodes.Ldftn && ftnProducer.Operand is MethodReference targetM)
                return targetM;
        }

        if (IsLdloc(inst, out int locIndex))
        {
            var stloc = FindPrecedingStloc(inst, locIndex);
            if (stloc != null)
            {
                var producer = FindArgumentProducer(method, stloc, 0, 1, heights);
                return ResolveDelegateMethod(method, producer, heights);
            }
        }

        return null;
    }

    public static bool UsesEmitDelegate(MethodDefinition? method, HashSet<string>? visited = null)
    {
        if (method == null || !method.HasBody) return false;
        visited ??= new HashSet<string>();
        if (!visited.Add(method.FullName)) return false;

        foreach (var inst in method.Body.Instructions)
        {
            if ((inst.OpCode == OpCodes.Call || inst.OpCode == OpCodes.Callvirt) && inst.Operand is MethodReference mr)
            {
                if (mr.DeclaringType.FullName.Contains("ILCursor") && mr.Name == "EmitDelegate")
                    return true;

                // Check called helper methods within same assembly
                if (mr.DeclaringType.Scope == method.DeclaringType.Scope)
                {
                    var calledDef = mr.Resolve();
                    if (calledDef != null && UsesEmitDelegate(calledDef, visited))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsLdloc(Instruction inst, out int index)
    {
        index = -1;
        var op = inst.OpCode;
        if (op == OpCodes.Ldloc_0) { index = 0; return true; }
        if (op == OpCodes.Ldloc_1) { index = 1; return true; }
        if (op == OpCodes.Ldloc_2) { index = 2; return true; }
        if (op == OpCodes.Ldloc_3) { index = 3; return true; }
        if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S)
        {
            if (inst.Operand is VariableDefinition vd) { index = vd.Index; return true; }
        }
        return false;
    }

    private static Instruction? FindPrecedingStloc(Instruction consumer, int locIndex)
    {
        var inst = consumer.Previous;
        while (inst != null)
        {
            var op = inst.OpCode;
            if (op == OpCodes.Stloc_0 && locIndex == 0) return inst;
            if (op == OpCodes.Stloc_1 && locIndex == 1) return inst;
            if (op == OpCodes.Stloc_2 && locIndex == 2) return inst;
            if (op == OpCodes.Stloc_3 && locIndex == 3) return inst;
            if ((op == OpCodes.Stloc || op == OpCodes.Stloc_S) && inst.Operand is VariableDefinition vd && vd.Index == locIndex) return inst;
            inst = inst.Previous;
        }
        return null;
    }

    private static int GetPopCount(Instruction inst)
    {
        var op = inst.OpCode;
        if (op == OpCodes.Call || op == OpCodes.Callvirt)
        {
            var mr = (MethodReference)inst.Operand;
            int count = mr.Parameters.Count;
            if (mr.HasThis) count++;
            return count;
        }
        if (op == OpCodes.Newobj)
        {
            var mr = (MethodReference)inst.Operand;
            return mr.Parameters.Count;
        }
        if (op == OpCodes.Ret) return 0;
        return op.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
            _ => 0
        };
    }

    private static int GetPushCount(Instruction inst)
    {
        var op = inst.OpCode;
        if (op == OpCodes.Call || op == OpCodes.Callvirt)
        {
            var mr = (MethodReference)inst.Operand;
            return mr.ReturnType.FullName == "System.Void" ? 0 : 1;
        }
        if (op == OpCodes.Newobj) return 1;
        return op.StackBehaviourPush switch
        {
            StackBehaviour.Push0 => 0,
            StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
            StackBehaviour.Push1_push1 => 2,
            _ => 0
        };
    }
}
