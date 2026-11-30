using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace WaylithPerf;

internal sealed class DualWieldVerbListSkip : Optimization
{
    private const string PostfixName = "DualWield.Harmony.Pawn_MeleeVerbs_GetUpdatedAvailableVerbsList:Postfix";
    private static readonly MethodInfo VanillaList = AccessTools.Method(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.GetUpdatedAvailableVerbsList));
    private static readonly FieldInfo CachedWeight = AccessTools.Field(typeof(VerbEntry), "cachedSelectionWeight");
    private static Func<ThingWithComps, bool> isOffHand;
    private static DualWieldVerbListSkip instance;
    private MethodInfo target;
    private bool resolved;

    private sealed class Snapshot
    {
        public List<Verb> verbs;
        public List<float> weights;
    }

    public override string Id => "dualwield-verblist-skip";
    public override string Label => "Dual Wield: skip melee verb list rebuild without an off-hand weapon";
    public override string Description => "Dual Wield's Pawn_MeleeVerbs_GetUpdatedAvailableVerbsList.Postfix removes off-hand verbs and then rebuilds every VerbEntry, recomputing each verb's weight once per verb in the list, for every melee verb query. When no off-hand verb is present the rebuilt list has the same verbs and weights as vanilla's, so the rebuild is skipped.";
    public override bool Applicable => Resolve();

    private bool Resolve()
    {
        if (!resolved)
        {
            resolved = true;
            target = AccessTools.Method(PostfixName);
            MethodInfo offHand = AccessTools.Method("DualWield.Ext_ThingWithComps:IsOffHand");
            isOffHand = offHand == null ? null : AccessTools.MethodDelegate<Func<ThingWithComps, bool>>(offHand);
        }
        return target != null && isOffHand != null && CachedWeight != null;
    }

    protected override void Patch()
    {
        instance = this;
        state = 0;
        PerfMod.Harmony.Patch(target, prefix: new HarmonyMethod(typeof(DualWieldVerbListSkip), nameof(Prefix)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(DualWieldVerbListSkip), nameof(Postfix)));
    }

    private static int state;

    private static bool Safe()
    {
        if (state == 0)
        {
            string conflict = instance.Conflicts();
            state = conflict == null ? 1 : -1;
            if (conflict != null)
            {
                Log.Warning($"{PerfMod.Tag} {instance.Id} stays inactive: {conflict}");
            }
        }
        return state > 0;
    }

    private string Conflicts()
    {
        Patches vanilla = Harmony.GetPatchInfo(VanillaList);
        List<string> others = vanilla == null ? new List<string>() : vanilla.Prefixes.Concat(vanilla.Postfixes).Concat(vanilla.Transpilers).Concat(vanilla.Finalizers)
            .Where(p => p.PatchMethod != target).Select(p => $"{p.owner}:{p.PatchMethod.DeclaringType?.FullName}.{p.PatchMethod.Name}").ToList();
        foreach (MethodBase weight in new MethodBase[]
        {
            AccessTools.Method(typeof(VerbUtility), nameof(VerbUtility.FinalSelectionWeight)),
            AccessTools.Method(typeof(VerbUtility), nameof(VerbUtility.GetSelectionCategory)),
            AccessTools.Constructor(typeof(VerbEntry), new[] { typeof(Verb), typeof(Pawn), typeof(List<Verb>), typeof(float) }),
        })
        {
            Patches info = Harmony.GetPatchInfo(weight);
            if (info != null)
            {
                others.AddRange(info.Owners.Select(o => $"{o} on {weight.Name}"));
            }
        }
        return others.Count > 0 ? $"other patches touch the verb list or its weights, so the rebuild may differ from vanilla: {string.Join(", ", others)}" : null;
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(target, HarmonyPatchType.All, PerfMod.Harmony.Id);
    }

    private static bool Prefix(ref List<VerbEntry> __0, ref Snapshot __state)
    {
        if (!Safe())
        {
            return true;
        }
        Pawn pawn = null;
        foreach (VerbEntry entry in __0)
        {
            pawn ??= entry.verb.CasterPawn;
            if (entry.verb.EquipmentSource != null && isOffHand(entry.verb.EquipmentSource))
            {
                return true;
            }
        }
        if (pawn == null)
        {
            return true;
        }
        if (VerifyResults)
        {
            __state = new Snapshot { verbs = __0.Select(e => e.verb).ToList(), weights = __0.Select(Weight).ToList() };
            return true;
        }
        return false;
    }

    private static void Postfix(ref List<VerbEntry> __0, Snapshot __state)
    {
        if (__state == null)
        {
            return;
        }
        List<VerbEntry> rebuilt = __0;
        bool same = rebuilt.Count == __state.verbs.Count && rebuilt.Select((e, i) => e.verb == __state.verbs[i] && Weight(e) == __state.weights[i]).All(x => x);
        instance.Record(same, () => $"vanilla [{string.Join(", ", __state.verbs.Select((v, i) => $"{v}={__state.weights[i]}"))}] rebuilt [{string.Join(", ", rebuilt.Select(e => $"{e.verb}={Weight(e)}"))}]");
    }

    private static float Weight(VerbEntry entry)
    {
        return (float)CachedWeight.GetValue(entry);
    }
}
