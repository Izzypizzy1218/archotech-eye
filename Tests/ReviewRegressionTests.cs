using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using ArchotechEye_InvisibilityDetection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

internal static partial class Program
{
    private static Pawn menuProbeTarget;
    private static Pawn menuProbeObserver;
    private static bool menuProbeInvisible;
    private static bool menuProbeThrow;

    private static void TestReviewRegressions()
    {
        TestWhiteMigration();
        Map map = CompatibilityMap();
        InvisibilityDetectionMapComponent cache = InvisibilityDetectionMapComponent.For(map);
        Pawn watcher = ReviewWatcher(1000, new IntVec3(5, 0, 5));
        Pawn target = HealthyPawn(1001, new IntVec3(20, 0, 5));
        target.health.hediffSet.hediffs.Add(InvisibilityHediff(target, -99999));
        Pawn other = HealthyPawn(1002, new IntVec3(6, 0, 5));
        List<Pawn> spawned = new List<Pawn> { watcher, target, other };
        AccessTools.Field(typeof(MapPawns), "pawnsSpawned").SetValue(map.mapPawns, spawned);
        Pawn_DrawTracker drawer = (Pawn_DrawTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_DrawTracker));
        drawer.renderer = (PawnRenderer)RuntimeHelpers.GetUninitializedObject(typeof(PawnRenderer));
        AccessTools.Field(typeof(PawnRenderer), "pawn").SetValue(drawer.renderer, target);
        AccessTools.Field(typeof(Pawn), "drawer").SetValue(target, drawer);
        graphicsTarget = target;
        Harmony probe = new Harmony("archotecheye.tests.review-regressions");
        MethodInfo dirty = AccessTools.Method(typeof(PawnRenderer), nameof(PawnRenderer.SetAllGraphicsDirty));
        probe.Patch(dirty, prefix: new HarmonyMethod(typeof(Program), nameof(TrackGraphicsDirty)));
        try
        {
            RefreshAlphaCache(cache, 10000);
            Check(cache.IsDetectedForPlayer(target), "Review fixture has a naturally hidden target and a valid eye observer");
            Check(ReferenceEquals(cache, InvisibilityDetectionMapComponent.For(map)), "Map cache lookup uses the registered component");
            map.components.Clear();
            Check(ArchotechEyeVisibilityUtility.IsDetectedForPlayer(target), "Hot-path lookup does not scan the map component list");
            map.components.Add(cache);

            PawnDrawParms parms = new PawnDrawParms { tint = Color.white };
            DetectedPawnRenderingPatch.ApplySilhouette(target, ref parms);
            Check(SameColor(parms.tint, Color.white) && parms.flags == 0, "A stale native reveal never fades a now-visible draw");
            parms.flags = PawnRenderFlags.Invisible;
            DetectedPawnRenderingPatch.ApplySilhouette(target, ref parms);
            Check(Near(parms.tint.a, 0.3f), "An invisible native draw still receives the cached silhouette");
            HediffSet savedHediffs = target.health.hediffSet;
            EdificeGrid savedGrid = map.edificeGrid;
            try
            {
                target.health.hediffSet = null;
                map.edificeGrid = null;
                parms = new PawnDrawParms { tint = Color.white, flags = PawnRenderFlags.Invisible };
                DetectedPawnRenderingPatch.ApplySilhouette(target, ref parms);
                Check(Near(parms.tint.a, 0.3f), "Rendering needs neither the hediff collection nor the line-of-sight grid");
            }
            finally
            {
                target.health.hediffSet = savedHediffs;
                map.edificeGrid = savedGrid;
            }
            InvisibilityDiagnosticReport diagnostics = InvisibilityDiagnostics.Inspect(target);
            Check(diagnostics.PatchOwners.Any(owner => owner.StartsWith("PawnRenderer.GetDrawParms:")), "Diagnostics report rendering patch owners as well as invisibility predicates");

            TestFloatMenuScopes(watcher, other, target, probe);
            TestCombatDecisionScopes(watcher, other, target, probe);
            TestCombatToilScopes(watcher, other, target);
            using (VisibilityContext.Enter(other))
            {
                cache.MapRemoved();
                Check(target.IsHiddenFromPlayer(), "A non-detecting combat context cannot reveal a target to the player");
                Check(VisibilityContext.CurrentSearcher == other, "Player visibility restores the combat caller's observer");
            }
            cache = new InvisibilityDetectionMapComponent(map);
            map.components.Clear();
            map.components.Add(cache);
            RefreshAlphaCache(cache, 11000);

            watcher.jobs = (Pawn_JobTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_JobTracker));
            watcher.jobs.curJob = new Job();
            watcher.jobs.curDriver = new ReviewSleepDriver { asleep = true };
            Check(!ArchotechEyeVisibilityUtility.IsActiveWatcher(watcher), "Sleeping eye observers are not active");
            int refresh = cache.LastRefreshTick;
            RefreshAlphaCache(cache, 11001);
            Check(!cache.IsDetectedForPlayer(target) && cache.LastRefreshTick == refresh, "Sleeping invalidates an existing reveal without a LoS refresh");
            watcher.jobs.curDriver.asleep = false;
            RefreshAlphaCache(cache, 11060);
            Check(cache.IsDetectedForPlayer(target), "An awake observer reacquires on the ordinary 60-tick schedule");

