using System.Buffers.Binary;
using LocalExile.Client.Sdk.Engine;

namespace FilthyCheater.Client;

internal enum MapIconKind : byte
{
    Waypoint, Checkpoint, Exit, Shrine, Strongbox, Essence, Breach, Abyss, Ritual, Expedition, Legion, Blight, Harvest,
    Delirium, Ultimatum, Heist, Syndicate, Incursion, Delve, Altar, Smuggler, Trial, Switch, Quest, MapOre,
    // Appended only: existing persisted names keep their bit positions. ChoicesNode's migration enables these for
    // legacy settings files, while a settings save written by this version records its explicit choices.
    Mercenary, Crucible, SyndicateLab,
}

internal readonly record struct MapIcon(MapIconKind Kind, string Label, float Gx, float Gy, float Wx, float Wy, float Wz, uint EntityId = 0);

/// <summary>
/// Remembers which map gate led into the current Ascendancy trial area. LocalExile leaves that map-side EntrancePortal
/// visible after the trial is completed; the trial area itself reveals the completion by creating a plain return
/// AreaTransition (EntrancePortal). Retire only the originating area instance + entity id, so other unfinished trials
/// and ordinary entrances remain untouched. The completed set is intentionally small and process-local; it is not a
/// substitute for native state and is rebuilt when the game reloads.
/// </summary>
internal sealed class TrialPortalMemory
{
    const int MaxRetired = 64;
    readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    readonly Queue<string> _order = new();
    string _originKey = string.Empty;
    uint _originEntityId;
    public bool InTrialArea { get; private set; }

    public void OnAreaEntered(string areaId, string areaKey)
    {
        InTrialArea = !string.IsNullOrEmpty(areaId)
            && areaId.StartsWith("EndGame_Labyrinth_trials_", StringComparison.OrdinalIgnoreCase);
        if (InTrialArea) return;
        _originKey = string.Empty;
        _originEntityId = 0;
    }

    public void NoteMapTrialPortal(string areaKey, uint entityId, bool retired)
    {
        if (InTrialArea || retired || entityId == 0 || string.IsNullOrEmpty(areaKey)) return;
        _originKey = areaKey;
        _originEntityId = entityId;
    }

    public bool IsRetired(string areaKey, uint entityId) =>
        entityId != 0 && _retired.Contains(areaKey + "|" + entityId);

    public string CurrentOriginKey => _originKey;
    public uint CurrentOriginEntityId => _originEntityId;

    public bool NoteTrialReturnPortal(bool isCompletedReturnPortal)
    {
        if (!InTrialArea || !isCompletedReturnPortal || _originEntityId == 0 || _originKey.Length == 0) return false;
        string key = _originKey + "|" + _originEntityId;
        if (!_retired.Add(key)) return false;
        _order.Enqueue(key);
        while (_retired.Count > MaxRetired && _order.Count > 0) _retired.Remove(_order.Dequeue());
        return true;
    }
}

/// <summary>
/// Tracks a live Syndicate Laboratory on the current map. The map-side Entrance stays a normal targetable teleport
/// after Research is won; LocalExile only creates its client-world return portal (high object id, plain AreaTransition)
/// when the mission choices complete. Remember that association per area instance/entity and retire only this gate.
/// </summary>
internal sealed class SyndicateLabMemory
{
    const int MaxRetired = 64;
    readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    readonly Queue<string> _order = new();
    string _areaKey = string.Empty;
    uint _entityId;
    public bool HasPending => _entityId != 0 && _areaKey.Length != 0;

    public void OnAreaEntered()
    {
        _areaKey = string.Empty;
        _entityId = 0;
    }

    public void NoteMapPortal(string areaKey, uint entityId)
    {
        if (entityId == 0 || string.IsNullOrEmpty(areaKey)) return;
        _areaKey = areaKey;
        _entityId = entityId;
    }

    public bool IsRetired(string areaKey, uint entityId) =>
        entityId != 0 && _retired.Contains(areaKey + "|" + entityId);

    public bool ObserveCompletion(bool returnPortalPresent)
    {
        if (!returnPortalPresent || !HasPending) return false;
        string key = _areaKey + "|" + _entityId;
        _areaKey = string.Empty;
        _entityId = 0;
        if (!_retired.Add(key)) return false;
        _order.Enqueue(key);
        while (_retired.Count > MaxRetired && _order.Count > 0) _retired.Remove(_order.Dequeue());
        return true;
    }
}

/// <summary>
/// Remembers a map-side corrupted/Vaal entrance and the side area it led to. Completion is observed inside that
/// area from the native Vaal Vessel becoming Opened; only then is the originating parent area instance/entity retired.
/// Entering any ordinary area clears the pending association, so unrelated entrances retain existing Exit behavior.
/// </summary>
internal sealed class VaalSideAreaMemory
{
    const int MaxRetired = 64;
    readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    readonly Queue<string> _order = new();
    string _originKey = string.Empty;
    uint _originEntityId;
    public bool InSideArea { get; private set; }
    public bool NeedsCompletionProbe => InSideArea && _originEntityId != 0 && _originKey.Length != 0;

    public void OnAreaEntered(string areaId, string areaKey)
    {
        InSideArea = MapIcons.IsVaalSideAreaId(areaId);
        if (InSideArea) return;
        _originKey = string.Empty;
        _originEntityId = 0;
    }

    public void NoteMapEntrance(string areaKey, uint entityId)
    {
        if (InSideArea || entityId == 0 || string.IsNullOrEmpty(areaKey)) return;
        _originKey = areaKey;
        _originEntityId = entityId;
    }

    public bool IsRetired(string areaKey, uint entityId) =>
        entityId != 0 && _retired.Contains(areaKey + "|" + entityId);

