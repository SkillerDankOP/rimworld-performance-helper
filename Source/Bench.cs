using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using RimWorld;
using Verse;

namespace WaylithPerf;

internal sealed class BenchRequest
{
    public string Out { get; set; }
    public string Mode { get; set; } = "startup";
    public string Save { get; set; } = "WaylithBench";
    public int MapSize { get; set; } = 300;
    public int Colonists { get; set; } = 60;
    public int Animals { get; set; } = 60;
    public int ItemStacks { get; set; } = 4000;
    public int StockpileSize { get; set; }
    public int AgeTicks { get; set; } = 120000;
    public int WarmupTicks { get; set; } = 600;
    public int Ticks { get; set; } = 6000;
    public int MaxSeconds { get; set; } = 120;
    public float RaidPoints { get; set; }
    public bool MeasureSave { get; set; } = true;
    public bool Recorder { get; set; }
    public bool Profiler { get; set; }
    public bool? ProfilerModTargets { get; set; }
    public bool? ProfilerAllocations { get; set; }
    public bool Verify { get; set; }
    public string AbToggle { get; set; }
    public string[] ProfilerTargets { get; set; }
    public string[] TimedMethods { get; set; }
    public int AbBlocks { get; set; } = 12;
    public Dictionary<string, bool> Optimizations { get; set; } = new();
}

internal static class Bench
{
    private enum Stage
    {
        Boot,
        Loading,
        Aging,
        Warmup,
        Measuring,
        Done,
    }

    private const double ChunkMs = 250;
    private const double LoadingLimitMs = 5 * 60 * 1000;
    private const double MenuReturnGraceMs = 5000;
    private const int MaxErrorTexts = 20;
    private const string SaveFolderSeparator = "#§#";
    private const int MaxPhaseRecords = 4000;
    private const double MinPhaseRecordMs = 20;

    public static BenchRequest Request;

    private static readonly Dictionary<string, object> result = new();
    private static readonly List<Dictionary<string, object>> phases = new();
    private static readonly Dictionary<string, (int count, double ms)> phaseTotals = new();
    private static readonly List<string> errorTexts = new();
    private static readonly List<(double frame, double tick, int ticks)> frames = new();
    private static readonly Stopwatch sinceStart = new();
    private static readonly Stopwatch tickClock = new();
    [ThreadStatic] private static Stack<(string label, double start)> open;
    private static int errorCount;
    private static volatile string pendingFailure;
    private static double startOffsetMs;
    private static Stage stage;
    private static double stageStart, lastFrame, frameTickMs;
    private static int stageStartTicks, lastFrameTicks, agedTicks;
    private static (int gen0, int gen1, int gen2, long allocated, TimeSpan paused) gcBefore;
    private static bool phasesHooked;
    private static readonly List<(bool on, double frame, double tick, int ticks)> abFrames = new();
    private static Optimization abTarget;
    private static int abBlockStart, abBlockFrame;
    private static readonly List<Dictionary<string, object>> abBlocks = new();
    private static readonly Dictionary<string, (double total, double self, long calls)>[] abProfile = { new(), new() };
    private static bool abSkip;

    private static double Now => startOffsetMs + sinceStart.Elapsed.TotalMilliseconds;

