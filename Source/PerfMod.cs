using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace WaylithPerf;

public class PerfSettings : ModSettings
{
    public bool recorder;
    public bool autoProfiler;
    public bool profilerInstrumentation = true;
    public bool profilerModTargets = true;
    public bool profilerAllocations;
    public Dictionary<string, bool> enabled = new();

    public override void ExposeData()
    {
        Scribe_Values.Look(ref recorder, "recorder");
        Scribe_Values.Look(ref autoProfiler, "autoProfiler");
        Scribe_Values.Look(ref profilerInstrumentation, "profilerInstrumentation", true);
        Scribe_Values.Look(ref profilerModTargets, "profilerModTargets", true);
        Scribe_Values.Look(ref profilerAllocations, "profilerAllocations", false);
        Scribe_Collections.Look(ref enabled, "enabled", LookMode.Value, LookMode.Value);
        enabled ??= new Dictionary<string, bool>();
    }

    public bool IsEnabled(Optimization optimization)
    {
        return enabled.TryGetValue(optimization.Id, out bool value) ? value : optimization.DefaultOn;
    }
}

public class PerfMod : Mod
{
    internal const string Tag = "[Performance Helper]";
    internal static readonly Harmony Harmony = new("skillerdankop.performancehelper");
    internal static PerfSettings Settings;

    public PerfMod(ModContentPack content) : base(content)
    {
        Settings = GetSettings<PerfSettings>();
        if (Bench.TryLoad())
        {
            Settings.recorder = Bench.Request.Recorder;
            Settings.autoProfiler = Bench.Request.Profiler;
            Settings.profilerModTargets = Bench.Request.ProfilerModTargets ?? Settings.profilerModTargets;
            Settings.profilerAllocations = Bench.Request.ProfilerAllocations ?? Settings.profilerAllocations;
        }
        Recorder.Install();
        foreach (Optimization optimization in Optimization.All)
        {
            optimization.SetActive(Bench.IsEnabled(optimization, Settings.IsEnabled(optimization)));
        }
    }

    public override string SettingsCategory()
    {
        return Content.Name;
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var listing = new Listing_Standard();
        listing.Begin(inRect);
        listing.CheckboxLabeled("CSV recorder (writes to the Performance Helper folder next to saves)", ref Settings.recorder);
        listing.CheckboxLabeled("Auto profiler: per-minute top costs and slow-frame breakdowns", ref Settings.autoProfiler);
        if (Settings.autoProfiler)
        {
            listing.CheckboxLabeled("   Instrument methods (needed to see which code is slow)", ref Settings.profilerInstrumentation);
            listing.CheckboxLabeled("   Include mod tick, patch and GUI methods", ref Settings.profilerModTargets);
            listing.CheckboxLabeled("   Track allocations by type (higher overhead)", ref Settings.profilerAllocations);
        }
        listing.Label($"Profiler: {AutoProfiler.Status}");
        listing.GapLine();
        foreach (Optimization optimization in Optimization.All)
        {
            if (!optimization.Applicable)
            {
                listing.Label($"{optimization.Label} (not applicable: target mod not loaded)");
                continue;
            }
            bool on = optimization.Active;
            listing.CheckboxLabeled($"{optimization.Label}{(optimization.Failed ? " (failed to apply, see log)" : "")}", ref on, optimization.Description);
            if (on != optimization.Active)
            {
                Settings.enabled[optimization.Id] = on;
                optimization.SetActive(on);
                Recorder.MarkEvent($"{optimization.Id}={(on ? "on" : "off")}");
            }
        }
        listing.End();
    }
}