    public bool ObserveCompletion(bool vesselOpened)
    {
        if (!NeedsCompletionProbe || !vesselOpened) return false;
        string key = _originKey + "|" + _originEntityId;
        _originKey = string.Empty;
        _originEntityId = 0;
        if (!_retired.Add(key)) return false;
        _order.Enqueue(key);
        while (_retired.Count > MaxRetired && _order.Count > 0) _retired.Remove(_order.Dequeue());
        return true;
    }
}

/// <summary>
/// Remember which minimap icons were already revealed, per area instance (area id + generation seed). The old set
/// was cleared on every area change, so completed hidden icons came back after returning from the hideout to the
/// same map instance, and entity ids from one area could collide with another area.
/// </summary>
internal sealed class IconRevealMemory
{
    const int MaxAreas = 24;
    readonly Dictionary<string, HashSet<uint>> _sets = new(StringComparer.Ordinal);
    readonly Queue<string> _order = new();

    public HashSet<uint> ForArea(string? key)
    {
        if (string.IsNullOrEmpty(key)) return [];
        if (_sets.TryGetValue(key, out HashSet<uint>? found)) return found;
        HashSet<uint> set = [];
        _sets[key] = set;
        _order.Enqueue(key);
        while (_sets.Count > MaxAreas && _order.Count > 0)
        {
            string oldest = _order.Dequeue();
            if (!string.Equals(oldest, key, StringComparison.Ordinal)) _sets.Remove(oldest);
        }
        return set;
    }
}

/// <summary>
/// Map icons: every minimap icon of the area (the game's hidden ones too: strongboxes, shrines, essences, league
/// mechanics before you discover them) and the strongboxes among the chests around you, as a colored glyph on the map.
/// </summary>
internal static class MapIcons
{
    public const int MaxIconsPerFrame = 160;

    // Per kind: glyph, color. Same order as MapIconKind.
    private static readonly (string Glyph, uint Color)[] Style =
    [
        ("W", OverlayColors.Rgba(255, 226, 72, 255)),   // Waypoint
        ("C", OverlayColors.Rgba(255, 226, 72, 255)),   // Checkpoint
        (">", OverlayColors.Rgba(212, 120, 255, 255)),  // Exit
        ("S", OverlayColors.Rgba(90, 230, 120, 255)),   // Shrine
        ("$", OverlayColors.Rgba(255, 190, 40, 255)),   // Strongbox
        ("E", OverlayColors.Rgba(200, 110, 255, 255)),  // Essence
        ("B", OverlayColors.Rgba(170, 90, 255, 255)),   // Breach
        ("A", OverlayColors.Rgba(60, 220, 190, 255)),   // Abyss
        ("R", OverlayColors.Rgba(255, 70, 70, 255)),    // Ritual
        ("X", OverlayColors.Rgba(255, 150, 60, 255)),   // Expedition
        ("L", OverlayColors.Rgba(220, 220, 255, 255)),  // Legion
        ("Bl", OverlayColors.Rgba(190, 230, 60, 255)),  // Blight
        ("H", OverlayColors.Rgba(80, 200, 255, 255)),   // Harvest
        ("D", OverlayColors.Rgba(235, 235, 235, 255)),  // Delirium
        ("U", OverlayColors.Rgba(255, 110, 40, 255)),   // Ultimatum
        ("He", OverlayColors.Rgba(150, 200, 255, 255)), // Heist
        ("Sy", OverlayColors.Rgba(120, 255, 120, 255)), // Syndicate
        ("I", OverlayColors.Rgba(255, 200, 120, 255)),  // Incursion
        ("Dv", OverlayColors.Rgba(120, 180, 255, 255)), // Delve
        ("Al", OverlayColors.Rgba(255, 120, 200, 255)), // Altar
        ("Sm", OverlayColors.Rgba(200, 160, 110, 255)), // Smuggler
        ("T", OverlayColors.Rgba(255, 255, 160, 255)),  // Trial
        ("Sw", OverlayColors.Rgba(180, 180, 180, 255)), // Switch
        ("Q", OverlayColors.Rgba(120, 255, 255, 255)),  // Quest
        ("Or", OverlayColors.Rgba(240, 205, 120, 255)), // MapOre (Settlers map ore, not Delve)
        ("M", OverlayColors.Rgba(255, 170, 70, 255)),   // Mercenary
        ("Cf", OverlayColors.Rgba(255, 105, 85, 255)),  // Crucible
        ("Lab", OverlayColors.Rgba(100, 235, 180, 255)),// SyndicateLab
    ];

    private static readonly uint BaseOutline = OverlayColors.Rgba(8, 10, 14, 225);
    private static readonly uint BaseText = OverlayColors.Rgba(10, 10, 14, 255);
    private static readonly uint BaseBadgeBg = OverlayColors.Rgba(14, 16, 22, 205);
    private static float _opacity = 1f;
    private static uint ColOutline = BaseOutline;
    private static uint ColText = BaseText;
    private static uint ColBadgeBg = BaseBadgeBg;

    /// <summary>Scales only alpha of the icon layer, following the shared MapHack Opacity setting.</summary>
    public static void SetOpacity(float opacity)
    {
        if (!float.IsFinite(opacity)) opacity = 1f;
        opacity = Math.Clamp(opacity, 0.1f, 1f);
        if (MathF.Abs(opacity - _opacity) < 0.0001f) return;
        _opacity = opacity;
        ColOutline = MapHackDraw.Fade(BaseOutline, opacity);
        ColText = MapHackDraw.Fade(BaseText, opacity);
        ColBadgeBg = MapHackDraw.Fade(BaseBadgeBg, opacity);
    }