    public static bool TryLoad()
    {
        if (!GenCommandLine.TryGetCommandLineArg("perfbench", out string path))
        {
            return false;
        }
        try
        {
            Request = JsonSerializer.Deserialize<BenchRequest>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Request.Out ??= Path.ChangeExtension(path, ".result.json");
        }
        catch (Exception e)
        {
            Log.Error($"{PerfMod.Tag} bench request {path} unreadable: {e.Message}");
            Request = null;
            return false;
        }
        Waylith.Audio.AudioBackend.Current?.SetOutputPaused(true);
        startOffsetMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        sinceStart.Start();
        result["request"] = Request;
        Optimization.VerifyResults = Request.Verify;
        AutoProfiler.TargetOverride = Request.ProfilerTargets;
        result["startup"] = new Dictionary<string, object> { ["perf_ctor_ms"] = Math.Round(startOffsetMs) };
        result["phases"] = phases;
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(DeepProfiler), nameof(DeepProfiler.Start)), prefix: new HarmonyMethod(typeof(Bench), nameof(PhaseStart)));
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(DeepProfiler), nameof(DeepProfiler.End)), prefix: new HarmonyMethod(typeof(Bench), nameof(PhaseEnd)));
        phasesHooked = true;
        BootProfile.Install(PerfMod.Harmony);
        TickTiming.Install(PerfMod.Harmony, Request.TimedMethods);
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(Root), nameof(Root.Update)), postfix: new HarmonyMethod(typeof(Bench), nameof(OnFrame)));
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }), postfix: new HarmonyMethod(typeof(Bench), nameof(OnError)));
        PerfMod.Harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)),
            prefix: new HarmonyMethod(typeof(Bench), nameof(TickManagerUpdatePrefix)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(Bench), nameof(TickManagerUpdatePostfix)) { priority = Priority.Last });
        foreach (string handler in new[] { nameof(GameAndMapInitExceptionHandlers.ErrorWhileLoadingGame), nameof(GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap) })
        {
            PerfMod.Harmony.Patch(AccessTools.Method(typeof(GameAndMapInitExceptionHandlers), handler), postfix: new HarmonyMethod(typeof(Bench), nameof(OnInitException)));
        }
        Log.Message($"{PerfMod.Tag} bench mode {Request.Mode}, result to {Request.Out}");
        return true;
    }

    public static bool IsEnabled(Optimization optimization, bool configured)
    {
        return Request != null && Request.Optimizations.TryGetValue(optimization.Id, out bool forced) ? forced : configured;
    }

    private static void PhaseStart(string label)
    {
        (open ??= new Stack<(string, double)>()).Push((label ?? "?", Now));
    }

    private static void PhaseEnd()
    {
        if (open == null || open.Count == 0)
        {
            return;
        }
        (string label, double start) = open.Pop();
        double now = Now;
        lock (phases)
        {
            phaseTotals.TryGetValue(label, out (int count, double ms) total);
            phaseTotals[label] = (total.count + 1, total.ms + now - start);
            if (now - start >= MinPhaseRecordMs && phases.Count < MaxPhaseRecords)
            {
                phases.Add(new Dictionary<string, object>
                {
                    ["label"] = label,
                    ["depth"] = open.Count,
                    ["thread"] = Environment.CurrentManagedThreadId,
                    ["start_ms"] = Math.Round(start, 1),
                    ["ms"] = Math.Round(now - start, 1),
                });
            }
        }
    }

    private static void OnError(string text)
    {
        lock (errorTexts)
        {
            errorCount++;
            if (errorTexts.Count < MaxErrorTexts && text != null)
            {
                string head = text.Length > 300 ? text.Substring(0, 300) : text;
                if (!errorTexts.Contains(head))
                {
                    errorTexts.Add(head);
                }
            }
        }
    }

    private static bool TickManagerUpdatePrefix()
    {
        tickClock.Restart();
        return stage != Stage.Aging;
    }

    private static void TickManagerUpdatePostfix()
    {
        frameTickMs += tickClock.Elapsed.TotalMilliseconds;
    }

    private static void OnInitException(Exception e)
    {
        pendingFailure ??= $"game init failed in {stage}: {e}";
    }

    private static void OnFrame()
    {
        try
        {
            if (!UnityEngine.Application.runInBackground)
            {
                UnityEngine.Application.runInBackground = true;
            }
            Waylith.Audio.AudioBackend.Current?.SetOutputPaused(true);
            if (pendingFailure != null)
            {
                Fail(pendingFailure);
                return;
            }
            Step();
        }
        catch (Exception e)
        {
            Fail($"bench failed in {stage}: {e}");
        }
    }

    private static void Fail(string reason)
    {
        if (stage == Stage.Done)
        {
            return;
        }
        result["error"] = reason;
        Log.Warning($"{PerfMod.Tag} {reason}");
        Finish();
    }

    private static void Step()
    {
        switch (stage)
        {
            case Stage.Boot:
                if (!PlayDataLoader.Loaded || LongEventHandler.AnyEventNowOrWaiting || Current.ProgramState != ProgramState.Entry)
                {
                    return;
                }
                ((Dictionary<string, object>)result["startup"])["main_menu_ms"] = Math.Round(Now);
                ((Dictionary<string, object>)result["startup"])["typebyname"] = TypeByNameCache.Stats;
                if (Request.Mode == "startup")
                {
                    Finish();
                    return;
                }
                Enter(Stage.Loading);
                if (Request.Mode == "generate")
                {
                    LongEventHandler.QueueLongEvent(() =>
                    {
                        Root_Play.SetupForQuickTestPlay();
                        Find.GameInitData.mapSize = Request.MapSize;
                        PageUtility.InitGameStart();
                    }, "GeneratingMap", true, GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);
                }
                else
                {
                    string save = ResolveSave(Request.Save).FirstOrDefault();
                    if (save == null)
                    {
                        Fail($"no save named {Request.Save} in {GenFilePaths.SavedGamesFolderPath}; run the generate mode first");
                        return;
                    }
                    result["save_file"] = save;
                    GameDataSaveLoader.LoadGame(save);
                }
                return;
            case Stage.Loading:
                if (Now - stageStart > LoadingLimitMs)
                {
                    Fail($"loading did not finish within {LoadingLimitMs / 1000:0} s");
                    return;
                }
                if (Current.ProgramState == ProgramState.Entry && !LongEventHandler.AnyEventNowOrWaiting && Now - stageStart > MenuReturnGraceMs)
                {
                    Fail("game returned to the main menu instead of loading");
                    return;
                }
                if (Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting || Find.CurrentMap == null)
                {
                    return;
                }
                result[Request.Mode == "generate" ? "generate_ms" : "load_ms"] = Math.Round(Now - stageStart);
                UnhookPhases();
                result["colony_loaded"] = ColonyStats();
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                if (Request.Mode == "generate")
                {
                    Grow();
                    result["colony_grown"] = ColonyStats();
                    Enter(Stage.Aging);
                }
                else
                {
                    Enter(Stage.Warmup);
                }
                return;
            case Stage.Aging:
                if (FastForward(Request.AgeTicks))
                {
                    result["age_ms"] = Math.Round(Now - stageStart);
                    result["colony_aged"] = ColonyStats();
                    double before = Now;
                    GameDataSaveLoader.SaveGame(Request.Save);
                    result["save_ms"] = Math.Round(Now - before);
                    Finish();
                }
                return;
            case Stage.Warmup:
                KeepRunning();
                if (Find.TickManager.TicksGame - stageStartTicks < Request.WarmupTicks && Now - stageStart < Request.MaxSeconds * 1000.0)
                {
                    return;
                }
                if (Request.RaidPoints > 0)
                {
                    result["raid"] = Raid(Request.RaidPoints);
                }
                frames.Clear();
                if (Request.AbToggle != null)
                {
                    abTarget = Optimization.All.FirstOrDefault(o => o.Id == Request.AbToggle && o.Applicable);
                    if (abTarget == null)
                    {
                        Fail($"no applicable optimization {Request.AbToggle} to alternate");
                        return;
                    }
                    abTarget.SetActive(false);
                    abFrames.Clear();
                    abBlocks.Clear();
                    abBlockFrame = 0;
                    abBlockStart = Find.TickManager.TicksGame;
                    abSkip = true;
                }
                AutoProfiler.BeginCapture();
                TickTiming.Reset();
                TickTiming.Recording = true;
                File.WriteAllText(Request.Out + ".measuring", Find.TickManager.TicksGame.ToString());
                gcBefore = GcNow();
                Enter(Stage.Measuring);
                return;
            case Stage.Measuring:
                KeepRunning();
                double now = Now;
                int ticks = Find.TickManager.TicksGame;
                frames.Add((now - lastFrame, frameTickMs, ticks - lastFrameTicks));
                if (abTarget != null)
                {
                    if (!abSkip)
                    {
                        abFrames.Add((abTarget.Active, now - lastFrame, frameTickMs, ticks - lastFrameTicks));
                    }
                    abSkip = false;
                    if (ticks - abBlockStart >= Request.Ticks / Math.Max(2, Request.AbBlocks))
                    {
                        var block = abFrames.Skip(abBlockFrame).ToList();
                        abBlocks.Add(new Dictionary<string, object>
                        {
                            ["on"] = abTarget.Active, ["ticks"] = block.Sum(f => f.ticks), ["tick_ms"] = Math.Round(block.Sum(f => f.tick), 2), ["wall_ms"] = Math.Round(block.Sum(f => f.frame), 2),
                        });
                        abBlockFrame = abFrames.Count;
                        AbCapture(abTarget.Active);
                        abTarget.SetActive(!abTarget.Active);
                        abBlockStart = ticks;
                        abSkip = true;
                        now = Now;
                    }
                }
                lastFrame = now;
                lastFrameTicks = ticks;
                frameTickMs = 0;
                bool timedOut = now - stageStart >= Request.MaxSeconds * 1000.0;
                if (ticks - stageStartTicks < Request.Ticks && !timedOut)
                {
                    return;
                }
                TickTiming.Recording = false;
                result["ticks"] = MeasureStats(now - stageStart, ticks - stageStartTicks, timedOut);
                result["tick_timing"] = TickTiming.Report();
                if (abTarget != null)
                {
                    result["ab"] = new Dictionary<string, object> { ["id"] = abTarget.Id, ["blocks"] = abBlocks, ["off"] = AbStats(false), ["on"] = AbStats(true),
                        ["profile_off"] = AbProfile(false), ["profile_on"] = AbProfile(true) };
                }
                result["profile"] = AutoProfiler.EndCapture(200);
                result["colony_measured"] = ColonyStats();
                if (Request.MeasureSave)
                {
                    result["save_ms"] = Math.Round(TimedScratchSave());
                }
                Finish();
                return;
        }
    }

    private static void Enter(Stage next)
    {
        stage = next;
        stageStart = Now;
        lastFrame = stageStart;
        stageStartTicks = lastFrameTicks = Current.Game?.tickManager?.TicksGame ?? 0;
        frameTickMs = 0;
        agedTicks = 0;
    }

    private static void KeepRunning()
    {
        if (Find.WindowStack.WindowsForcePause)
        {
            foreach (Window window in Find.WindowStack.Windows.Where(w => w.forcePause).ToList())
            {
                window.Close(false);
                result["closed_windows"] = (result.TryGetValue("closed_windows", out object closed) ? (int)closed : 0) + 1;
            }
        }
        if (Find.TickManager.CurTimeSpeed != TimeSpeed.Ultrafast)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
        }
    }

    private static void UnhookPhases()
    {
        if (!phasesHooked)
        {
            return;
        }
        PerfMod.Harmony.Unpatch(AccessTools.Method(typeof(DeepProfiler), nameof(DeepProfiler.Start)), HarmonyPatchType.Prefix, PerfMod.Harmony.Id);
        PerfMod.Harmony.Unpatch(AccessTools.Method(typeof(DeepProfiler), nameof(DeepProfiler.End)), HarmonyPatchType.Prefix, PerfMod.Harmony.Id);
        phasesHooked = false;
    }

    private static bool FastForward(int target)
    {
        TickManager tickManager = Find.TickManager;
        var chunk = Stopwatch.StartNew();
        while (agedTicks < target && chunk.Elapsed.TotalMilliseconds < ChunkMs)
        {
            tickManager.DoSingleTick();
            agedTicks++;
        }
        return agedTicks >= target;
    }

    private static void Grow()
    {
        Map map = Find.CurrentMap;
        Autotests_ColonyMaker.MakeColony(ColonyMakerFlag.PowerPlants, ColonyMakerFlag.Batteries, ColonyMakerFlag.WorkTables, ColonyMakerFlag.ItemsRawFood,
            ColonyMakerFlag.ColonistsMany, ColonyMakerFlag.Beds, ColonyMakerFlag.Stockpiles, ColonyMakerFlag.GrowingZones);
        for (int i = map.mapPawns.FreeColonistsSpawnedCount; i < Request.Colonists; i++)
        {
            Pawn pawn = PawnGenerator.GeneratePawn(Faction.OfPlayer.def.basicMemberKind, Faction.OfPlayer);
            foreach (WorkTypeDef work in DefDatabase<WorkTypeDef>.AllDefs)
            {
                if (!pawn.WorkTypeIsDisabled(work))
                {
                    pawn.workSettings.SetPriority(work, 3);
                }
            }
            GenSpawn.Spawn(pawn, CellFinder.RandomClosewalkCellNear(map.Center, map, 30), map);
        }
        List<PawnKindDef> animals = DefDatabase<PawnKindDef>.AllDefs
            .Where(k => k.RaceProps?.Animal == true && k.race.tradeTags?.Contains("AnimalFarm") == true && k.race.modContentPack?.IsOfficialMod == true)
            .ToList();
        for (int i = 0; i < Request.Animals && animals.Count > 0; i++)
        {
            Pawn animal = PawnGenerator.GeneratePawn(animals[i % animals.Count], Faction.OfPlayer);
            GenSpawn.Spawn(animal, CellFinder.RandomClosewalkCellNear(map.Center, map, 40), map);
        }
        if (Request.StockpileSize > 0)
        {
            var stockpile = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(stockpile);
            IntVec3 corner = map.Center + new IntVec3(55, 0, -Request.StockpileSize / 2);
            foreach (IntVec3 cell in CellRect.FromLimits(corner.x, corner.z, corner.x + Request.StockpileSize - 1, corner.z + Request.StockpileSize - 1).ClipInsideMap(map))
            {
                if (cell.Standable(map) && cell.GetEdifice(map) == null && map.zoneManager.ZoneAt(cell) == null)
                {
                    stockpile.AddCell(cell);
                }
            }
            result["stockpile_cells"] = stockpile.CellCount;
        }
        List<ThingDef> items = DefDatabase<ThingDef>.AllDefs
            .Where(d => d.category == ThingCategory.Item && d.stackLimit > 1 && d.modContentPack?.IsOfficialMod == true && !d.MadeFromStuff && DebugThingPlaceHelper.IsDebugSpawnable(d))
            .ToList();
        for (int i = 0; i < Request.ItemStacks && items.Count > 0; i++)
        {
            ThingDef def = items[i % items.Count];
            Thing thing = ThingMaker.MakeThing(def);
            thing.stackCount = Math.Max(1, def.stackLimit / 2);
            GenPlace.TryPlaceThing(thing, CellFinder.RandomClosewalkCellNear(map.Center, map, 70), map, ThingPlaceMode.Near);
        }
    }

    private static Dictionary<string, object> Raid(float points)
    {
        Map map = Find.CurrentMap;
        IncidentParms parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
        parms.points = points;
        parms.forced = true;
        parms.faction = Find.FactionManager.RandomEnemyFaction(false, false, false, TechLevel.Industrial);
        parms.raidStrategy = RaidStrategyDefOf.ImmediateAttack;
        parms.raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn;
        int before = map.mapPawns.AllPawnsSpawnedCount;
        bool fired = IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
        return new Dictionary<string, object>
        {
            ["fired"] = fired,
            ["faction"] = parms.faction?.Name,
            ["points"] = points,
            ["pawns_added"] = map.mapPawns.AllPawnsSpawnedCount - before,
        };
    }

    private static IEnumerable<string> ResolveSave(string name)
    {
        return GenFilePaths.AllSavedGameFiles
            .Select(f => Path.GetFileNameWithoutExtension(f.Name))
            .Where(n => n == name || n.EndsWith(SaveFolderSeparator + name, StringComparison.Ordinal));
    }

    private static double TimedScratchSave()
    {
        string name = Request.Save + "-scratch";
        var watch = Stopwatch.StartNew();
        GameDataSaveLoader.SaveGame(name);
        double ms = watch.Elapsed.TotalMilliseconds;
        foreach (string written in ResolveSave(name).ToList())
        {
            try
            {
                File.Delete(GenFilePaths.FilePathForSavedGame(written));
            }
            catch (Exception e)
            {
                Log.Warning($"{PerfMod.Tag} could not delete bench scratch save {written}: {e.Message}");
            }
        }
        return ms;
    }

    private static (int, int, int, long, TimeSpan) GcNow()
    {
        return (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalAllocatedBytes(), GC.GetTotalPauseDuration());
    }

    private static Dictionary<string, object> MeasureStats(double wallMs, int ticks, bool timedOut)
    {
        double[] frameTimes = frames.Select(f => f.frame).OrderBy(x => x).ToArray();
        double[] tickTimes = frames.Select(f => f.tick).OrderBy(x => x).ToArray();
        double tickSum = tickTimes.Sum();
        var stats = new Dictionary<string, object>
        {
            ["ticks"] = ticks,
            ["timed_out"] = timedOut,
            ["wall_ms"] = Math.Round(wallMs),
            ["tps"] = Math.Round(ticks / (wallMs / 1000.0), 1),
            ["fps"] = Math.Round(frameTimes.Length / (wallMs / 1000.0), 1),
            ["tick_mean_ms"] = ticks == 0 ? 0 : Math.Round(tickSum / ticks, 3),
            ["tick_share"] = Math.Round(tickSum / wallMs, 3),
            ["frames"] = frameTimes.Length,
        };
        AddDistribution(stats, frameTimes, "frame");
        AddDistribution(stats, tickTimes, "frame_tick");
        stats["gc0"] = GC.CollectionCount(0) - gcBefore.gen0;
        stats["gc1"] = GC.CollectionCount(1) - gcBefore.gen1;
        stats["gc2"] = GC.CollectionCount(2) - gcBefore.gen2;
        stats["gc_pause_ms"] = Math.Round((GC.GetTotalPauseDuration() - gcBefore.paused).TotalMilliseconds, 1);
        stats["alloc_mb"] = Math.Round((GC.GetTotalAllocatedBytes() - gcBefore.allocated) / 1048576.0, 1);
        return stats;
    }

    private static void AbCapture(bool on)
    {
        List<Dictionary<string, object>> rows = AutoProfiler.EndCapture(400);
        if (rows == null)
        {
            return;
        }
        Dictionary<string, (double total, double self, long calls)> into = abProfile[on ? 1 : 0];
        foreach (Dictionary<string, object> row in rows.Skip(1))
        {
            string label = (string)row["label"];
            into.TryGetValue(label, out (double total, double self, long calls) sum);
            into[label] = (sum.total + (double)row["total_ms"], sum.self + (double)row["self_ms"], sum.calls + (long)row["calls"]);
        }
        AutoProfiler.BeginCapture();
    }

    private static List<Dictionary<string, object>> AbProfile(bool on)
    {
        return abProfile[on ? 1 : 0].OrderByDescending(p => p.Value.total).Take(60).Select(p => new Dictionary<string, object>
        {
            ["label"] = p.Key, ["total_ms"] = Math.Round(p.Value.total, 2), ["self_ms"] = Math.Round(p.Value.self, 2), ["calls"] = p.Value.calls,
        }).ToList();
    }

    private static Dictionary<string, object> AbStats(bool on)
    {
        var block = abFrames.Where(f => f.on == on).ToList();
        int ticks = block.Sum(f => f.ticks);
        double wall = block.Sum(f => f.frame);
        return new Dictionary<string, object>
        {
            ["ticks"] = ticks,
            ["frames"] = block.Count,
            ["wall_ms"] = Math.Round(wall),
            ["tps"] = wall == 0 ? 0 : Math.Round(ticks / (wall / 1000.0), 1),
            ["tick_mean_ms"] = ticks == 0 ? 0 : Math.Round(block.Sum(f => f.tick) / ticks, 4),
        };
    }

    private static void AddDistribution(Dictionary<string, object> stats, double[] sorted, string prefix)
    {
        double Pct(double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        stats[prefix + "_p50_ms"] = Math.Round(Pct(0.5), 3);
        stats[prefix + "_p90_ms"] = Math.Round(Pct(0.9), 3);
        stats[prefix + "_p99_ms"] = Math.Round(Pct(0.99), 3);
        stats[prefix + "_max_ms"] = sorted.Length == 0 ? 0 : Math.Round(sorted[^1], 3);
    }

    private static Dictionary<string, object> ColonyStats()
    {
        Map map = Find.CurrentMap;
        return new Dictionary<string, object>
        {
            ["ticks_game"] = Find.TickManager.TicksGame,
            ["map_size"] = map?.Size.x ?? 0,
            ["pawns_spawned"] = map?.mapPawns.AllPawnsSpawnedCount ?? 0,
            ["colonists"] = map?.mapPawns.FreeColonistsSpawnedCount ?? 0,
            ["things"] = map?.listerThings.AllThings.Count ?? 0,
        };
    }

    private static void Finish()
    {
        if (stage == Stage.Done)
        {
            return;
        }
        stage = Stage.Done;
        result["total_ms"] = Math.Round(Now);
        result["optimizations"] = Optimization.All.Where(o => o.Active).Select(o => o.Id).ToList();
        result["verify"] = Optimization.All.Where(o => o.Active && o.Checked > 0)
            .ToDictionary(o => o.Id, o => new Dictionary<string, long> { ["checked"] = o.Checked, ["mismatches"] = o.Mismatches });
        result["running_mods"] = LoadedModManager.RunningModsListForReading.Count;
        result["boot"] = BootProfile.Report();
        result["game_version"] = VersionControl.CurrentVersionStringWithRev;
        lock (errorTexts)
        {
            result["error_count"] = errorCount;
            result["error_texts"] = errorTexts.ToList();
        }
        lock (phases)
        {
            result["phase_totals"] = phaseTotals.OrderByDescending(p => p.Value.ms).Take(300)
                .Select(p => new Dictionary<string, object> { ["label"] = p.Key, ["count"] = p.Value.count, ["ms"] = Math.Round(p.Value.ms, 1) }).ToList();
        }
        try
        {
            File.WriteAllText(Request.Out, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Log.Message($"{PerfMod.Tag} bench result written to {Request.Out}");
        }
        catch (Exception e)
        {
            Log.Error($"{PerfMod.Tag} bench result write failed: {e}");
        }
        Root.Shutdown();
    }
}
