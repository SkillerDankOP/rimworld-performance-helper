using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal sealed class SealedTypeCheck : Optimization
{
    private static readonly MethodInfo Target = AccessTools.Method(typeof(GenTypes), nameof(GenTypes.IsSealedWithCache));
    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(SealedTypeCheck), nameof(Transpiler));

    public override string Id => "sealed-type-check";
    public override string Label => "Lock-free sealed type check in GetComp";
    public override string Description => "GenTypes.IsSealedWithCache takes a lock and a dictionary lookup on every GetComp<T>() miss. On .NET 10 Type.IsSealed is a flag read, so the cache is replaced by it.";

    protected override void Patch()
    {
        PerfMod.Harmony.Patch(Target, transpiler: new HarmonyMethod(Replacement));
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(Target, Replacement);
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> _)
    {
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(Type), nameof(Type.IsSealed)));
        yield return new CodeInstruction(OpCodes.Ret);
    }
}
