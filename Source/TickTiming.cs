using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal static class TickTiming
{
    private static readonly Stopwatch clock = Stopwatch.StartNew();
    private static readonly List<float> ticks = new();
    private static readonly Dictionary<MethodBase, List<float>> calls = new();
    private static readonly Dictionary<MethodBase, string> names = new();
    private static double tickStart;
    [ThreadStatic] private static Stack<double> starts;
    public static bool Recording;

    public static void Install(Harmony harmony, IEnumerable<string> methods)
    {
        harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
            prefix: new HarmonyMethod(typeof(TickTiming), nameof(TickStart)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(TickTiming), nameof(TickEnd)) { priority = Priority.Last });
        foreach (string name in methods ?? Enumerable.Empty<string>())
        {
            MethodInfo method;
            try
            {
                method = AccessTools.Method(name);
            }
            catch (AmbiguousMatchException)
            {
                string[] parts = name.Split(':');
                method = AccessTools.TypeByName(parts[0])?.GetMethods(AccessTools.allDeclared).Where(m => m.Name == parts[1]).OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
            }
            if (method == null)
            {
                Log.Warning($"{PerfMod.Tag} timed method {name} not found");
                continue;
            }
            names[method] = name;
            calls[method] = new List<float>();
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(TickTiming), nameof(CallStart)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(TickTiming), nameof(CallEnd)));
        }
    }

    private static void TickStart()
    {
        tickStart = clock.Elapsed.TotalMilliseconds;
    }

    private static void TickEnd()
    {
        if (Recording)
        {
            ticks.Add((float)(clock.Elapsed.TotalMilliseconds - tickStart));
        }
    }

    private static void CallStart()
    {
        (starts ??= new Stack<double>()).Push(clock.Elapsed.TotalMilliseconds);
    }

    private static Exception CallEnd(Exception __exception, MethodBase __originalMethod)
    {
        double start = starts != null && starts.Count > 0 ? starts.Pop() : clock.Elapsed.TotalMilliseconds;
        if (Recording && calls.TryGetValue(__originalMethod, out List<float> list))
        {
            lock (list)
            {
                list.Add((float)(clock.Elapsed.TotalMilliseconds - start));
            }
        }
        return __exception;
    }

    public static void Reset()
    {
        ticks.Clear();
        foreach (List<float> list in calls.Values)
        {
            list.Clear();
        }
    }

    public static Dictionary<string, object> Report()
    {
        var result = new Dictionary<string, object> { ["ticks"] = Stats(ticks) };
        result["methods"] = calls.ToDictionary(p => names[p.Key], p => (object)Stats(p.Value));
        return result;
    }

    private static Dictionary<string, object> Stats(List<float> values)
    {
        float[] sorted = values.OrderBy(v => v).ToArray();
        float Pct(double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        return new Dictionary<string, object>
        {
            ["count"] = sorted.Length,
            ["mean_us"] = sorted.Length == 0 ? 0 : Math.Round(sorted.Average() * 1000, 1),
            ["p50_ms"] = Math.Round(Pct(0.5), 3),
            ["p99_ms"] = Math.Round(Pct(0.99), 3),
            ["p999_ms"] = Math.Round(Pct(0.999), 3),
            ["max_ms"] = sorted.Length == 0 ? 0 : Math.Round(sorted[^1], 3),
            ["over_4ms"] = sorted.Count(v => v > 4f),
            ["total_ms"] = Math.Round(sorted.Sum(), 1),
            ["over_1ms"] = values.Where(v => v > 1f).Take(300).Select(v => Math.Round(v, 2)).ToList(),
        };
    }
}