    // Substring of the minimap icon id -> kind and label; first match wins (order matters: "Strongbox" before "Heist").
    private static readonly (string Key, MapIconKind Kind, string Label)[] Rules =
    [
        ("Waypoint", MapIconKind.Waypoint, "传送点"),
        ("Checkpoint", MapIconKind.Checkpoint, "检查点"),
        ("AreaTransition", MapIconKind.Exit, "区域出口"),
        ("EntrancePortal", MapIconKind.Exit, "区域出口"),
        ("Stairs", MapIconKind.Exit, "楼梯"),
        ("Shrine", MapIconKind.Shrine, "神龛"),
        ("Strongbox", MapIconKind.Strongbox, "保险箱"),
        ("Blight", MapIconKind.Blight, "菌潮"),
        ("Heist", MapIconKind.Heist, "夺宝奇兵"),
        ("Altar", MapIconKind.Altar, "祭坛"),
        ("Smuggler", MapIconKind.Smuggler, "走私者秘藏"),
        ("Sumggler", MapIconKind.Smuggler, "走私者秘藏"), // GGG typo in MinimapIcons.datc64
        ("Switch", MapIconKind.Switch, "开关"),
        ("Lever", MapIconKind.Switch, "拉杆"),
        ("Quest", MapIconKind.Quest, "任务"),
    ];

    /// <summary>Setting names of the kinds ("shrine", "strongbox", ...), in MapIconKind order.</summary>
    public static readonly string[] KindKeys = [.. Enum.GetNames<MapIconKind>().Select(n => n.ToLowerInvariant())];

    /// <summary>Localized captions shown for each kind, in MapIconKind order; KindKeys stay the persisted setting values.</summary>
    public static readonly string[] KindLabels =
    [
        "传送点", "检查点", "区域出口", "神龛", "保险箱", "精华", "裂隙", "深渊", "驱灵祭坛", "先祖秘藏", "永恒军团", "菌潮",
        "庄园", "惊悸迷雾", "最后通牒", "夺宝奇兵", "不朽辛迪加", "穿越", "地心探索", "祭坛", "走私者秘藏", "试炼", "开关", "任务",
        "矿藏", "佣兵", "熔炉", "辛迪加实验室",
    ];
    // OreType* is the five Settlers map-ore outcrops, not Delve. Keep their exact ids out of the Delve bucket;
    // this also stops unrelated future "OreType..." icons being painted as Delve objectives.
    private static readonly (string Id, MapIconKind Kind, string Label)[] ExactRules =
    [
        // Area entrances/exits are navigation anchors, not league event labels. Keep them explicit so the
        // league-family narrowing below does not swallow IncursionDoor*, LabyrinthDoor or ExpeditionCavernEntrance
        // together with their old broad event prefix.
        ("Entrance", MapIconKind.Exit, "区域入口"),
        ("AncestralArenaEntrance", MapIconKind.Exit, "区域出口"),
        ("AzmeriWoodsEntrance", MapIconKind.Exit, "区域出口"),
        ("ExpeditionCavernEntrance", MapIconKind.Exit, "区域出口"),
        ("IncursionDoorLocked", MapIconKind.Exit, "区域出口"),
        ("IncursionDoorOpen", MapIconKind.Exit, "区域出口"),
        ("LabyrinthDoor", MapIconKind.Exit, "区域出口"),
        ("SynthesisFragmentEntrance", MapIconKind.Exit, "区域出口"),
        // Vaal side-area entrances use the dedicated MinimapIcons.VaalSideArea row (not an *Entrance* name).
        ("VaalSideArea", MapIconKind.Exit, "腐化区域入口"),
        // LabyrinthLever.ot is reused by many map switch objects outside the Labyrinth, not just a trial piece.
        ("LabyrinthLever", MapIconKind.Switch, "拉杆"),
        ("OreTypeVerisium", MapIconKind.MapOre, "矿藏"),
        ("OreTypePetrifiedWood", MapIconKind.MapOre, "矿藏"),
        ("OreTypeDemonCopper", MapIconKind.MapOre, "矿藏"),
        ("OreTypeCrimsonIron", MapIconKind.MapOre, "矿藏"),
        ("OreTypeBismuth", MapIconKind.MapOre, "矿藏"),
        // League events have many decorative/transient rows sharing the league name. Only the actual primary
        // anchors are listed here; Reward*, *Inactive and RitualRuneFinished were previously picked up by broad
        // substring rules and produced duplicate or stale labels. Keep these exact after reviewing the table.
        ("AbyssPitActive", MapIconKind.Abyss, "深渊"),
        ("AbyssCrackActive", MapIconKind.Abyss, "深渊"),
        ("AbyssChestActive", MapIconKind.Abyss, "深渊"),
        ("AfflictionInitiator", MapIconKind.Delirium, "惊悸迷雾"),
        ("DeliriumBoss1", MapIconKind.Delirium, "惊悸迷雾"),
        ("DeliriumBossFinal", MapIconKind.Delirium, "惊悸迷雾"),
        ("RitualRune", MapIconKind.Ritual, "驱灵祭坛"),
        ("ExpeditionDetonator", MapIconKind.Expedition, "先祖秘藏"),
        ("ExpeditionBoss", MapIconKind.Expedition, "先祖秘藏"),
        ("LegionInitiator", MapIconKind.Legion, "永恒军团"),
        ("LegionGeneric", MapIconKind.Legion, "永恒军团"),
        ("HarvestPortal", MapIconKind.Harvest, "古灵庄园"),
        // soultree.ot (Oshabi's tree before the boss emerges) uses this row; the generic planter rows stay excluded.
        ("HarvestPlantBoosterBlue", MapIconKind.Harvest, "古灵庄园"),
        ("HarvestOshabiBoss", MapIconKind.Harvest, "古灵庄园"),
        ("Essence", MapIconKind.Essence, "精华"),
        ("Breach", MapIconKind.Breach, "裂隙"),
        // Native BrequelSpawnerCover switches from ChayulaFortSpawnerInactive to ChayulaFortSpawnerActive when destroyed.
        // A Hive has several covers, and completed Hives leave these native rows visible. The label is therefore
        // one-per-live-Hive only (see ShouldAcceptHiveSpawnerLabel), not one label per native row; Inactive and the
        // other Chayula* decoration/hub rows remain unlabelled and Fortress core continues to use its own Breach row.
        ("ChayulaFortSpawnerActive", MapIconKind.Breach, "裂隙巢穴堡垒"),
        ("Abyss", MapIconKind.Abyss, "深渊"),
        ("UltimatumAltar", MapIconKind.Ultimatum, "最后通牒"),
        // IncursionPortalBase.ot (Alva's IncursionPortal1/2) uses the IncursionCraftingBench icon row.
        ("IncursionCraftingBench", MapIconKind.Incursion, "穿越"),
        ("IncursionArchitectReplace", MapIconKind.Incursion, "穿越"),
        ("IncursionArchitectUpgrade", MapIconKind.Incursion, "穿越"),
        ("Labyrinth", MapIconKind.Trial, "试炼"),
        ("DelveMineralVein", MapIconKind.Delve, "地心探索"),
        ("BetrayalSymbolCatarina", MapIconKind.Syndicate, "不朽辛迪加"),
        ("BetrayalSymbolDjinn", MapIconKind.Syndicate, "不朽辛迪加"),
        ("BetrayalSymbolCart", MapIconKind.Syndicate, "不朽辛迪加"),
        // Actual primary rows verified in game-files metadata; their decorative/reward rows stay out.
        ("MercenaryEncounter", MapIconKind.Mercenary, "佣兵"),
        ("CrucibleForge", MapIconKind.Crucible, "熔炉"),
        // Settlers' Thaumaturgic Dust hourglass reuses MinimapIcons.FaridunHourglass. It is a map resource,
        // not a Delve vein or one of the five OreType outcrops, so keep the reviewed label on the MapOre bucket.
        ("FaridunHourglass", MapIconKind.MapOre, "奇术沙漏"),
    ];

