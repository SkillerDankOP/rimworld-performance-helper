using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Verse;
using Waylith.Profiling;
using Waylith.Profiling.Instrumentation;

namespace WaylithPerf;

internal static class AutoProfiler
{
    private const float SpikeWriteMs = 50f;
    private const double WindowSeconds = 60;
    private const int TopLabels = 40;
    private const string IdleLabel = "FocusLossIdle";

    private static readonly string[] CoreTargets = { "Assembly-CSharp!Verse.*::*", "Assembly-CSharp!RimWorld.*::*" };
    private static readonly string[] ModTargets = { "*!*::*Tick*", "*!*::Prefix*", "*!*::Postfix*", "*!*::Finalizer*", "*!*::*OnGUI*", "*!*::Draw*", "*!*::DoWindowContents*" };
    private static readonly string[] Excluded =
    {
        "0Harmony", "MonoMod.*", "Mono.Cecil*", "System.*", "Microsoft.*", "mscorlib", "netstandard", "Waylith", "Waylith.*","Brutal.*", "UnityStubs",
        "RimWorld", "WaylithPerf", "WaylithHotfixes", "com.rlabrecque.*", "AssetsTools*", "AssetRipper*", "K4os*", "ZstdSharp", "NAudio*",
        "Fmod5Sharp", "ISharpZipLib", "CommunityToolkit*", "PsdSharp", "OggVorbisEncoder", "Ktx", "VulkanEx", "IndexRange",
    };

    private sealed class Agg
    {
        public double self, total, tickSelf;
        public long calls;
    }

    private static readonly object gate = new();
    private static readonly Dictionary<ushort, Agg> window = new();
    private static readonly List<float> windowFrames = new();
    private static double windowPauseMs;
    private static long windowAlloc;
    private static int windowGen0, windowGen1, windowGen2;
    private static DateTime windowStart;
    private static int lastHistoryOrdinal = -1, lastSpikeOrdinal = -1;
    private static Timer timer;
    private static StreamWriter topWriter, spikeWriter;
    private static bool started, failed, canaryHit;
    private static int frameCounter;
    private static string runningConfig;
    private static Dictionary<ushort, Agg> capture;
    private static readonly Dictionary<int, bool> inTickPath = new();
    private static int captureFrames;

    public static string Status { get; private set; } = "not started";
    public static IEnumerable<string> TargetOverride;

    public static void OnFrame()
    {
        PerfSettings settings = PerfMod.Settings;
        string config = settings.autoProfiler ? $"{settings.profilerInstrumentation}{settings.profilerModTargets}{settings.profilerAllocations}" : null;
        if (config != runningConfig)
        {
            Stop();
            if (config != null && !failed)
            {
                Start(settings);
            }
            runningConfig = config;
        }
        if (started && ++frameCounter % 120 == 0 && !FrameProfiler.Enabled)
        {
            FrameProfiler.SetEnabled(true);
        }
    }

