using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace WaylithPerf;

internal sealed class TypeByNameCache : Optimization
{
    private static readonly MethodInfo Target = AccessTools.Method(typeof(AccessTools), nameof(AccessTools.TypeByName), new[] { typeof(string) });
    private static readonly Assembly HarmonyAssembly = typeof(AccessTools).Assembly;
    private static readonly Assembly CoreAssembly = typeof(object).Assembly;
    private static readonly object gate = new();
    private static readonly char[] Special = { ',', '[', ']', '&', '*', '\\', ' ' };
    private static readonly Dictionary<string, Type> results = new();
    private static Dictionary<string, Type> byFullName, byName;
    private static int assemblyLoads, builtAt = -1;
    private static long hits, misses, rebuilds;
    private static bool subscribed;
    private static TypeByNameCache instance;

    public TypeByNameCache()
    {
        instance = this;
    }

    public override string Id => "harmony-typebyname-cache";
    public override string Label => "Indexed Harmony AccessTools.TypeByName";
    public override string Description => "AccessTools.TypeByName scans every type of every loaded assembly when a name is not found directly; mods call it hundreds of times while starting, which cost about 4.6 s of a 650-mod start. The scan becomes a lookup in an index of the same types in the same order, rebuilt when an assembly loads, and repeated names are remembered, so every call returns what the scan would.";

    public static string Stats => $"{hits} hits, {misses} misses, {rebuilds} index builds, {assemblyLoads} assembly loads";

    protected override void Patch()
    {
        if (!subscribed)
        {
            AppDomain.CurrentDomain.AssemblyLoad += (_, _) => Interlocked.Increment(ref assemblyLoads);
            subscribed = true;
        }
        lock (gate)
        {
            builtAt = -1;
            results.Clear();
        }
        PerfMod.Harmony.Patch(Target, prefix: new HarmonyMethod(typeof(TypeByNameCache), nameof(Prefix)) { priority = Priority.First });
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(Target, HarmonyPatchType.All, PerfMod.Harmony.Id);
    }

    private static bool Prefix(string name, ref Type __result)
    {
        if (name == null || name.IndexOfAny(Special) >= 0)
        {
            return true;
        }
        Type found;
        lock (gate)
        {
            int loads = Volatile.Read(ref assemblyLoads);
            if (builtAt != loads)
            {
                results.Clear();
                byFullName = byName = null;
                builtAt = loads;
            }
            if (results.TryGetValue(name, out found))
            {
                hits++;
            }
            else
            {
                misses++;
                found = Resolve(name);
                if (builtAt == Volatile.Read(ref assemblyLoads))
                {
                    results[name] = found;
                }
            }
        }
        if (VerifyResults)
        {
            return VerifyAgainstScan(name, found);
        }
        __result = found;
        return false;
    }

    [ThreadStatic] private static bool verifying;

    private static bool VerifyAgainstScan(string name, Type found)
    {
        if (verifying)
        {
            return true;
        }
        verifying = true;
        Type scanned;
        try
        {
            scanned = AccessTools.TypeByName(name);
        }
        finally
        {
            verifying = false;
        }
        instance.Record(scanned == found, () => $"{name}: index {found?.AssemblyQualifiedName ?? "null"}, scan {scanned?.AssemblyQualifiedName ?? "null"}");
        return true;
    }

    private static Type Resolve(string name)
    {
        Type type = HarmonyAssembly.GetType(name, false) ?? CoreAssembly.GetType(name, false);
        if (type != null)
        {
            return type;
        }
        foreach (Assembly assembly in AccessTools.AllAssemblies())
        {
            type = assembly.GetType(name, false);
            if (type != null)
            {
                return type;
            }
        }
        if (byFullName == null)
        {
            rebuilds++;
            byFullName = new Dictionary<string, Type>();
            byName = new Dictionary<string, Type>();
            foreach (Type t in AccessTools.AllTypes())
            {
                if (t.FullName != null)
                {
                    byFullName.TryAdd(t.FullName, t);
                }
                byName.TryAdd(t.Name, t);
            }
        }
        return byFullName.TryGetValue(name, out type) ? type : byName.TryGetValue(name, out type) ? type : null;
    }
}
