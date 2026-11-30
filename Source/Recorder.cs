using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace WaylithPerf;

internal static class Recorder
{
    private const double IntervalSeconds = 5;
    private static readonly Stopwatch clock = Stopwatch.StartNew();
    private static readonly double[] frames = new double[4096];
    private static int frameCount;
    private static double lastFrame, windowStart;
    private static int windowStartTicks = -1;
    private static int gen0, gen1, gen2;
    private static long allocated;
    private static TimeSpan paused;
    private static string pendingEvents = "";
    private static StreamWriter writer;

    public static void Install()
    {
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)),
            postfix: new HarmonyMethod(typeof(Recorder), nameof(AfterTickManagerUpdate)));
    }

    public static void MarkEvent(string text)
    {
        pendingEvents = pendingEvents.Length == 0 ? text : pendingEvents + ";" + text;
    }

    private static void AfterTickManagerUpdate(TickManager __instance)
    {
        AutoProfiler.OnFrame();
        if (!PerfMod.Settings.recorder)
        {
            return;
        }
        double now = clock.Elapsed.TotalSeconds;
        if (lastFrame > 0 && frameCount < frames.Length)
        {
            frames[frameCount++] = (now - lastFrame) * 1000;
        }
        lastFrame = now;
        if (windowStartTicks < 0)
        {
            Reset(now, __instance.TicksGame);
            return;
        }
        if (now - windowStart >= IntervalSeconds)
        {
            Write(now, __instance);
            Reset(now, __instance.TicksGame);
        }
    }

    private static void Reset(double now, int ticks)
    {
        windowStart = now;
        windowStartTicks = ticks;
        frameCount = 0;
        gen0 = GC.CollectionCount(0);
        gen1 = GC.CollectionCount(1);
        gen2 = GC.CollectionCount(2);
        allocated = GC.GetTotalAllocatedBytes();
        paused = GC.GetTotalPauseDuration();
    }

    private static void Write(double now, TickManager tickManager)
    {
        try
        {
            writer ??= Open();
            double seconds = now - windowStart;
            double[] sorted = frames.Take(frameCount).OrderBy(x => x).ToArray();
            double Pct(double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
            Map map = Find.CurrentMap;
            string line = string.Join(",",
                DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                tickManager.TicksGame,
                tickManager.CurTimeSpeed,
                F((tickManager.TicksGame - windowStartTicks) / seconds),
                F(tickManager.Paused ? 0 : 60 * tickManager.TickRateMultiplier),
                F(frameCount / seconds),
                F(Pct(0.5)), F(Pct(0.99)), F(sorted.Length == 0 ? 0 : sorted[^1]),
                GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2,
                F((GC.GetTotalPauseDuration() - paused).TotalMilliseconds),
                F((GC.GetTotalAllocatedBytes() - allocated) / seconds / 1048576.0),
                F(GC.GetTotalMemory(false) / 1048576.0),
                Find.Maps?.Count ?? 0,
                map?.mapPawns.AllPawnsSpawnedCount ?? 0,
                map?.listerThings.AllThings.Count ?? 0,
                PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists.Count,
                string.Join(";", Optimization.All.Where(o => o.Active).Select(o => o.Id)),
                pendingEvents);
            pendingEvents = "";
            writer.WriteLine(line);
            writer.Flush();
        }
        catch (Exception e)
        {
            Log.ErrorOnce($"{PerfMod.Tag} recorder write failed: {e}", 0x57A1F);
        }
    }

    private static StreamWriter Open()
    {
        return SessionFolder.Open("perf.csv", "time,ticks,speed,tps,tps_target,fps,frame_p50_ms,frame_p99_ms,frame_max_ms,gc0,gc1,gc2,gc_pause_ms,alloc_mb_s,heap_mb,maps,pawns_spawned,things,colonists,optimizations,events");
    }

    private static string F(double value)
    {
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