    private static void Start(PerfSettings settings)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            FrameProfiler.SetHistoryCapacity(3000);
            FrameProfiler.SetMainThreadOnly(true);
            FrameProfiler.AutoMuteTrivialLabels = TargetOverride == null;
            if (FrameProfiler.AllocationTrackingSupported)
            {
                FrameProfiler.SetAllocationTracking(settings.profilerAllocations);
            }
            FrameProfiler.SetEnabled(true);
            string instrumentation = "off";
            if (settings.profilerInstrumentation && ProfilerInstrumentation.IsSupported)
            {
                instrumentation = Canary();
                if (instrumentation == "ok")
                {
                    ProfilerInstrumentation.SetTargets(TargetOverride ?? (settings.profilerModTargets ? CoreTargets.Concat(ModTargets) : CoreTargets));
                    instrumentation = $"{ProfilerInstrumentation.InstrumentedMethodCount} methods of {ProfilerInstrumentation.MatchedMethodCount} matched";
                }
            }
            lock (gate)
            {
                ResetWindow();
                lastHistoryOrdinal = lastSpikeOrdinal = -1;
                topWriter ??= SessionFolder.Open("top.csv", "window_start,frames,avg_frame_ms,p99_frame_ms,gc_pause_ms,alloc_mb,gc0,gc1,gc2,label,mod,assembly,self_ms,total_ms,calls,self_ms_per_frame");
                spikeWriter ??= SessionFolder.Open("spikes.jsonl", null);
            }
            timer = new Timer(_ => Collect(), null, 1000, 1000);
            started = true;
            Status = $"running, instrumentation {instrumentation}, scope overhead {FrameProfiler.ScopeOverheadNanoseconds:0} ns";
            Log.Message($"{PerfMod.Tag} auto profiler {Status}, started in {clock.ElapsedMilliseconds} ms");
        }
        catch (Exception e)
        {
            failed = true;
            Status = "failed, see log";
            Log.Error($"{PerfMod.Tag} auto profiler start failed: {e}");
        }
    }

    private static string Canary()
    {
        MethodInfo target = AccessTools.Method(typeof(GenText), nameof(GenText.ToCommaList), new[] { typeof(IEnumerable<string>), typeof(bool), typeof(bool) });
        MethodInfo postfix = AccessTools.Method(typeof(AutoProfiler), nameof(CanaryPostfix));
        ProfilerInstrumentation.ExcludedAssemblies = Excluded;
        string[] canaryTarget = { "Assembly-CSharp!Verse.GenText::ToCommaList" };
        bool patched = false;
        try
        {
            ProfilerInstrumentation.SetTargets(canaryTarget);
            ProfilerInstrumentation.SetEnabled(true);
            int unpatchedCount = ProfilerInstrumentation.InstrumentedMethodCount;
            if (unpatchedCount == 0)
            {
                ProfilerInstrumentation.SetEnabled(false);
                return "off (instrumentation did not apply to the canary method)";
            }
            PerfMod.Harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            patched = true;
            if (!CanaryRuns(target))
            {
                return Abort("Harmony patch applied after instrumentation did not run");
            }
            ProfilerInstrumentation.SetTargets(Array.Empty<string>());
            ProfilerInstrumentation.SetTargets(canaryTarget);
            int patchedCount = ProfilerInstrumentation.InstrumentedMethodCount;
            if (!CanaryRuns(target))
            {
                return Abort("re-instrumenting a Harmony-patched method dropped the patch");
            }
            Log.Message($"{PerfMod.Tag} canary: instrumented unpatched {unpatchedCount}, after Harmony patch {patchedCount}; patch survived both orders");
            return "ok";
        }
        finally
        {
            if (patched)
            {
                PerfMod.Harmony.Unpatch(target, postfix);
            }
        }
    }

    private static bool CanaryRuns(MethodInfo target)
    {
        canaryHit = false;
        target.Invoke(null, new object[] { new List<string> { "canary", "check" }, false, false });
        return canaryHit;
    }

    private static string Abort(string reason)
    {
        ProfilerInstrumentation.SetEnabled(false);
        Log.Warning($"{PerfMod.Tag} {reason}; method instrumentation stays off");
        return $"off ({reason})";
    }

    private static void CanaryPostfix()
    {
        canaryHit = true;
    }

    private static void Stop()
    {
        if (!started)
        {
            return;
        }
        started = false;
        timer?.Dispose();
        timer = null;
        Collect();
        lock (gate)
        {
            FlushWindow();
        }
        try
        {
            ProfilerInstrumentation.SetEnabled(false);
            FrameProfiler.SetEnabled(false);
        }
        catch (Exception e)
        {
            Log.Warning($"{PerfMod.Tag} auto profiler stop: {e.Message}");
        }
        Status = "stopped";
    }

    private static void Collect()
    {
        lock (gate)
        {
            try
            {
                using (FrameProfiler.BeginRead())
                {
                    lastHistoryOrdinal = Drain(false, lastHistoryOrdinal);
                    lastSpikeOrdinal = Drain(true, lastSpikeOrdinal);
                }
                if ((DateTime.Now - windowStart).TotalSeconds >= WindowSeconds)
                {
                    FlushWindow();
                }
            }
            catch (Exception e)
            {
                Log.ErrorOnce($"{PerfMod.Tag} auto profiler collect failed: {e}", 0x57A20);
            }
        }
    }

    private static int Drain(bool spikes, int lastOrdinal)
    {
        int count = spikes ? FrameProfiler.SpikeCount : FrameProfiler.HistoryCount;
        int newest = lastOrdinal;
        for (int offset = 0; offset < count; offset++)
        {
            FrameProfiler.FrameSnapshot snapshot;
            bool found = spikes ? FrameProfiler.TryGetSpikeSnapshot(offset, out snapshot) : FrameProfiler.TryGetHistorySnapshot(offset, out snapshot);
            if (!found)
            {
                continue;
            }
            if (snapshot.captureOrdinal <= lastOrdinal)
            {
                break;
            }
            newest = Math.Max(newest, snapshot.captureOrdinal);
            if (!snapshot.valid)
            {
                continue;
            }
            if (spikes)
            {
                double idleMs = IdleMs(snapshot);
                if (snapshot.totalMs - idleMs >= SpikeWriteMs)
                {
                    WriteSpike(snapshot, idleMs);
                }
            }
            else
            {
                Accumulate(snapshot);
            }
        }
        return newest;
    }

    private static double IdleMs(FrameProfiler.FrameSnapshot s)
    {
        double idle = 0;
        for (int i = 0; i < s.pathEntryCount; i++)
        {
            FrameProfiler.PathEntry entry = s.pathEntries[i];
            if (IsIdle(FrameProfiler.PathLabel(entry.pathId)))
            {
                idle += entry.selfMicroseconds;
            }
        }
        return idle / 1000;
    }

    private static bool IsIdle(ProfilerLabelId label)
    {
        return FrameProfiler.GetLabel(label) == IdleLabel;
    }

    public static void BeginCapture()
    {
        if (!started)
        {
            return;
        }
        Collect();
        lock (gate)
        {
            capture = new Dictionary<ushort, Agg>();
            captureFrames = 0;
        }
    }

    public static List<Dictionary<string, object>> EndCapture(int top)
    {
        if (!started || capture == null)
        {
            return null;
        }
        Collect();
        lock (gate)
        {
            List<Dictionary<string, object>> rows = capture.OrderByDescending(p => p.Value.self).Take(top).Select(p =>
            {
                string label = FrameProfiler.GetLabel(new ProfilerLabelId(p.Key));
                (string mod, string assembly) = Owner(label);
                return new Dictionary<string, object>
                {
                    ["label"] = label, ["mod"] = mod, ["assembly"] = assembly, ["self_ms"] = Math.Round(p.Value.self / 1000, 2),
                    ["tick_self_ms"] = Math.Round(p.Value.tickSelf / 1000, 2), ["total_ms"] = Math.Round(p.Value.total / 1000, 2), ["calls"] = p.Value.calls,
                };
            }).ToList();
            rows.Insert(0, new Dictionary<string, object> { ["label"] = "_frames", ["calls"] = captureFrames });
            capture = null;
            return rows;
        }
    }

    private static bool InTick(int pathId)
    {
        if (inTickPath.TryGetValue(pathId, out bool known))
        {
            return known;
        }
        bool hit = false;
        ProfilerPathTable.Entry[] entries = ProfilerPathTable.Entries;
        for (int id = pathId, depth = 0; id > 1 && id < entries.Length && depth < 64; id = entries[id].parentPathId, depth++)
        {
            if (FrameProfiler.GetLabel(entries[id].labelId) == "Auto:TickManager.DoSingleTick")
            {
                hit = true;
                break;
            }
        }
        inTickPath[pathId] = hit;
        return hit;
    }

    private static void Accumulate(FrameProfiler.FrameSnapshot s)
    {
        if (capture != null)
        {
            captureFrames++;
        }
        windowFrames.Add((float)(s.totalMs - IdleMs(s)));
        windowPauseMs += s.pauseMs;
        windowAlloc += s.allocatedBytes;
        windowGen0 += s.gen0Collections;
        windowGen1 += s.gen1Collections;
        windowGen2 += s.gen2Collections;
        for (int i = 0; i < s.pathEntryCount; i++)
        {
            FrameProfiler.PathEntry entry = s.pathEntries[i];
            ProfilerLabelId labelId = FrameProfiler.PathLabel(entry.pathId);
            if (IsIdle(labelId))
            {
                continue;
            }
            ushort label = (ushort)labelId.Value;
            if (!window.TryGetValue(label, out Agg agg))
            {
                window[label] = agg = new Agg();
            }
            agg.self += entry.selfMicroseconds;
            agg.total += entry.totalMicroseconds;
            agg.calls += entry.calls;
            if (capture != null)
            {
                if (!capture.TryGetValue(label, out Agg c))
                {
                    capture[label] = c = new Agg();
                }
                c.self += entry.selfMicroseconds;
                c.total += entry.totalMicroseconds;
                c.calls += entry.calls;
                if (InTick(entry.pathId))
                {
                    c.tickSelf += entry.selfMicroseconds;
                }
            }
        }
    }

    private static void FlushWindow()
    {
        if (topWriter != null && windowFrames.Count > 0)
        {
            float[] frames = windowFrames.OrderBy(x => x).ToArray();
            string prefix = string.Join(",",
                windowStart.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                frames.Length,
                F(frames.Average()),
                F(frames[Math.Min(frames.Length - 1, (int)(frames.Length * 0.99))]),
                F(windowPauseMs),
                F(windowAlloc / 1048576.0),
                windowGen0, windowGen1, windowGen2);
            foreach (KeyValuePair<ushort, Agg> pair in window.OrderByDescending(p => p.Value.self).Take(TopLabels))
            {
                string label = FrameProfiler.GetLabel(new ProfilerLabelId(pair.Key));
                (string mod, string assembly) = Owner(label);
                topWriter.WriteLine(string.Join(",", prefix, Csv(label), Csv(mod), Csv(assembly),
                    F(pair.Value.self / 1000), F(pair.Value.total / 1000), pair.Value.calls, F(pair.Value.self / 1000 / frames.Length)));
            }
            topWriter.Flush();
        }
        ResetWindow();
    }

    private static void ResetWindow()
    {
        window.Clear();
        windowFrames.Clear();
        windowPauseMs = 0;
        windowAlloc = 0;
        windowGen0 = windowGen1 = windowGen2 = 0;
        windowStart = DateTime.Now;
    }

    private static void WriteSpike(FrameProfiler.FrameSnapshot s, double idleMs)
    {
        var sb = new StringBuilder();
        sb.Append("{\"time\":\"").Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append('"');
        sb.Append(",\"ordinal\":").Append(s.captureOrdinal);
        sb.Append(",\"tick\":").Append(s.tickStart);
        sb.Append(",\"ms\":").Append(F(s.totalMs));
        sb.Append(",\"idleMs\":").Append(F(idleMs));
        sb.Append(",\"pauseMs\":").Append(F(s.pauseMs));
        sb.Append(",\"gc\":[").Append(s.gen0Collections).Append(',').Append(s.gen1Collections).Append(',').Append(s.gen2Collections).Append(']');
        sb.Append(",\"allocKB\":").Append(s.allocatedBytes / 1024);
        sb.Append(",\"top\":[");
        IEnumerable<FrameProfiler.PathEntry> top = s.pathEntries.Take(s.pathEntryCount).OrderByDescending(e => e.selfMicroseconds).Take(15);
        bool first = true;
        foreach (FrameProfiler.PathEntry e in top)
        {
            sb.Append(first ? "" : ",").Append("{\"path\":\"").Append(Json(PathString(e.pathId))).Append("\",\"selfMs\":").Append(F(e.selfMicroseconds / 1000))
                .Append(",\"totalMs\":").Append(F(e.totalMicroseconds / 1000)).Append(",\"calls\":").Append(e.calls).Append('}');
            first = false;
        }
        sb.Append("],\"pauses\":[");
        for (int i = 0; i < s.pauseCount; i++)
        {
            FrameProfiler.PauseSpan p = s.pauses[i];
            sb.Append(i == 0 ? "" : ",").Append("{\"reason\":\"").Append(p.reason).Append("\",\"ms\":").Append(F((p.endMicroseconds - p.startMicroseconds) / 1000.0))
                .Append(",\"gen\":").Append(p.condemnedGeneration).Append('}');
        }
        sb.Append("],\"allocTypes\":[");
        for (int i = 0; i < s.topAllocTypeCount; i++)
        {
            FrameProfiler.TypeAllocStat a = s.topAllocTypes[i];
            sb.Append(i == 0 ? "" : ",").Append("{\"type\":\"").Append(Json(a.type?.FullName ?? "?")).Append("\",\"kb\":").Append(a.bytes / 1024).Append(",\"count\":").Append(a.count).Append('}');
        }
        sb.Append("]}");
        spikeWriter.WriteLine(sb.ToString());
        spikeWriter.Flush();
    }

    private static readonly Dictionary<string, (string, string)> owners = new();
    private static Dictionary<Assembly, string> modByAssembly;

    private static (string mod, string assembly) Owner(string label)
    {
        if (owners.TryGetValue(label, out (string, string) cached))
        {
            return cached;
        }
        (string, string) result = ("engine", "");
        if (label.StartsWith("Auto:", StringComparison.Ordinal))
        {
            string name = label.Substring(5);
            int paren = name.IndexOf('(');
            if (paren >= 0)
            {
                name = name.Substring(0, paren);
            }
            int dot = name.LastIndexOf('.');
            string typeName = dot > 0 ? name.Substring(0, dot) : name;
            int generic = typeName.IndexOf('<');
            if (generic >= 0)
            {
                typeName = typeName.Substring(0, generic);
            }
            Type type = AccessTools.TypeByName(typeName) ?? AccessTools.TypeByName(typeName.Replace('.', '+'));
            if (type == null)
            {
                int lastDot = typeName.LastIndexOf('.');
                type = lastDot > 0 ? AccessTools.TypeByName(typeName.Substring(0, lastDot) + "+" + typeName.Substring(lastDot + 1)) : null;
            }
            Assembly assembly = type?.Assembly;
            modByAssembly ??= LoadedModManager.RunningModsListForReading
                .SelectMany(m => m.assemblies.loadedAssemblies.Select(a => (a, m.Name)))
                .GroupBy(p => p.a).ToDictionary(g => g.Key, g => g.First().Name);
            string asmName = assembly?.GetName().Name ?? "?";
            result = (assembly == null ? "?" : asmName == "Assembly-CSharp" ? "Core" : modByAssembly.TryGetValue(assembly, out string mod) ? mod : asmName, asmName);
        }
        owners[label] = result;
        return result;
    }

    private static string PathString(int pathId)
    {
        ProfilerPathTable.Entry[] entries = ProfilerPathTable.Entries;
        var labels = new List<string>();
        for (int id = pathId, depth = 0; id > 1 && id < entries.Length && depth < 10; id = entries[id].parentPathId, depth++)
        {
            labels.Add(FrameProfiler.GetLabel(entries[id].labelId));
        }
        labels.Reverse();
        return string.Join(" > ", labels);
    }

    private static string F(double value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string Csv(string value)
    {
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string Json(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
