using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal sealed class ResearchStatLookupIndex : Optimization
{
    private const string TypeName = "ResearchableStatUpgrades.StatPart_ResearchDependent";
    private static readonly MethodInfo AllPawnsGetter = AccessTools.PropertyGetter(typeof(MapPawns), nameof(MapPawns.AllPawns));
    private static readonly MethodInfo PawnListFind = AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.Find));
    private static readonly MethodInfo BuildingListFind = AccessTools.Method(typeof(List<Building>), nameof(List<Building>.Find));
    private static readonly AccessTools.FieldRef<List<Building>, int> Version = AccessTools.FieldRefAccess<List<Building>, int>("_version");
    private static readonly ConditionalWeakTable<List<Building>, LoadIdIndex> Indexes = new();
    private static readonly Dictionary<Type, FieldInfo> IdFields = new();
    private static ResearchStatLookupIndex instance;
    private static bool? idsPatched;
    private MethodInfo pawnTarget, buildingTarget;
    private bool resolved;

    private sealed class LoadIdIndex
    {
        public int version = -1, count = -1;
        public readonly Dictionary<string, Building> byId = new();
    }

    public override string Id => "rsu-stat-lookup";
    public override string Label => "Researchable Stat Upgrades: indexed pawn and building lookup";
    public override string Description => "StatPart_ResearchDependent.ShouldApplyFactorToPawn rebuilds MapPawns.AllPawns, a scan of every container on the map, and FindBuilding builds and compares the load ID string of every colony building, on each stat calculation. Spawned pawns are searched first and buildings go through a load ID index rebuilt when the list changes; the same pawn or building is found.";
    public override bool Applicable => Resolve();

    private bool Resolve()
    {
        if (!resolved)
        {
            resolved = true;
            Type type = AccessTools.TypeByName(TypeName);
            pawnTarget = type == null ? null : AccessTools.Method(type, "ShouldApplyFactorToPawn");
            buildingTarget = type == null ? null : AccessTools.Method(type, "FindBuilding");
        }
        return pawnTarget != null && buildingTarget != null;
    }

    protected override void Patch()
    {
        instance = this;
        idsPatched = null;
        PerfMod.Harmony.Patch(pawnTarget, transpiler: new HarmonyMethod(typeof(ResearchStatLookupIndex), nameof(PawnTranspiler)));
        PerfMod.Harmony.Patch(buildingTarget, transpiler: new HarmonyMethod(typeof(ResearchStatLookupIndex), nameof(BuildingTranspiler)));
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(pawnTarget, AccessTools.Method(typeof(ResearchStatLookupIndex), nameof(PawnTranspiler)));
        PerfMod.Harmony.Unpatch(buildingTarget, AccessTools.Method(typeof(ResearchStatLookupIndex), nameof(BuildingTranspiler)));
    }

    private static IEnumerable<CodeInstruction> PawnTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var output = new List<CodeInstruction>();
        int getters = 0, finds = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(AllPawnsGetter))
            {
                getters++;
                output.Add(new CodeInstruction(OpCodes.Nop) { labels = instruction.labels, blocks = instruction.blocks });
            }
            else if (getters > finds && instruction.Calls(PawnListFind))
            {
                finds++;
                output.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ResearchStatLookupIndex), nameof(FindPawn))) { labels = instruction.labels, blocks = instruction.blocks });
            }
            else
            {
                output.Add(instruction);
            }
        }
        if (getters != 1 || finds != 1)
        {
            throw new InvalidOperationException($"expected one AllPawns.Find in ShouldApplyFactorToPawn, found {getters} getters and {finds} finds");
        }
        return output;
    }

    private static IEnumerable<CodeInstruction> BuildingTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var output = new List<CodeInstruction>();
        int finds = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(BuildingListFind))
            {
                finds++;
                output.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ResearchStatLookupIndex), nameof(FindBuilding))) { labels = instruction.labels, blocks = instruction.blocks });
            }
            else
            {
                output.Add(instruction);
            }
        }
        if (finds != 2)
        {
            throw new InvalidOperationException($"expected two building list finds in FindBuilding, found {finds}");
        }
        return output;
    }

    public static Pawn FindPawn(MapPawns pawns, Predicate<Pawn> match)
    {
        Pawn found = null;
        IReadOnlyList<Pawn> spawned = pawns.AllPawnsSpawned;
        for (int i = 0; i < spawned.Count; i++)
        {
            if (match(spawned[i]))
            {
                found = spawned[i];
                break;
            }
        }
        found ??= pawns.AllPawnsUnspawned.Find(match);
        if (VerifyResults)
        {
            Pawn slow = pawns.AllPawns.Find(match);
            instance.Record(slow == found, () => $"pawn {found.ToStringSafe()} vs {slow.ToStringSafe()}");
            return slow;
        }
        return found;
    }

    public static Building FindBuilding(List<Building> buildings, Predicate<Building> match)
    {
        if (idsPatched == null)
        {
            List<string> owners = new[] { AccessTools.Method(typeof(Thing), nameof(Thing.GetUniqueLoadID)), AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.ThingID)) }
                .SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()).ToList();
            idsPatched = owners.Count > 0;
            if (owners.Count > 0)
            {
                Log.Warning($"{PerfMod.Tag} {instance.Id} building index stays off: load IDs are patched by {string.Join(", ", owners)}");
            }
        }
        string id = idsPatched == true ? null : LoadId(match);
        if (id == null)
        {
            return buildings.Find(match);
        }
        LoadIdIndex index = Indexes.GetValue(buildings, _ => new LoadIdIndex());
        Building found;
        lock (index)
        {
            int version = Version(buildings);
            if (index.version != version || index.count != buildings.Count)
            {
                index.byId.Clear();
                foreach (Building building in buildings)
                {
                    if (building != null)
                    {
                        index.byId.TryAdd(building.GetUniqueLoadID(), building);
                    }
                }
                index.version = version;
                index.count = buildings.Count;
            }
            index.byId.TryGetValue(id, out found);
        }
        if (VerifyResults)
        {
            Building slow = buildings.Find(match);
            instance.Record(slow == found, () => $"building {found.ToStringSafe()} vs {slow.ToStringSafe()} for {id}");
            return slow;
        }
        return found;
    }

    private static string LoadId(Predicate<Building> match)
    {
        object target = match.Target;
        if (target == null)
        {
            return null;
        }
        Type type = target.GetType();
        FieldInfo field;
        lock (IdFields)
        {
            if (!IdFields.TryGetValue(type, out field))
            {
                field = match.Method.Name.Contains("FindBuilding") ? AccessTools.Field(type, "thingID") : null;
                IdFields[type] = field?.FieldType == typeof(string) ? field : null;
                field = IdFields[type];
            }
        }
        return field?.GetValue(target) as string;
    }
}
