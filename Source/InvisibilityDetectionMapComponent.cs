using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using RimWorld;
using Verse;

namespace ArchotechEye_InvisibilityDetection;

public sealed class InvisibilityDetectionMapComponent : MapComponent
{
    private const int RefreshIntervalTicks = 60;
    private const int MessageCooldownTicks = 1200;
    private static readonly ConditionalWeakTable<Map, InvisibilityDetectionMapComponent> Components =
        new ConditionalWeakTable<Map, InvisibilityDetectionMapComponent>();

    // Published collections are never modified, so parallel rendering can safely read them.
    private sealed class DetectionSnapshot
    {
        public readonly Dictionary<Pawn, HashSet<Pawn>> ByWatcher = new Dictionary<Pawn, HashSet<Pawn>>();
        public readonly HashSet<Pawn> ForPlayer = new HashSet<Pawn>();
        public readonly HashSet<Pawn> AlphaStalkingForPlayer = new HashSet<Pawn>();
        public readonly HashSet<Pawn> PlayerWatchers = new HashSet<Pawn>();
    }

    private DetectionSnapshot snapshot = new DetectionSnapshot();
    private readonly List<Pawn> invisibleTargets = new List<Pawn>();
    private readonly HashSet<Pawn> alphaStalkingTargets = new HashSet<Pawn>();
    private readonly List<Pawn> watchers = new List<Pawn>();
    private readonly HashSet<Pawn> changedTargets = new HashSet<Pawn>();
    private readonly HashSet<Pawn> originallyHiddenTargets = new HashSet<Pawn>();
    private readonly Dictionary<int, int> lastMessageTicks = new Dictionary<int, int>();
    private readonly List<int> expiredMessages = new List<int>();
    private int lastRefreshTick = -1;

    internal int LastRefreshTick => lastRefreshTick;

    public InvisibilityDetectionMapComponent(Map map) : base(map)
    {
        if (map != null)
        {
            Components.Remove(map);
            Components.Add(map, this);
        }
    }

    internal static InvisibilityDetectionMapComponent For(Map map) =>
        map != null && Components.TryGetValue(map, out InvisibilityDetectionMapComponent component) ? component : null;

    public override void FinalizeInit()
    {
        if (map?.mapPawns != null && Find.TickManager != null)
            RefreshDetectionCache(Find.TickManager.TicksGame, notify: false);
    }

    public override void MapComponentTick()
    {
        if (Find.TickManager == null)
        {
            return;
        }

        int ticksGame = Find.TickManager.TicksGame;
        PruneInactiveWatchers();
        if (lastRefreshTick < 0 || ticksGame - lastRefreshTick >= RefreshIntervalTicks)
        {
            RefreshDetectionCache(ticksGame);
        }
    }

    public bool HasDetectedTargets(Pawn observer)
    {
        return observer != null && Volatile.Read(ref snapshot).ByWatcher.ContainsKey(observer);
    }

    public bool IsDetectedBy(Pawn observer, Pawn target)
    {
        DetectionSnapshot current = Volatile.Read(ref snapshot);
        return observer != null && target != null &&
            current.ByWatcher.TryGetValue(observer, out HashSet<Pawn> targets) && targets.Contains(target);
    }

    public bool IsDetectedForPlayer(Pawn target)
    {
        return target != null && Volatile.Read(ref snapshot).ForPlayer.Contains(target);
    }

    internal bool IsAlphaStalkingDetectedForPlayer(Pawn target)
    {
        return target != null && Volatile.Read(ref snapshot).AlphaStalkingForPlayer.Contains(target);
    }

    public override void MapRemoved()
    {
        Volatile.Write(ref snapshot, new DetectionSnapshot());
        if (For(map) == this) Components.Remove(map);
        invisibleTargets.Clear();
        alphaStalkingTargets.Clear();
        watchers.Clear();
        changedTargets.Clear();
        originallyHiddenTargets.Clear();
        lastMessageTicks.Clear();
        expiredMessages.Clear();
    }

