using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace WaylithPerf;

internal sealed class HarIlScanFilter : Optimization
{
    private static readonly MethodInfo ReadBody = AccessTools.Method(typeof(PatchProcessor), nameof(PatchProcessor.ReadMethodBody), new[] { typeof(MethodBase) });
    private static readonly MemberInfo[] Wanted = { AccessTools.Field(typeof(RaceProperties), "body"), AccessTools.Method(typeof(PawnUtility), nameof(PawnUtility.GetPosture)) };
    private static readonly KeyValuePair<OpCode, object>[] Empty = Array.Empty<KeyValuePair<OpCode, object>>();
    private static HarIlScanFilter instance;
    private static long skipped, read;
    private Type type;
    private bool resolved;

    public override string Id => "har-il-scan-filter";
    public override string Label => "Humanoid Alien Races: skip IL reads of methods without the target";
    public override string Description => "AlienRace.HarmonyPatches' static constructor decodes the IL of every Assembly-CSharp method with PatchProcessor.ReadMethodBody to find uses of RaceProperties.body and PawnUtility.GetPosture, about 1.8 s of startup. Methods whose raw IL does not contain either metadata token cannot match, so they get an empty body; the rest are read as before.";
    public override bool Applicable => Resolve();

    public static string Stats => $"{read} read, {skipped} skipped";

    private bool Resolve()
    {
        if (!resolved)
        {
            resolved = true;
            type = AccessTools.TypeByName("AlienRace.HarmonyPatches");
        }
        return type?.TypeInitializer != null && Wanted.All(m => m != null);
    }

    protected override void Patch()
    {
        instance = this;
        PerfMod.Harmony.Patch(type.TypeInitializer, transpiler: new HarmonyMethod(typeof(HarIlScanFilter), nameof(Transpiler)));
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(type.TypeInitializer, AccessTools.Method(typeof(HarIlScanFilter), nameof(Transpiler)));
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(ReadBody))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(HarIlScanFilter), nameof(Read))) { labels = instruction.labels, blocks = instruction.blocks };
                continue;
            }
            yield return instruction;
        }
        if (replaced != 2)
        {
            throw new InvalidOperationException($"expected two ReadMethodBody calls in AlienRace.HarmonyPatches, found {replaced}");
        }
    }

    public static IEnumerable<KeyValuePair<OpCode, object>> Read(MethodBase method)
    {
        if (!MayReference(method))
        {
            skipped++;
            if (VerifyResults)
            {
                List<KeyValuePair<OpCode, object>> full = PatchProcessor.ReadMethodBody(method).ToList();
                instance.Record(!full.Any(il => Wanted.Any(w => il.Value?.Equals(w) ?? false)), () => $"{method.DeclaringType?.FullName}.{method.Name} references a target the raw scan missed");
            }
            return Empty;
        }
        read++;
        return PatchProcessor.ReadMethodBody(method);
    }

    private static bool MayReference(MethodBase method)
    {
        byte[] il;
        try
        {
            il = method.Module == Wanted[0].Module ? method.GetMethodBody()?.GetILAsByteArray() : null;
        }
        catch (Exception)
        {
            il = null;
        }
        if (il == null)
        {
            return true;
        }
        foreach (MemberInfo member in Wanted)
        {
            int token = member.MetadataToken;
            for (int i = 0; i + 3 < il.Length; i++)
            {
                if (il[i] == (byte)token && il[i + 1] == (byte)(token >> 8) && il[i + 2] == (byte)(token >> 16) && il[i + 3] == (byte)(token >> 24))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