    /// <summary>Bit per kind from the chosen names; not set means every kind.</summary>
    public static uint Mask(IReadOnlyList<string>? names)
    {
        if (names is null) return uint.MaxValue;
        uint mask = 0;
        foreach (string n in names)
        {
            int i = Array.IndexOf(KindKeys, n.Trim().ToLowerInvariant());
            if (i >= 0) mask |= 1u << i;
        }
        return mask;
    }

    /// <summary>One league encounter can expose several valid anchor rows; keep a single visible representative.</summary>
    public static bool IsSingleEventMarker(MapIconKind kind) => kind switch
    {
        MapIconKind.Abyss or MapIconKind.Breach or MapIconKind.Blight or MapIconKind.Delirium
            or MapIconKind.Expedition or MapIconKind.Legion or MapIconKind.Harvest or MapIconKind.Ultimatum
            or MapIconKind.Heist or MapIconKind.Syndicate or MapIconKind.Incursion or MapIconKind.Trial
            or MapIconKind.Mercenary or MapIconKind.SyndicateLab => true,
        _ => false,
    };

    /// <summary>Returns false for later icons of the same single-event kind during one refresh pass.</summary>
    public static bool TryTakeEventSlot(ref uint seenKinds, MapIconKind kind)
    {
        if (!IsSingleEventMarker(kind)) return true;
        uint bit = 1u << (int)kind;
        if ((seenKinds & bit) != 0) return false;
        seenKinds |= bit;
        return true;
    }

    /// <summary>True after this refresh pass already accepted a live representative of a single-event kind.
    /// Dense Abyss cracks and similar anchors can have hundreds of native rows; only one needs entity lookups.</summary>
    public static bool HasTakenEventSlot(uint seenKinds, MapIconKind kind) =>
        (seenKinds & (1u << (int)kind)) != 0;

    /// <summary>Single-event kinds whose kind/label/completion decision cannot change with the native display name.
    /// Harvest is excluded because HarvestPortal may resolve to an Exit or be omitted by that context; Exit is not a
    /// single-event kind. Stable duplicates can be discarded before per-entity extra/entity lookups.</summary>
    public static bool IsStableSingleEventMarker(MapIconKind kind) =>
        kind != MapIconKind.Harvest && IsSingleEventMarker(kind);

    /// <summary>
    /// Hidden icons are shown before discovery, but once the game has revealed an icon it must not come back
    /// when it turns hidden again after completion/opening. The area reset clears the remembered ids.
    /// </summary>
    public static bool ShouldDraw(MinimapIconInfo icon, bool includeHidden, HashSet<uint> revealed)
    {
        if (string.IsNullOrEmpty(icon.IconId)) return false;
        if (!icon.IsHidden)
        {
            if (icon.EntityId != 0) revealed.Add(icon.EntityId);
            return true;
        }
        return includeHidden && !revealed.Contains(icon.EntityId);
    }

    /// <summary>
    /// Some completed events keep the game's minimap icon visible (IsHidden stays false). A claimed map shrine
    /// keeps life 1 but is no longer targetable; an idle shrine is targetable. Delve veins and Settlers map ores
    /// use the same interaction-target rule; a defeated Syndicate member is no longer alive. A Smuggler's Cache
    /// or strongbox is opened through the entity's Opened flag, also while the game still lists a hidden icon.
    /// An Essence monolith is not a monster and is never Alive: while its event is in progress it is Targetable even
    /// though IsAlive=false and Hp=0. Completion clears Targetable, so judging Essence by death hid every live
    /// monolith. Generic entrances keep the Exit kind and are unaffected; the Syndicate laboratory gate remains
    /// targetable after completion, so its retirement is tracked by SyndicateLabMemory from the completion portal.
    /// </summary>
    public static bool IsCompletedEntityIcon(MapIconKind kind, bool hasEntity, bool isAlive, bool isTargetable,
        bool isOpened = false)
    {
        if (!hasEntity) return false;
        return kind switch
        {
            MapIconKind.Shrine or MapIconKind.Delve or MapIconKind.MapOre
                or MapIconKind.Essence => !isTargetable,
            MapIconKind.Syndicate => !isAlive,
            MapIconKind.Smuggler or MapIconKind.Strongbox => isOpened,
            _ => false,
        };
    }

