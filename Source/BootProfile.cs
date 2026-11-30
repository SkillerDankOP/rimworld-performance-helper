using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal static class BootProfile
{
    private const double StepRecordMs = 5;
    private static readonly FieldInfo CurrentEvent = AccessTools.Field(typeof(LongEventHandler), "currentEvent");
    private static readonly Dictionary<string, EventStats> events = new();
    private static readonly List<(string key, string activity, double ms)> steps = new();
    private static Func<string> activity = () => null;
    private static readonly Stopwatch clock = Stopwatch.StartNew();
    private static double updateStart;
    private static string currentKey;
    private static Dictionary<string, Type> typesByName;

    private sealed class EventStats
    {
        public int frames, steps;
        public double work, update, first = -1, last;
    }

    private sealed class TimedEnumerator : IEnumerator
    {
        private readonly IEnumerator inner;
        private readonly string key;

        public TimedEnumerator(IEnumerator inner, string key)
        {
            this.inner = inner;
            this.key = key;
        }

        public object Current => inner.Current;

        public bool MoveNext()
        {
            string label = activity();
            double start = clock.Elapsed.TotalMilliseconds;
            try
            {
                return inner.MoveNext();
            }
            finally
            {
                double ms = clock.Elapsed.TotalMilliseconds - start;
                EventStats stats = Stats(key);
                stats.work += ms;
                stats.steps++;
                if (ms >= StepRecordMs)
                {
                    steps.Add((key, label ?? "", ms));
                }
            }
        }

        public void Reset()
        {
            inner.Reset();
        }
    }

    public static void Install(Harmony harmony)
    {
        FieldInfo field = AccessTools.Field(AccessTools.TypeByName("ilyvion.LoadingProgress.LoadingProgressWindow"), "_currentLoadingActivity");
        if (field != null)
        {
            activity = () => field.GetValue(null) as string;
        }
        MethodInfo wrapper = AccessTools.Method("HarmonyLib.PatchFunctions:UpdateWrapper");
        if (wrapper != null)
        {
            harmony.Patch(wrapper, prefix: new HarmonyMethod(typeof(BootProfile), nameof(WrapperStart)), postfix: new HarmonyMethod(typeof(BootProfile), nameof(WrapperEnd)));
        }
        harmony.Patch(AccessTools.Method(typeof(LongEventHandler), "UpdateCurrentEnumeratorEvent"),
            prefix: new HarmonyMethod(typeof(BootProfile), nameof(Prefix)) { priority = Priority.Last },
            postfix: new HarmonyMethod(typeof(BootProfile), nameof(Postfix)));
    }

    [ThreadStatic] private static double wrapperStart;
    private static readonly Dictionary<MethodBase, (int count, double ms, double first)> installs = new();

    private static void WrapperStart()
    {
        wrapperStart = clock.Elapsed.TotalMilliseconds;
    }

    private static void WrapperEnd(MethodBase original)
    {
        double ms = clock.Elapsed.TotalMilliseconds - wrapperStart;
        lock (installs)
        {
            installs.TryGetValue(original, out (int count, double ms, double first) sum);
            installs[original] = (sum.count + 1, sum.ms + ms, sum.count == 0 ? ms : sum.first);
        }
    }

    private static Dictionary<string, object> InstallReport()
    {
        lock (installs)
        {
            return new Dictionary<string, object>
            {
                ["installs"] = installs.Values.Sum(v => v.count),
                ["methods"] = installs.Count,
                ["total_ms"] = Math.Round(installs.Values.Sum(v => v.ms)),
                ["reinstall_ms"] = Math.Round(installs.Values.Sum(v => v.ms - v.first)),
                ["top"] = installs.OrderByDescending(p => p.Value.ms).Take(15)
                    .Select(p => $"{p.Key.DeclaringType?.FullName}.{p.Key.Name} x{p.Value.count} {p.Value.ms:0} ms").ToList(),
            };
        }
    }

    private static EventStats Stats(string key)
    {
        if (!events.TryGetValue(key, out EventStats stats))
        {
            events[key] = stats = new EventStats();
        }
        return stats;
    }

    private static void Prefix()
    {
        object current = CurrentEvent.GetValue(null);
        if (current == null)
        {
            return;
        }
        Traverse ev = Traverse.Create(current);
        string key = ev.Field("eventTextKey").GetValue<string>() ?? "?";
        IEnumerator enumerator = ev.Field("eventActionEnumerator").GetValue<IEnumerator>();
        if (enumerator != null && enumerator is not TimedEnumerator)
        {
            ev.Field("eventActionEnumerator").SetValue(new TimedEnumerator(enumerator, key));
        }
        EventStats stats = Stats(key);
        stats.frames++;
        currentKey = key;
        updateStart = clock.Elapsed.TotalMilliseconds;
        if (stats.first < 0)
        {
            stats.first = updateStart;
        }
    }

    private static void Postfix()
    {
        if (currentKey == null)
        {
            return;
        }
        double now = clock.Elapsed.TotalMilliseconds;
        EventStats stats = Stats(currentKey);
        stats.update += now - updateStart;
        stats.last = now;
        currentKey = null;
    }

    public static Dictionary<string, object> Report()
    {
        var byMod = new Dictionary<string, double>();
        foreach ((string key, string label, double ms) in steps)
        {
            string mod = Owner(label);
            byMod[$"{key} | {mod}"] = byMod.TryGetValue($"{key} | {mod}", out double sum) ? sum + ms : ms;
        }
        return new Dictionary<string, object>
        {
            ["events"] = events.Select(p => new Dictionary<string, object>
            {
                ["key"] = p.Key, ["frames"] = p.Value.frames, ["steps"] = p.Value.steps, ["work_ms"] = Math.Round(p.Value.work),
                ["update_ms"] = Math.Round(p.Value.update), ["wall_ms"] = Math.Round(p.Value.last - p.Value.first),
            }).ToList(),
            ["steps"] = steps.OrderByDescending(s => s.ms).Take(150).Select(s => new Dictionary<string, object>
            {
                ["key"] = s.key, ["activity"] = s.activity, ["mod"] = Owner(s.activity), ["ms"] = Math.Round(s.ms, 1),
            }).ToList(),
            ["by_mod"] = byMod.OrderByDescending(p => p.Value).Take(60).ToDictionary(p => p.Key, p => Math.Round(p.Value)),
            ["harmony_installs"] = InstallReport(),
            ["har_il_scan"] = HarIlScanFilter.Stats,
        };
    }

    private static string Owner(string label)
    {
        if (string.IsNullOrEmpty(label))
        {
            return "?";
        }
        string typeName = label.Split(new[] { " -> " }, StringSplitOptions.None)[0].Trim();
        if (typesByName == null)
        {
            typesByName = new Dictionary<string, Type>();
            foreach (Type t in AccessTools.AllTypes())
            {
                if (t.FullName != null)
                {
                    typesByName.TryAdd(t.FullName, t);
                }
            }
        }
        typesByName.TryGetValue(typeName, out Type type);
        if (type == null)
        {
            return label.StartsWith("LP.Reload", StringComparison.Ordinal) ? "content reload" : "?";
        }
        ModContentPack pack = LoadedModManager.RunningModsListForReading.FirstOrDefault(m => m.assemblies.loadedAssemblies.Contains(type.Assembly));
        return pack?.Name ?? (type.Assembly.GetName().Name == "Assembly-CSharp" ? "Core" : type.Assembly.GetName().Name);
    }
}
