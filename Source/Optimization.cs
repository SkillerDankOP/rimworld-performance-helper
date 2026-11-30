using System;
using System.Collections.Generic;
using System.Threading;
using Verse;

namespace WaylithPerf;

public abstract class Optimization
{
    public static readonly List<Optimization> All = new()
    {
        new SealedTypeCheck(),
        new ModSettingsLookupCache(),
        new LocationGeneratorCount(),
        new NativeDeflate(),
        new ResearchStatLookupIndex(),
        new DualWieldVerbListSkip(),
        new TypeByNameCache(),
        new HarIlScanFilter(),
    };

    public static bool VerifyResults;

    public abstract string Id { get; }
    public abstract string Label { get; }
    public abstract string Description { get; }
    public virtual bool DefaultOn => true;
    public virtual bool Applicable => true;
    public bool Active { get; private set; }
    public bool Failed { get; private set; }
    public long Checked => Interlocked.Read(ref checkedCount);
    public long Mismatches => Interlocked.Read(ref mismatchCount);
    private long checkedCount, mismatchCount;

    protected void Record(bool same, Func<string> detail)
    {
        Interlocked.Increment(ref checkedCount);
        if (!same && Interlocked.Increment(ref mismatchCount) <= 5)
        {
            Log.Warning($"{PerfMod.Tag} {Id} result differs from the original: {detail()}");
        }
    }

    protected abstract void Patch();
    protected abstract void Unpatch();

    public void SetActive(bool on)
    {
        if (on == Active || !Applicable)
        {
            return;
        }
        try
        {
            if (on)
            {
                Patch();
            }
            else
            {
                Unpatch();
            }
            Active = on;
            Failed = false;
        }
        catch (Exception e)
        {
            Failed = true;
            Log.Error($"{PerfMod.Tag} {Id} {(on ? "enable" : "disable")} failed: {e}");
        }
    }
}