    /// <summary>
    /// WorldService.GetEntity returns the raw bridge snapshot. The Transitionable fields live in GetEntityExtra and
    /// are only merged into snapshots by those WorldService paths that explicitly enrich them. Completion code uses
    /// GetEntity, so it must apply the same authoritative extra metadata before asking whether a pump is finished.
    /// Missing extra data must never fabricate a completed state.
    /// </summary>
    public static WorldEntitySnapshot WithCompletionMetadata(WorldEntitySnapshot snapshot, WorldEntityExtraInfo? extra) =>
        extra is null
            ? snapshot
            : snapshot with
            {
                HasTransitionable = extra.HasTransitionable,
                TransitionableState = extra.TransitionableState,
            };

    /// <summary>The Blight pump reaches Transitionable 4 on victory or defeat and hides its icon then.</summary>
    public static bool IsCompletedBlightTransition(bool hasTransitionable, int transitionableState) =>
        hasTransitionable && transitionableState >= 4;

    /// <summary>
    /// The single completion decision shared by the map-icon layer and the target (path) layer. A revealed icon that
    /// the game hides again is finished for every kind. The per-kind entity rules only add fallbacks for icons the
    /// game leaves visible (Shrine / Delve / MapOre / Syndicate / Essence), and for terminal world
    /// state such as the Blight pump Transitionable=4 or an opened cache. Harvest anchors are complete exactly when
    /// no active extractor / SoulTree signal remains: they must then be omitted from BOTH layers (and never renamed
    /// to 区域出口). Return portals are classified as Exit before reaching this decision.
    /// </summary>
    public static bool IsFinished(in MinimapIconInfo icon, MapIconKind kind, WorldEntitySnapshot? entity,
        bool revealed, bool harvestActive = true)
    {
        if (icon.IsHidden && revealed) return true;
        if (kind == MapIconKind.Harvest && !harvestActive) return true;
        if (entity is not { } e) return false;
        // The enriched pump state becomes 4 on victory or defeat. Raw snapshots leave these properties at defaults;
        // MapHack must pass WithCompletionMetadata(entity, GetEntityExtra(...)) here.
        if (kind == MapIconKind.Blight && IsCompletedBlightTransition(e.HasTransitionable, e.TransitionableState)) return true;
        bool opened = (e.Kind & WorldEntityKind.Opened) != 0;
        if (IsCompletedEntityIcon(kind, true, e.IsAlive, e.IsTargetable, opened)) return true;
        return e.IsMonster && (!e.IsAlive || e.Hp <= 0);
    }