            AccessTools.Field(typeof(Pawn_HealthTracker), "healthState").SetValue(watcher.health, PawnHealthState.Down);
            Check(!ArchotechEyeVisibilityUtility.IsDetectedBy(watcher, target), "A downed observer immediately loses its targeting override");
            RefreshAlphaCache(cache, 11061);
            Check(!cache.IsDetectedForPlayer(target), "A downed observer cannot maintain a player silhouette");
            AccessTools.Field(typeof(Pawn_HealthTracker), "healthState").SetValue(watcher.health, PawnHealthState.Mobile);
            RefreshAlphaCache(cache, 11120);
            Check(cache.IsDetectedForPlayer(target), "A recovered observer can reacquire the target");

            AccessTools.Field(typeof(Thing), "mapIndexOrState").SetValue(watcher, (sbyte)-1);
            RefreshAlphaCache(cache, 11121);
            Check(!cache.IsDetectedForPlayer(target), "A departed observer cannot leave a 60-tick player reveal behind");
            AccessTools.Field(typeof(Thing), "mapIndexOrState").SetValue(watcher, (sbyte)0);
            RefreshAlphaCache(cache, 11180);

            Hediff eye = watcher.health.hediffSet.hediffs[0];
            watcher.health.hediffSet.hediffs.Remove(eye);
            ArchotechEyeVisibilityUtility.NotifyHediffRemoved(watcher, eye);
            Check(!cache.IsDetectedForPlayer(target), "Eye-removal invalidation drops the existing reveal without doing LoS work");
            watcher.health.hediffSet.hediffs.Add(eye);
            RefreshAlphaCache(cache, 11240);

            AccessTools.Field(typeof(Thing), "factionInt").SetValue(target, Faction.OfPlayer);
            RefreshAlphaCache(cache, 11300);
            Check(cache.IsDetectedBy(watcher, target) && !cache.IsDetectedForPlayer(target), "Already-visible allied invisibility is not recolored");
            AccessTools.Field(typeof(Thing), "factionInt").SetValue(target, null);
            HediffComp_Invisibility comp = ((HediffWithComps)target.health.hediffSet.hediffs[0]).TryGetComp<HediffComp_Invisibility>();
            ((HediffCompProperties_Invisibility)comp.props).visibleToPlayer = true;
            RefreshAlphaCache(cache, 11360);
            Check(!cache.IsDetectedForPlayer(target), "A mod's visible-to-player invisibility stays visually unchanged");
            ((HediffCompProperties_Invisibility)comp.props).visibleToPlayer = false;

