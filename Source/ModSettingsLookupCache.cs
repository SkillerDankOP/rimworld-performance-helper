using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal sealed class ModSettingsLookupCache : Optimization
{
    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(ModSettingsLookupCache), nameof(Transpiler));
    private static Dictionary<string, ModContentPack> byId;
    private static List<ModContentPack> builtFrom;
    private static int builtCount;
    private List<MethodInfo> targets;

    public override string Id => "msf-lookup-cache";
    public override string Label => "Indexed Mod Settings Framework lookup";
    public override string Description => "ModSettingsFrameworkSettings.GetModSettingsContainer(string) lowercases every running mod's package id on each call. ReGrowth calls it once per world tile when the world map rebuilds, which froze the game for 11.7 s. The lookup becomes one dictionary hit.";
    public override bool Applicable => Targets.Count > 0;

    private List<MethodInfo> Targets => targets ??= AccessTools.AllTypes()
        .Where(t => t.FullName == "ModSettingsFramework.ModSettingsFrameworkSettings")
        .Select(t => AccessTools.Method(t, "GetModSettingsContainer", new[] { typeof(string) }))
        .Where(m => m != null && AccessTools.Method(m.DeclaringType, "GetModSettingsContainer", new[] { typeof(ModContentPack) }) != null)
        .ToList();

    protected override void Patch()
    {
        foreach (MethodInfo target in Targets)
        {
            PerfMod.Harmony.Patch(target, transpiler: new HarmonyMethod(Replacement));
            if (target.Invoke(null, new object[] { "skillerdankop.performancehelper.absent" }) != null)
            {
                throw new InvalidOperationException("patched lookup returned a container for an absent mod");
            }
        }
        List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
        foreach (ModContentPack mod in mods.Where(m => m.PackageIdPlayerFacing != null))
        {
            if (FindRunningMod(mod.PackageIdPlayerFacing.ToUpperInvariant()) != mods.First(x => x.PackageIdPlayerFacing?.ToLower() == mod.PackageIdPlayerFacing.ToLower()))
            {
                throw new InvalidOperationException($"index disagrees with linear lookup for {mod.PackageIdPlayerFacing}");
            }
        }
        Log.Message($"{PerfMod.Tag} msf-lookup-cache verified against {mods.Count} running mods");
    }

    protected override void Unpatch()
    {
        foreach (MethodInfo target in Targets)
        {
            PerfMod.Harmony.Unpatch(target, Replacement);
        }
    }

    public static ModContentPack FindRunningMod(string packageID)
    {
        string key = packageID.ToLower();
        List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
        Dictionary<string, ModContentPack> index = byId;
        if (index == null || builtFrom != mods || builtCount != mods.Count)
        {
            index = new Dictionary<string, ModContentPack>();
            foreach (ModContentPack mod in mods)
            {
                if (mod.PackageIdPlayerFacing != null)
                {
                    index.TryAdd(mod.PackageIdPlayerFacing.ToLower(), mod);
                }
            }
            builtFrom = mods;
            builtCount = mods.Count;
            byId = index;
        }
        return index.TryGetValue(key, out ModContentPack pack) ? pack : null;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> _, ILGenerator generator, MethodBase original)
    {
        Label found = generator.DefineLabel();
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ModSettingsLookupCache), nameof(FindRunningMod)));
        yield return new CodeInstruction(OpCodes.Dup);
        yield return new CodeInstruction(OpCodes.Brtrue_S, found);
        yield return new CodeInstruction(OpCodes.Pop);
        yield return new CodeInstruction(OpCodes.Ldnull);
        yield return new CodeInstruction(OpCodes.Ret);
        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(original.DeclaringType, "GetModSettingsContainer", new[] { typeof(ModContentPack) })) { labels = { found } };
        yield return new CodeInstruction(OpCodes.Ret);
    }
}
