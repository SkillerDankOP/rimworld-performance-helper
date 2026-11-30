using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace WaylithPerf;

internal sealed class LocationGeneratorCount : Optimization
{
    private static readonly MethodInfo Target = AccessTools.Method(typeof(WorldComponent_LocationGenerator), nameof(WorldComponent_LocationGenerator.WorldComponentTick));
    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(LocationGeneratorCount), nameof(Transpiler));
    private static readonly MethodInfo SlowCount = typeof(GenCollection).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(m => m.Name == nameof(GenCollection.Count) && m.IsGenericMethodDefinition && m.GetParameters() is { Length: 2 } p
            && p[0].ParameterType.IsGenericType && p[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)
            && p[1].ParameterType.IsGenericType && p[1].ParameterType.GetGenericTypeDefinition() == typeof(Predicate<>))
        .MakeGenericMethod(typeof(Tile));
    private static readonly HashSet<PlanetTile> generatedTiles = new();
    private static bool checkedOnce, mismatch;

    public override string Id => "location-generator-count";
    public override string Label => "Fast generated-location count";
    public override string Description => "Every 90,000 ticks WorldComponent_LocationGenerator checks each planet tile against every world object, a 115-240 ms stall on a large world. The count is taken from the world objects instead, with identical results.";

    protected override void Patch()
    {
        PerfMod.Harmony.Patch(Target, transpiler: new HarmonyMethod(Replacement));
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(Target, Replacement);
    }

    public static int CountGeneratedLocations(List<Tile> tiles, Predicate<Tile> predicate)
    {
        if (mismatch || predicate.Target is not WorldComponent_LocationGenerator generator || !predicate.Method.Name.Contains("WorldComponentTick"))
        {
            return tiles.Count(predicate);
        }
        int fast = FastCount(tiles, generator);
        if (!checkedOnce)
        {
            checkedOnce = true;
            int slow = tiles.Count(predicate);
            mismatch = slow != fast;
            if (mismatch)
            {
                Log.Error($"{PerfMod.Tag} location-generator-count disagrees with vanilla ({fast} vs {slow}); using the vanilla count");
                return slow;
            }
            Log.Message($"{PerfMod.Tag} location-generator-count matches vanilla on first use ({fast} generated locations on {tiles.Count} tiles)");
        }
        return fast;
    }

    private static int FastCount(List<Tile> tiles, WorldComponent_LocationGenerator generator)
    {
        generatedTiles.Clear();
        List<WorldObject> objects = generator.world.worldObjects.AllWorldObjects;
        for (int i = 0; i < objects.Count; i++)
        {
            if (objects[i].isGeneratedLocation)
            {
                generatedTiles.Add(objects[i].Tile);
            }
        }
        if (generatedTiles.Count == 0)
        {
            return 0;
        }
        int count = 0;
        for (int i = 0; i < tiles.Count; i++)
        {
            if (generatedTiles.Contains(tiles[i].tile))
            {
                count++;
            }
        }
        return count;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(SlowCount))
            {
                instruction.operand = AccessTools.Method(typeof(LocationGeneratorCount), nameof(CountGeneratedLocations));
                replaced++;
            }
            yield return instruction;
        }
        if (replaced != 1)
        {
            throw new InvalidOperationException($"expected one tile count call, found {replaced}");
        }
    }
}