            Pawn_MutantTracker mutant = (Pawn_MutantTracker)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_MutantTracker));
            AccessTools.Field(typeof(Pawn_MutantTracker), "def").SetValue(mutant,
                new MutantDef { defName = "UnrelatedControlledMutant", consideredSubhuman = true, canBeDrafted = true });
            watcher.mutant = mutant;
            Check(!watcher.IsColonistPlayerControlled && ArchotechEyeVisibilityUtility.CanRevealForPlayer(watcher), "Player-controlled mutants contribute without a hardcoded ghoul race");
            RefreshAlphaCache(cache, 11420);
            Check(cache.IsDetectedForPlayer(target), "A controlled mutant's eye contributes its own silhouette detection");
            watcher.mutant = null;

            TestAlphaRemoval(cache, target);
            Check(cache.TryRecordRevenantMessage(9000, 20000), "A newly detected revenant may notify once");
            Check(!cache.TryRecordRevenantMessage(9000, 20060), "Reacquiring the same revenant does not spam a notification");
            Check(cache.TryRecordRevenantMessage(9001, 20060), "Another revenant has an independent message cooldown");
            Check(cache.TryRecordRevenantMessage(9000, 21200), "A revenant can notify again after its cooldown");

            cache.MapRemoved();
            Check(InvisibilityDetectionMapComponent.For(map) == null && !cache.IsDetectedForPlayer(target), "Removing a map clears both snapshots and fast lookup registration");
            cache = new InvisibilityDetectionMapComponent(map);
            AccessTools.Field(typeof(TickManager), "ticksGameInt").SetValue(Current.Game.tickManager, 30000);
            cache.FinalizeInit();
            Check(cache.LastRefreshTick == 30000 && cache.IsDetectedForPlayer(target), "FinalizeInit restores detections while the loaded game is still paused");
        }
        finally
        {
            probe.Unpatch(dirty, HarmonyPatchType.All, probe.Id);
            graphicsTarget = null;
            cache.MapRemoved();
        }
    }

    private static Pawn ReviewWatcher(int id, IntVec3 position)
    {
        Pawn pawn = HealthyPawn(id, position);
        pawn.def.race.intelligence = Intelligence.Humanlike;
        Faction.OfPlayer.def = new FactionDef { defName = "ReviewPlayerFaction", isPlayer = true };
        AccessTools.Field(typeof(Thing), "factionInt").SetValue(pawn, Faction.OfPlayer);
        pawn.health.hediffSet.hediffs.Add(new Hediff { pawn = pawn, def = ArchotechEyeVisibilityUtility.ArchotechEyeDef });
        return pawn;
    }

    private sealed class ReviewSleepDriver : JobDriver
    {
        public override bool TryMakePreToilReservations(bool errorOnFailed) => true;
        protected override IEnumerable<Toil> MakeNewToils() { yield break; }
    }

    private static void TestWhiteMigration()
    {
        ArchotechEyeDetectionSettings settings = new ArchotechEyeDetectionSettings();
        Color original = settings.ApplySilhouetteTint(Color.white);
        settings.SilhouetteColor = SilhouetteColorPreset.White;
        Check(settings.SilhouetteColor == SilhouetteColorPreset.Original && SameColor(original, settings.ApplySilhouetteTint(Color.white)),
            "Legacy white is normalized to original instead of advertised as a brighter material");
        Check(!ArchotechEyeDetectionSettings.AvailableColors.Contains(SilhouetteColorPreset.White), "The duplicate white preset is not offered in the menu");
        foreach (SilhouetteColorPreset color in new[] { SilhouetteColorPreset.Cyan, SilhouetteColorPreset.Gold })
        {
            settings.SilhouetteColor = color;
            Check(!SameColor(original, settings.ApplySilhouetteTint(Color.white)), "A selectable tint is distinct for the real white input: " + color);
        }
        string path = Path.Combine(Path.GetTempPath(), "archotech-eye-white-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            new XDocument(new XElement("settings", new XElement("silhouetteColor", "White"), new XElement("silhouetteOpacity", "0.6"))).Save(path);
            ArchotechEyeDetectionSettings loaded = LoadAppearanceSettings(path);
            Check(loaded.SilhouetteColor == SilhouetteColorPreset.Original && Near(loaded.SilhouetteOpacity, 0.6f), "Legacy white settings migrate without losing the chosen opacity");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static void TestFloatMenuScopes(Pawn watcher, Pawn other, Pawn target, Harmony probe)
    {
        menuProbeTarget = target;
        foreach (string name in new[] { "GetMeleeAttackAction", "GetRangedAttackAction" })
        {
            MethodInfo method = AccessTools.DeclaredMethod(typeof(FloatMenuUtility), name);
            probe.Patch(method, prefix: new HarmonyMethod(typeof(Program), nameof(ObserveMenuContext)) { priority = Priority.Last });
            try
            {
                foreach (Pawn observer in new[] { watcher, other })
                {
                    object[] args = name == "GetMeleeAttackAction" ? new object[] { observer, new LocalTargetInfo(target), null, false } :
                        new object[] { observer, new LocalTargetInfo(target), null };
                    menuProbeThrow = false;
                    method.Invoke(null, args);
                    Check(menuProbeObserver == observer && menuProbeInvisible == (observer == other) && VisibilityContext.CurrentSearcher == null,
                        "Right-click attack visibility uses only the actual observer and restores context: " + name);
                    menuProbeThrow = true;
                    try { method.Invoke(null, args); }
                    catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException) { }
                    Check(VisibilityContext.CurrentSearcher == null, "Right-click attack exceptions restore context: " + name);
                }
            }
            finally { probe.Unpatch(method, HarmonyPatchType.All, probe.Id); }
        }
        menuProbeTarget = null;
    }

    private static bool ObserveMenuContext(ref Action __result)
    {
        menuProbeObserver = VisibilityContext.CurrentSearcher;
        menuProbeInvisible = menuProbeTarget.IsPsychologicallyInvisible();
        if (menuProbeThrow) throw new InvalidOperationException("intentional menu probe");
        __result = () => { };
        return false;
    }

    private static void TestCombatDecisionScopes(Pawn watcher, Pawn other, Pawn target, Harmony probe)
    {
        menuProbeTarget = target;
        foreach (MethodInfo method in new[]
        {
            AccessTools.DeclaredMethod(typeof(JobGiver_AIFightEnemy), "TryGiveJob"),
            AccessTools.DeclaredMethod(typeof(JobGiver_ReactToCloseMeleeThreat), "TryGiveJob"),
            AccessTools.DeclaredMethod(typeof(FoodUtility), nameof(FoodUtility.IsAcceptablePreyFor))
        })
        {
            object instance = null;
            if (!method.IsStatic)
            {
                Type type = method.DeclaringType;
                if (type.IsAbstract) type = type.Assembly.GetTypes().First(candidate => !candidate.IsAbstract && type.IsAssignableFrom(candidate));
                instance = RuntimeHelpers.GetUninitializedObject(type);
            }
            probe.Patch(method, prefix: new HarmonyMethod(typeof(Program), nameof(ObserveDecisionContext)) { priority = Priority.Last });
            try
            {
                foreach (Pawn observer in new[] { watcher, other })
                {
                    object[] args = method.GetParameters().Select((parameter, i) => i == 0 ? (object)observer :
                        parameter.ParameterType == typeof(Pawn) ? target : parameter.HasDefaultValue ? parameter.DefaultValue : null).ToArray();
                    menuProbeThrow = false;
                    method.Invoke(instance, args);
                    Check(menuProbeObserver == observer && menuProbeInvisible == (observer == other) && VisibilityContext.CurrentSearcher == null,
                        "Combat decision uses the actual observer without a pawn-tick scope: " + method.DeclaringType.Name);
                    menuProbeThrow = true;
                    try { method.Invoke(instance, args); }
                    catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException) { }
                    Check(VisibilityContext.CurrentSearcher == null, "Combat decision exceptions restore observer context: " + method.DeclaringType.Name);
                }
            }
            finally { probe.Unpatch(method, HarmonyPatchType.All, probe.Id); }
        }
        menuProbeTarget = null;
    }

    private static bool ObserveDecisionContext()
    {
        menuProbeObserver = VisibilityContext.CurrentSearcher;
        menuProbeInvisible = menuProbeTarget.IsPsychologicallyInvisible();
        if (menuProbeThrow) throw new InvalidOperationException("intentional combat-decision probe");
        return false;
    }

    private static void TestCombatToilScopes(Pawn watcher, Pawn other, Pawn target)
    {
        bool invisible = true;
        int receivedDelta = 0;
        Toil toil = new Toil
        {
            actor = watcher,
            initAction = () => invisible = target.IsPsychologicallyInvisible(),
            tickIntervalAction = delta => { receivedDelta = delta; invisible = target.IsPsychologicallyInvisible(); }
        };
        CombatToilVisibility.Wrap(toil);
        toil.initAction();
        Check(!invisible && VisibilityContext.CurrentSearcher == null, "Combat toil initialization sees its actual detecting observer");
        toil.tickIntervalAction(7);
        Check(!invisible && receivedDelta == 7 && VisibilityContext.CurrentSearcher == null, "Combat maintenance keeps detection and preserves the interval argument");
        toil.actor = other;
        toil.tickIntervalAction(3);
        Check(invisible && VisibilityContext.CurrentSearcher == null, "Another combat actor cannot borrow the detecting observer's visibility");
        Toil throwing = new Toil { actor = watcher, initAction = () => throw new InvalidOperationException("intentional toil probe") };
        CombatToilVisibility.Wrap(throwing);
        try { throwing.initAction(); }
        catch (InvalidOperationException) { }
        Check(VisibilityContext.CurrentSearcher == null, "Combat maintenance exceptions restore the caller's visibility scope");

        Toil nativeMelee = Toils_Combat.FollowAndMeleeAttack(TargetIndex.A, TargetIndex.None, () => { });
        Check(nativeMelee.tickIntervalAction?.Target?.GetType().FullName?.StartsWith(typeof(CombatToilVisibility).FullName) == true,
            "The actual melee-chase factory installs the scoped maintenance callback");
        using (IEnumerator<Toil> iterator = CombatToilVisibility.WrapAll(ProbeCombatToils(watcher), watcher).GetEnumerator())
        {
            Check(iterator.MoveNext() && VisibilityContext.CurrentSearcher == null, "Lazy static-attack toil creation does not leak observer context across yield");
        }
    }

    private static IEnumerable<Toil> ProbeCombatToils(Pawn observer)
    {
        Check(VisibilityContext.CurrentSearcher == observer, "Static-attack factory executes within its actual observer scope");
        yield return new Toil { actor = observer };
    }

    private static void TestAlphaRemoval(InvisibilityDetectionMapComponent cache, Pawn target)
    {
        if (!AlphaAnimalsCompatibility.Installed) return;
        Type stateType = AlphaAnimalsCompatibility.GraphicForMethod.DeclaringType.Assembly.GetType("AlphaBehavioursAndEvents.Hediff_Stalking");
        HediffWithComps stalking = (HediffWithComps)RuntimeHelpers.GetUninitializedObject(stateType);
        stalking.pawn = target;
        stalking.def = new HediffDef { defName = "ReviewStalking" };
        stalking.comps = new List<HediffComp>();
        target.health.hediffSet.hediffs.Add(stalking);
        RefreshAlphaCache(cache, 11480);
        Check(cache.IsAlphaStalkingDetectedForPlayer(target), "Alpha removal fixture is cached before stalking ends");
        target.health.hediffSet.hediffs.Remove(stalking);
        AlphaAnimalsCompatibility.NotifyHediffRemoved(target, stalking);
        Check(!cache.IsAlphaStalkingDetectedForPlayer(target) && cache.IsDetectedForPlayer(target), "Ending stalking immediately clears its custom graphics state while retaining native invisibility");
        PawnDrawParms parms = new PawnDrawParms { tint = Color.white };
        DetectedPawnRenderingPatch.ApplySilhouette(target, ref parms);
        Check(parms.flags == 0 && SameColor(parms.tint, Color.white), "An ended stalking state never forces an invisible material on a visible draw");
    }
}