    internal void PruneInactiveWatchers(bool checkEyes = false)
    {
        DetectionSnapshot previous = Volatile.Read(ref snapshot);
        foreach (Pawn watcher in previous.ByWatcher.Keys)
        {
            if (!ArchotechEyeVisibilityUtility.IsActiveWatcher(watcher) || watcher.Map != map ||
                (checkEyes && !ArchotechEyeVisibilityUtility.HasArchotechEye(watcher)) ||
                previous.PlayerWatchers.Contains(watcher) != ArchotechEyeVisibilityUtility.CanRevealForPlayer(watcher))
            {
                PublishRetained(previous, removedAlpha: null, checkEyes);
                break;
            }
        }
    }

    internal void ForgetAlphaStalking(Pawn target)
    {
        DetectionSnapshot previous = Volatile.Read(ref snapshot);
        if (previous.AlphaStalkingForPlayer.Contains(target))
            PublishRetained(previous, target, checkEyes: false);
    }

    private void PublishRetained(DetectionSnapshot previous, Pawn removedAlpha, bool checkEyes)
    {
        DetectionSnapshot next = new DetectionSnapshot();
        bool keepNative = removedAlpha != null && ArchotechEyeVisibilityUtility.IsVanillaInvisible(removedAlpha);
        bool keepHidden = removedAlpha != null && ArchotechEyeVisibilityUtility.IsOriginallyHiddenFromPlayer(removedAlpha);
        foreach (KeyValuePair<Pawn, HashSet<Pawn>> entry in previous.ByWatcher)
        {
            Pawn watcher = entry.Key;
            if (!ArchotechEyeVisibilityUtility.IsActiveWatcher(watcher) || watcher.Map != map ||
                (checkEyes && !ArchotechEyeVisibilityUtility.HasArchotechEye(watcher))) continue;
            bool reveal = ArchotechEyeVisibilityUtility.CanRevealForPlayer(watcher);
            HashSet<Pawn> retained = new HashSet<Pawn>();
            foreach (Pawn target in entry.Value)
            {
                if (target?.health == null || !target.Spawned || target.Map != map || target.Dead ||
                    (target == removedAlpha && !keepNative)) continue;
                retained.Add(target);
                if (reveal && previous.ForPlayer.Contains(target) && (target != removedAlpha || keepHidden))
                {
                    next.ForPlayer.Add(target);
                    if (target != removedAlpha && previous.AlphaStalkingForPlayer.Contains(target))
                        next.AlphaStalkingForPlayer.Add(target);
                }
            }
            if (retained.Count > 0)
            {
                next.ByWatcher.Add(watcher, retained);
                if (reveal) next.PlayerWatchers.Add(watcher);
            }
        }
        Volatile.Write(ref snapshot, next);
        NotifyChangedTargets(previous, next);
    }