    private static bool IsBlightEventAnchor(string iconId) =>
        iconId.Equals("BlightCore", StringComparison.OrdinalIgnoreCase)
        || iconId.Equals("BlightBoss", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// BlightPath/BlightPathInactive dot every lane cell, and BlightSpawner/BlightPortal*/Reward*Blight are
    /// transient lane or reward pieces. They share the "Blight" substring but are not one objective per event.
    /// Only BlightCore is the map-event anchor; BlightBoss is owned by the Boss target rule instead.
    /// </summary>
    public static bool IsBlightSubIcon(string iconId) =>
        !string.IsNullOrEmpty(iconId)
        && iconId.Contains("Blight", StringComparison.OrdinalIgnoreCase)
        && !IsBlightEventAnchor(iconId);

    /// <summary>
    /// The real MinimapIcons row is HeistSumgglersCache (GGG's "Sumggler" typo, with a Heist prefix). It is the
    /// Smuggler's Cache map objective, not a Heist contract/lock icon, so it must be matched before the broad Heist
    /// rule; otherwise the opened cache is judged with the Heist completion rule and its label never clears.
    /// </summary>
    public static bool IsSmugglersCacheIcon(string iconId) =>
        iconId.Equals("HeistSumgglersCache", StringComparison.OrdinalIgnoreCase)
        || iconId.Equals("HeistSmugglersCache", StringComparison.OrdinalIgnoreCase)
        || iconId.Equals("SumgglersCache", StringComparison.OrdinalIgnoreCase)
        || iconId.Equals("SmugglersCache", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] NativePopupTitleMarkers = ["升华试炼"];
    // Native Betrayal board card widgets. Verified live 2026-12-26: 16 visible BetrayalTraitorInfo controls
    // (350–442 UI units square) exist while the page is open; a normal-state full tree contains none.
    // BetrayalTraitorsWindow has no GamePanel flag (ActivePanels was only Hud,Minimap), and its root container
    // is 4814x3104 at depth3, so both IsPanelOpen and the generic big-window bounds miss it.
    private static readonly string[] NativePopupControlIdMarkers = ["BetrayalTraitorInfo"];

    /// <summary>
    /// Pure marker predicate for the bounded native-UI probe: the Betrayal investigation board's traitor card id or
    /// the existing Labyrinth trial title. Exact id match (not the legend button or loose contains); the probe itself
    /// additionally requires the control to be visible and reachable in the UI tree.
    /// </summary>
    public static bool IsKnownNativeBlockingMarker(string? id, string? text)
    {
        if (!string.IsNullOrEmpty(id))
            for (int i = 0; i < NativePopupControlIdMarkers.Length; i++)
                if (string.Equals(id, NativePopupControlIdMarkers[i], StringComparison.Ordinal)) return true;
        if (!string.IsNullOrEmpty(text))
            for (int i = 0; i < NativePopupTitleMarkers.Length; i++)
                if (text.Contains(NativePopupTitleMarkers[i], StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// LocalExile creates the Harvest portal as a plain AreaTransition (generic Entrance icon). Only a generic exit
    /// with this native display name is the Sacred Grove portal; ordinary entrances keep Exit/区域入口.
    /// </summary>
    public static bool IsHarvestGroveDisplayName(string? name) =>
        !string.IsNullOrEmpty(name)
        && (name.Contains("古灵庄园", StringComparison.Ordinal)
            || name.Contains("Sacred Grove", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// HarvestPortal is shared by the map-side grove entrance and the grove-side return portal. Only the former
    /// has the grove display name; the return side is an ordinary exit and must not claim the Harvest event slot.
    /// </summary>
    public static bool IsReturnHarvestPortal(string iconId, string? nativeDisplayName) =>
        iconId.Equals("HarvestPortal", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(nativeDisplayName)
        && !IsHarvestGroveDisplayName(nativeDisplayName);

    /// <summary>
    /// Visible Harvest extractors are the native in-progress signal for a grove; they call HideMinimapIcon when
    /// their crop is done or withered. The SoulTree/Oshabi boss anchors cover the Grove boss area. The portal,
    /// horticrafting station, tanks and poles stay visible after completion and must not keep the event label alive.
    /// </summary>
    public static bool IsHarvestActivityIcon(string? iconId, bool isHidden)
    {
        if (isHidden || string.IsNullOrEmpty(iconId)) return false;
        return iconId.StartsWith("HarvestCollector", StringComparison.OrdinalIgnoreCase)
            || iconId.Equals("HarvestPlantBoosterBlue", StringComparison.OrdinalIgnoreCase)
            || iconId.Equals("HarvestOshabiBoss", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One Harvest-anchor decision for both the glyph/label layer and the target/path layer. Returns the effective
    /// kind, or null when the anchor must be omitted. A return portal stays an ordinary Exit. A forward portal
    /// (HarvestPortal, PlantBooster or a generic Exit carrying the grove name) is Harvest only while activity is
    /// visible and is omitted when finished — never demoted/relabelled to Exit or 区域出口.
    /// </summary>
    public static MapIconKind? ResolveHarvestAnchor(string iconId, MapIconKind kind, string? nativeDisplayName,
        bool harvestActivity)
    {
        if (kind == MapIconKind.Harvest)
        {
            if (IsReturnHarvestPortal(iconId, nativeDisplayName)) return MapIconKind.Exit;
            return harvestActivity ? MapIconKind.Harvest : null;
        }
        if (kind == MapIconKind.Exit && IsHarvestGroveDisplayName(nativeDisplayName))
            return harvestActivity ? MapIconKind.Harvest : null;
        return kind;
    }

    /// <summary>
    /// LabyrinthTrialPortal.ot (the map-side Ascendancy Trial gate) uses MinimapIcons row 28, EntrancePortal.
    /// Only that named gate gets the trial label; ordinary EntrancePortal/area exits stay Exit/区域出口.
    /// </summary>
    public static bool IsAscendancyTrialPortal(string iconId, string? nativeDisplayName) =>
        iconId.Equals("EntrancePortal", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(nativeDisplayName)
        && (nativeDisplayName.Contains("升华试炼", StringComparison.Ordinal)
            || nativeDisplayName.Contains("Trial of Ascendancy", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// LocalExile names the map-side Research gate "Syndicate Laboratory"/"辛迪加实验室" but gives it the generic
    /// Entrance icon and plain AreaTransition metadata. Only that native name is promoted to the laboratory kind;
    /// other Entrance icons stay generic 区域入口 and keep their old Exit completion behaviour.
    /// </summary>
    public static bool IsSyndicateLabEntrance(string iconId, string? nativeDisplayName) =>
        iconId.Equals("Entrance", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(nativeDisplayName)
        && (nativeDisplayName.Contains("辛迪加实验室", StringComparison.Ordinal)
            || nativeDisplayName.Contains("Syndicate Laboratory", StringComparison.OrdinalIgnoreCase));

    /// <summary>Applies native-name context without widening any other icon kind.</summary>
    public static MapIconKind ResolveContextKind(string iconId, MapIconKind kind, string? nativeDisplayName) =>
        kind == MapIconKind.Exit && IsSyndicateLabEntrance(iconId, nativeDisplayName)
            ? MapIconKind.SyndicateLab : kind;

    /// <summary>Applies the display-name context to the reviewed icon label.</summary>
    public static string LabelForIcon(string iconId, MapIconKind kind, string label, string? nativeDisplayName)
    {
        if (IsSyndicateLabEntrance(iconId, nativeDisplayName)) return "辛迪加实验室";
        if (kind == MapIconKind.Exit && IsAscendancyTrialPortal(iconId, nativeDisplayName)) return "升华试炼";
        return label;
    }

    /// <summary>The trial-area completion portal is a visible plain AreaTransition EntrancePortal, unlike the
    /// entry gate whose metadata is LabyrinthTrialPortal. Requires both the visible icon and raw entity metadata.</summary>
    public static bool IsTrialReturnCompletionPortal(in MinimapIconInfo icon, string? metadataPath) =>
        !icon.IsHidden && icon.EntityId != 0
        && icon.IconId.Equals("EntrancePortal", StringComparison.OrdinalIgnoreCase)
        && string.Equals(metadataPath, "Metadata/MiscellaneousObjects/AreaTransition", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Research return portal is a plain AreaTransition in the world but uses the dynamic object id range.
    /// Gateway evidence 2026-12-28 22:27:45: entry gate 0x2001 stayed a low-id map transition; only completed
    /// Research created 0x4001451 -> (1518,2601). Low-id exits and ordinary objects are never matched.
    /// </summary>
    public static bool IsSyndicateLabReturnPortal(WorldEntitySnapshot? entity) =>
        entity is { } e && e.EntityId >= 0x0400_0000u
        && string.Equals(e.MetadataPath, "Metadata/MiscellaneousObjects/AreaTransition", StringComparison.OrdinalIgnoreCase);

    public const string VaalVesselMetadata = "Metadata/Chests/SideArea/SideAreaChest";

    /// <summary>Actual WorldAreas.IsVaalArea rows are 1_SideArea*/MapSideArea* (including the three named map layouts).
    /// This structural check only decides whether a pending named entrance may be resolved inside the entered area.</summary>
    public static bool IsVaalSideAreaId(string? areaId)
    {
        if (string.IsNullOrEmpty(areaId)) return false;
        if (areaId.StartsWith("MapSideArea", StringComparison.OrdinalIgnoreCase)) return true;
        int digits = 0;
        while (digits < areaId.Length && char.IsAsciiDigit(areaId[digits])) digits++;
        return digits > 0 && areaId.AsSpan(digits).StartsWith("_SideArea", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The existing VaalSideArea icon row, not every generic Exit, is eligible for corrupted-area retirement.
    /// Ordinary EntrancePortal/AreaTransition/Stairs exits never pass this predicate.</summary>
    public static bool IsVaalSideAreaEntrance(string? iconId) =>
        string.Equals(iconId, "VaalSideArea", StringComparison.OrdinalIgnoreCase);

    /// <summary>Only the native reward chest for the corrupted area, once its Opened state is set, completes the
    /// pending parent entrance. The world already contains this sealed Vessel on entry, so existence alone is not completion.</summary>
    public static bool IsOpenedVaalVessel(WorldEntitySnapshot? entity) =>
        entity is { } e && (e.Kind & WorldEntityKind.Opened) != 0
        && string.Equals(e.MetadataPath, VaalVesselMetadata, StringComparison.OrdinalIgnoreCase);

    /// <summary>Coalesces bursty UI-packet invalidations into a bounded full-tree scan cadence. While a known
    /// native popup is already being revalidated by the cheap marker probe, it must not make every render schedule
    /// another full-tree walk; the slow fallback still covers missing events and shutdown of the popup.</summary>
    public static bool ShouldScanNativeUiTree(bool invalidated, bool knownPopupActive, bool fallbackDue,
        long sinceLastScanMs, long minEventIntervalMs) =>
        fallbackDue || (!knownPopupActive && invalidated && sinceLastScanMs >= minEventIntervalMs);

    public const string HiveSpawnerLabelIconId = "ChayulaFortSpawnerActive";
    public const byte EstablishedHiveRulesetId = 0xA5;

    /// <summary>The native active BrequelSpawnerCover row is label-only: it must not enter the trace-target layer or
    /// consume the shared Breach single-event slot. Several covers can carry this row, so the caller also applies the
    /// dedicated one-label-per-live-Hive gate below (other Breach markers keep their original behavior).</summary>
    public static bool IsLabelOnlyHiveSpawnerMarker(string? iconId) =>
        string.Equals(iconId, HiveSpawnerLabelIconId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Native Rulesets#165 EstablishedBrequelEncounterRules: 0 idle, 1 defense, 2 Hive success transition /
    /// Fortress escape, 3 succeeded, 4 silent end, 5 failed. For the regular Hive's spawner-cover labels only idle (the
    /// player can break covers while preparing) and active defense are live. State 2 is already Hive success, and
    /// terminal rows retain their native purple markers after completion, so MapHack must stop drawing its labels.</summary>
    public static bool IsHiveSpawnerLabelAvailable(int rulesetState) => rulesetState <= 1;

    /// <summary>At most one visible spawner-cover label per refresh while the Hive is live. The caller sets its
    /// alreadyAccepted flag only after the chosen icon is actually added to its drawn list.</summary>
    public static bool ShouldAcceptHiveSpawnerLabel(int rulesetState, bool alreadyAccepted) =>
        !alreadyAccepted && IsHiveSpawnerLabelAvailable(rulesetState);

    /// <summary>Reads the state from the S→C ruleset #165 sub-opcode 0 (binary-verified reader): state u32 LE, arena X i32,
    /// arena Y i32, isSkyFortress u8. SDK observer payloads may expose only the 13-byte value, the 14-byte sub-opcode
    /// body, or the framed row (id A5, header 0E 00, then the 13-byte value). A raw S→C copy may also prepend the
    /// little-endian opcode C9 02. Other #165 sub-opcodes (wave/health/overlay) are deliberately ignored.</summary>
    public static bool TryReadEstablishedHiveState(ReadOnlySpan<byte> payload, out int state)
    {
        state = -1;
        ReadOnlySpan<byte> value = payload;
        if (value.Length == 18 && value[0] == 0xC9 && value[1] == 0x02) value = value.Slice(2);
        if (value.Length == 16 && value[0] == EstablishedHiveRulesetId && value[1] == 0x0E && value[2] == 0x00)
            value = value.Slice(3);
        else if (value.Length == 14)
        {
            if (value[0] != 0) return false;
            value = value.Slice(1);
        }
        if (value.Length != 13 || value[12] > 1) return false;
        uint raw = BinaryPrimitives.ReadUInt32LittleEndian(value);
        if (raw > 5) return false;
        state = (int)raw;
        return true;
    }

    public static bool TryClassify(string iconId, out MapIconKind kind, out string label)
    {
        // "Some monster is here" markers are shared by many mechanics (BlightMonster is also baked into every
        // Breach Hive Hiveborn) and are not league objectives. Drawing them as Blight used to cover a Hive with
        // "菌潮" labels; targets already skip any icon id containing "Monster" for the same reason.
        if (iconId.Contains("Monster", StringComparison.OrdinalIgnoreCase))
        {
            kind = default;
            label = string.Empty;
            return false;
        }
        // Reward chests and retired pieces belong to an event but never identify a live objective.
        if (iconId.StartsWith("Reward", StringComparison.OrdinalIgnoreCase)
            || iconId.EndsWith("Inactive", StringComparison.OrdinalIgnoreCase)
            || iconId.Equals("RitualRuneFinished", StringComparison.OrdinalIgnoreCase))
        {
            kind = default;
            label = string.Empty;
            return false;
        }
        // The map-icon layer must not repeat the label for every Blight lane/reward marker. BlightBoss remains
        // a Boss target (handled by TryClassifyMinimapIcon) rather than a second "菌潮" map icon.
        if (IsBlightSubIcon(iconId) || iconId.Equals("BlightBoss", StringComparison.OrdinalIgnoreCase))
        {
            kind = default;
            label = string.Empty;
            return false;
        }
        if (IsSmugglersCacheIcon(iconId))
        {
            kind = MapIconKind.Smuggler;
            label = "走私者秘藏";
            return true;
        }
        foreach (var (id, exactKind, exactLabel) in ExactRules)
        {
            if (iconId.Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                kind = exactKind;
                label = exactLabel;
                return true;
            }
        }
        // Anything left in these league families after the exact anchors above is a sub/retired state. This
        // guard matters for rows such as LabyrinthLever, which would otherwise fall through to the generic Lever rule.
        if (iconId.StartsWith("Abyss", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Affliction", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Delirium", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Ritual", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Expedition", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Legion", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Harvest", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Ultimatum", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Incursion", StringComparison.OrdinalIgnoreCase)
            || iconId.StartsWith("Labyrinth", StringComparison.OrdinalIgnoreCase))
        {
            kind = default;
            label = string.Empty;
            return false;
        }
        foreach (var (key, k, l) in Rules)
        {
            if (iconId.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                kind = k;
                label = l;
                return true;
            }
        }
        kind = default;
        label = string.Empty;
        return false;
    }

    /// <summary>Adds the icon unless one of the same kind sits within 3 cells (the game's icon and the chest itself).</summary>
    public static void AddDeduped(List<MapIcon> list, in MapIcon icon)
    {
        foreach (MapIcon o in list)
        {
            if (icon.EntityId != 0 && o.EntityId == icon.EntityId) return;
            if (o.Kind == icon.Kind && MathF.Abs(o.Gx - icon.Gx) <= 3f && MathF.Abs(o.Gy - icon.Gy) <= 3f) return;
        }
        list.Add(icon);
    }

    public static void Draw(IOverlayDraw ui, in MapHackDraw.FrameProjector proj, ReadOnlySpan<MapIcon> icons, float scale,
        bool labels, ReadOnlySpan<MapTarget> targets)
    {
        float w = proj.ScreenW, h = proj.ScreenH;
        bool large = proj.LargeMapMode;
        int drawn = 0;
        for (int i = 0; i < icons.Length && drawn < MaxIconsPerFrame; i++)
        {
            ref readonly MapIcon icon = ref icons[i];
            if (!proj.TryProject(icon.Gx, icon.Gy, icon.Wx, icon.Wy, icon.Wz, out float sx, out float sy)) continue;
            if (sx < -16f || sx > w + 16f || sy < -16f || sy > h + 16f) continue;
            // RefreshTargets and RefreshIcons read the same native minimap icon. When that marker is also a drawn
            // target, let the target layer own the icon and tag instead of drawing two overlapping sets.
            if (TryFindOverlappingDrawnTarget(in proj, targets, sx, sy)) continue;
            drawn++;

            var (glyph, baseCol) = Style[(int)icon.Kind];
            uint col = MapHackDraw.Fade(baseCol, _opacity);
            float r = (glyph.Length > 1 ? 9f : 7.5f) * scale;
            ui.DrawCircle(sx, sy, r + 1.6f, ColOutline, filled: true, segments: 14);
            ui.DrawCircle(sx, sy, r, col, filled: true, segments: 14);
            ui.DrawText(sx - glyph.Length * 3.2f * scale, sy - 6.5f * scale, ColText, glyph, 0.9f * scale);

            // Names only on the large map: in the world view the glyphs alone keep the screen readable.
            if (labels && large && icon.Label.Length > 0)
            {
                float lx = sx + r + 4f, ly = sy - 10f;
                OverlayVec2 measured = ui.CalcTextSize(icon.Label);
                float lw = measured.X + 8f;
                float lh = measured.Y + 6f;
                ui.DrawRect(lx, ly, lx + lw, ly + lh, ColBadgeBg, filled: true, rounding: 3f);
                ui.DrawText(lx + 4f, ly + 3f, col, icon.Label);
            }
        }
    }

    private static bool TryFindOverlappingDrawnTarget(
        in MapHackDraw.FrameProjector proj,
        ReadOnlySpan<MapTarget> targets,
        float iconX,
        float iconY)
    {
        for (int i = 0; i < targets.Length; i++)
        {
            MapTarget target = targets[i];
            if (!proj.TryProjectDirection(target.Gx, target.Gy, target.Wx, target.Wy, target.Wz,
                out float sx, out float sy, out bool onScreen) || !onScreen) continue;
            float dx = sx - iconX;
            float dy = sy - iconY;
            if (dx * dx + dy * dy <= 1f) return true;
        }
        return false;
    }
}