    private void RefreshDetectionCache(int ticksGame, bool notify = true)
    {
        DetectionSnapshot previous = Volatile.Read(ref snapshot);
        invisibleTargets.Clear();
        alphaStalkingTargets.Clear();
        watchers.Clear();
        originallyHiddenTargets.Clear();
        expiredMessages.Clear();
        foreach (KeyValuePair<int, int> message in lastMessageTicks)
            if (ticksGame < message.Value || ticksGame - message.Value >= MessageCooldownTicks) expiredMessages.Add(message.Key);
        foreach (int id in expiredMessages) lastMessageTicks.Remove(id);

        IReadOnlyList<Pawn> spawnedPawns = map?.mapPawns?.AllPawnsSpawned;
        if (spawnedPawns != null)
        {
            for (int i = 0; i < spawnedPawns.Count; i++)
            {
                Pawn pawn = spawnedPawns[i];
                if (pawn?.Spawned == true && ArchotechEyeVisibilityUtility.HasArchotechEye(pawn) &&
                    ArchotechEyeVisibilityUtility.IsActiveWatcher(pawn))
                {
                    watchers.Add(pawn);
                }
            }

            // There is no reason to scan every hediff for invisibility if no observer can detect it.
            if (watchers.Count > 0)
            {
                for (int i = 0; i < spawnedPawns.Count; i++)
                {
                    Pawn pawn = spawnedPawns[i];
                    if (pawn?.Spawned != true || pawn.Dead)
                    {
                        continue;
                    }
                    bool alphaStalking = AlphaAnimalsCompatibility.Enabled && AlphaAnimalsCompatibility.HasStalkingHediff(pawn);
                    if (alphaStalking)
                    {
                        alphaStalkingTargets.Add(pawn);
                    }
                    if (ArchotechEyeVisibilityUtility.IsVanillaInvisible(pawn) || alphaStalking)
                    {
                        invisibleTargets.Add(pawn);
                        if (ArchotechEyeVisibilityUtility.IsOriginallyHiddenFromPlayer(pawn)) originallyHiddenTargets.Add(pawn);
                    }
                }
            }
        }

        if (invisibleTargets.Count == 0 && previous.ByWatcher.Count == 0)
        {
            lastRefreshTick = ticksGame;
            return;
        }

        DetectionSnapshot next = new DetectionSnapshot();
        for (int i = 0; i < watchers.Count; i++)
        {
            Pawn watcher = watchers[i];
            bool revealForPlayer = ArchotechEyeVisibilityUtility.CanRevealForPlayer(watcher);
            HashSet<Pawn> targets = null;
            for (int j = 0; j < invisibleTargets.Count; j++)
            {
                Pawn target = invisibleTargets[j];
                if (!CanWatcherDetectTarget(watcher, target))
                {
                    continue;
                }

                if (targets == null)
                {
                    targets = new HashSet<Pawn>();
                }

                targets.Add(target);
                if (revealForPlayer && (originallyHiddenTargets.Contains(target) || alphaStalkingTargets.Contains(target)))
                {
                    next.ForPlayer.Add(target);
                    if (alphaStalkingTargets.Contains(target))
                    {
                        next.AlphaStalkingForPlayer.Add(target);
                    }
                }
            }

            if (targets != null)
            {
                next.ByWatcher.Add(watcher, targets);
                if (revealForPlayer) next.PlayerWatchers.Add(watcher);
            }
        }

        Volatile.Write(ref snapshot, next);
        lastRefreshTick = ticksGame;
        if (notify) NotifyChangedTargets(previous, next);
    }

    private bool CanWatcherDetectTarget(Pawn watcher, Pawn target)
    {
        return watcher != target && watcher.Map == map && target.Map == map &&
            watcher.Position.DistanceTo(target.Position) <= ArchotechEyeVisibilityUtility.DetectionRadius &&
            GenSight.LineOfSight(watcher.Position, target.Position, map, skipFirstCell: true);
    }

    private void NotifyChangedTargets(DetectionSnapshot previous, DetectionSnapshot current)
    {
        changedTargets.Clear();
        changedTargets.UnionWith(previous.ForPlayer);
        changedTargets.SymmetricExceptWith(current.ForPlayer);
        foreach (Pawn target in previous.AlphaStalkingForPlayer)
        {
            if (!current.AlphaStalkingForPlayer.Contains(target))
            {
                changedTargets.Add(target);
            }
        }
        foreach (Pawn target in current.AlphaStalkingForPlayer)
        {
            if (!previous.AlphaStalkingForPlayer.Contains(target))
            {
                changedTargets.Add(target);
            }
        }

        Pawn newlyDetectedRevenant = null;
        foreach (Pawn target in changedTargets)
        {
            if (target?.Spawned != true || target.Map != map)
            {
                continue;
            }

            target.Drawer?.renderer?.SetAllGraphicsDirty();
            if (newlyDetectedRevenant == null && current.ForPlayer.Contains(target) && !previous.ForPlayer.Contains(target) &&
                ArchotechEyeVisibilityUtility.IsRevenant(target) &&
                TryRecordRevenantMessage(target.thingIDNumber, Find.TickManager?.TicksGame ?? 0))
            {
                newlyDetectedRevenant = target;
            }
        }

        // Vanilla attackTargetsCache indexes hostility, not visibility; no re-registration is needed.
        if (newlyDetectedRevenant != null)
        {
            Messages.Message("ArchotechEyeInvisibilityDetection_RevenantRevealed".Translate(),
                newlyDetectedRevenant, MessageTypeDefOf.CautionInput, historical: false);
        }
    }

    internal bool TryRecordRevenantMessage(int pawnId, int tick)
    {
        if (lastMessageTicks.TryGetValue(pawnId, out int previous) && tick >= previous && tick - previous < MessageCooldownTicks)
            return false;
        lastMessageTicks[pawnId] = tick;
        return true;
    }
}
