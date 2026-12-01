using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace ArchotechEye_InvisibilityDetection;

internal static class VisibilityPatchTargets
{
    internal static MethodInfo Declared(System.Type type, string name, System.Type[] arguments = null)
    {
        MethodInfo method = AccessTools.DeclaredMethod(type, name, arguments);
        if (method == null)
            Log.Warning("[" + ArchotechEyeInvisibilityDetectionMod.HarmonyId + "] Patch target unavailable: " + type.FullName + "." + name);
        return method;
    }
}

[HarmonyPatch]
internal static class FloatMenuAttackVisibilityPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (string name in new[] { "GetMeleeAttackAction", "GetRangedAttackAction" })
        {
            MethodInfo method = VisibilityPatchTargets.Declared(typeof(FloatMenuUtility), name);
            if (method != null) yield return method;
        }
    }

    private static void Prefix(Pawn pawn, out VisibilityContext.Scope __state) => __state = VisibilityContext.Enter(pawn);
    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();
}

[HarmonyPatch]
internal static class PawnCombatDecisionVisibilityPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (MethodInfo method in new[]
        {
            VisibilityPatchTargets.Declared(typeof(JobGiver_AIFightEnemy), "TryGiveJob"),
            VisibilityPatchTargets.Declared(typeof(JobGiver_ReactToCloseMeleeThreat), "TryGiveJob"),
            VisibilityPatchTargets.Declared(typeof(FoodUtility), nameof(FoodUtility.IsAcceptablePreyFor))
        })
            if (method != null) yield return method;
    }

    private static void Prefix(Pawn __0, out VisibilityContext.Scope __state) => __state = VisibilityContext.Enter(__0);
    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();
}

internal static class CombatToilVisibility
{
    private static readonly FieldInfo[] CallbackFields =
    {
        AccessTools.DeclaredField(typeof(Toil), "initAction"),
        AccessTools.DeclaredField(typeof(Toil), "tickAction"),
        AccessTools.DeclaredField(typeof(Toil), "tickIntervalAction")
    };

    internal static Toil Wrap(Toil toil)
    {
        if (toil == null) return null;
        // Bind only when the combat toil is created, never by reflection during its tick.
        foreach (FieldInfo field in CallbackFields)
        {
            if (field?.GetValue(toil) is Action action)
                field.SetValue(toil, (Action)(() => { using (VisibilityContext.Enter(toil.actor)) action(); }));
            else if (field?.GetValue(toil) is Action<int> interval)
                field.SetValue(toil, (Action<int>)(delta => { using (VisibilityContext.Enter(toil.actor)) interval(delta); }));
        }
        return toil;
    }

    internal static IEnumerable<Toil> WrapAll(IEnumerable<Toil> source, Pawn observer)
    {
        using (IEnumerator<Toil> iterator = source.GetEnumerator())
        {
            while (true)
            {
                Toil toil;
                using (VisibilityContext.Enter(observer))
                {
                    if (!iterator.MoveNext()) yield break;
                    toil = iterator.Current;
                }
                yield return Wrap(toil);
            }
        }
    }
}

[HarmonyPatch]
internal static class MeleeChaseVisibilityPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        MethodInfo method = VisibilityPatchTargets.Declared(typeof(Toils_Combat), nameof(Toils_Combat.FollowAndMeleeAttack),
            new[] { typeof(TargetIndex), typeof(TargetIndex), typeof(Action) });
        if (method != null) yield return method;
    }

    private static void Postfix(ref Toil __result) => __result = CombatToilVisibility.Wrap(__result);
}

[HarmonyPatch]
internal static class StaticAttackToilVisibilityPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        MethodInfo method = VisibilityPatchTargets.Declared(typeof(JobDriver_AttackStatic), "MakeNewToils");
        if (method != null) yield return method;
    }

    private static void Postfix(JobDriver_AttackStatic __instance, ref IEnumerable<Toil> __result)
    {
        if (__result != null) __result = CombatToilVisibility.WrapAll(__result, __instance.pawn);
    }
}

[HarmonyPatch]
internal static class VerbVisibilityPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (MethodInfo method in new[]
        {
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.CanHitTargetFrom)),
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.CanHitTarget)),
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.ValidateTarget)),
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.OrderForceTarget)),
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.TryStartCastOn),
                new[] { typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
            VisibilityPatchTargets.Declared(typeof(Verb), nameof(Verb.TryStartCastOn),
                new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })
        })
        {
            if (method != null) yield return method;
        }
    }

    private static void Prefix(Verb __instance, out VisibilityContext.Scope __state)
    {
        __state = VisibilityContext.Enter(__instance?.CasterPawn);
    }

    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.ThreatDisabled))]
internal static class ThreatVisibilityPatch
{
    private static void Prefix(IAttackTargetSearcher disabledFor, out VisibilityContext.Scope __state)
    {
        __state = VisibilityContext.Enter(disabledFor?.Thing as Pawn);
    }

    // Only the invisibility predicate changes; downed, dormant and other exclusions still run.
    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();
}

[HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.RemoveHediff))]
internal static class RemovedVisibilityHediffPatch
{
    private static void Postfix(Pawn ___pawn, Hediff hediff) => ArchotechEyeVisibilityUtility.NotifyHediffRemoved(___pawn, hediff);
}

[HarmonyPatch(typeof(AttackTargetFinder), nameof(AttackTargetFinder.BestAttackTarget))]
internal static class AttackSearchVisibilityPatch
{
    private static void Prefix(IAttackTargetSearcher searcher, out VisibilityContext.Scope __state)
    {
        __state = VisibilityContext.Enter(searcher?.Thing as Pawn);
    }

    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();
}

[HarmonyPatch(typeof(InvisibilityUtility), nameof(InvisibilityUtility.IsPsychologicallyInvisible))]
internal static class PsychologicalVisibilityPatch
{
    private static void Postfix(Pawn pawn, ref bool __result)
    {
        if (__result && !VisibilityContext.ReadingOriginal &&
            ArchotechEyeVisibilityUtility.IsDetectedBy(VisibilityContext.CurrentSearcher, pawn))
        {
            __result = false;
        }
    }
}

[HarmonyPatch(typeof(InvisibilityUtility), nameof(InvisibilityUtility.IsHiddenFromPlayer))]
internal static class PlayerVisibilityPatch
{
    private static void Prefix(out VisibilityContext.Scope __state) => __state = VisibilityContext.Enter(null);
    private static void Finalizer(VisibilityContext.Scope __state) => __state.Dispose();

    private static void Postfix(Pawn pawn, ref bool __result)
    {
        if (__result && !VisibilityContext.ReadingOriginal && ArchotechEyeVisibilityUtility.IsDetectedForPlayer(pawn))
        {
            __result = false;
        }
    }
}

[HarmonyPatch(typeof(PawnRenderer), "GetDrawParms")]
internal static class DetectedPawnRenderingPatch
{
    private static void Postfix(Pawn ___pawn, ref PawnDrawParms __result)
    {
        ApplySilhouette(___pawn, ref __result);
    }

    internal static void ApplySilhouette(Pawn pawn, ref PawnDrawParms parms)
    {
        if (parms.flags.FlagSet(PawnRenderFlags.Cache) || parms.flags.FlagSet(PawnRenderFlags.Portrait) ||
            pawn?.health == null || !pawn.Spawned || pawn.Dead)
        {
            return;
        }

        InvisibilityDetectionMapComponent cache = InvisibilityDetectionMapComponent.For(pawn.Map);
        if (cache == null || !cache.IsDetectedForPlayer(pawn)) return;
        bool alphaStalking = cache.IsAlphaStalkingDetectedForPlayer(pawn);
        if (!alphaStalking && !parms.flags.FlagSet(PawnRenderFlags.Invisible)) return;

        // Keep the vanilla invisibility material, which supports fading on the render tree.
        parms.tint = ArchotechEyeInvisibilityDetectionMod.Settings.ApplySilhouetteTint(parms.tint);
        if (alphaStalking)
        {
            parms.flags |= PawnRenderFlags.Invisible;
        }
    }
}

[HarmonyPatch(typeof(GenUI), nameof(GenUI.TargetsAt))]
internal static class ManualTargetVisibilityPatch
{
    private static void Postfix(ITargetingSource source, ref IEnumerable<LocalTargetInfo> __result)
    {
        Pawn observer = source?.CasterPawn;
        if (__result != null && observer?.Spawned == true &&
            InvisibilityDetectionMapComponent.For(observer.Map)?.HasDetectedTargets(observer) == true)
        {
            __result = WithObserver(__result, observer);
        }
    }

    internal static IEnumerable<LocalTargetInfo> WithObserver(IEnumerable<LocalTargetInfo> targets, Pawn observer)
    {
        using (IEnumerator<LocalTargetInfo> enumerator = targets.GetEnumerator())
        {
            while (true)
            {
                bool hasNext;
                LocalTargetInfo current = default;
                // GenUI.TargetsAt is lazy: the observer must be set during MoveNext, not the factory call.
                using (VisibilityContext.Enter(observer))
                {
                    hasNext = enumerator.MoveNext();
                    if (hasNext)
                    {
                        current = enumerator.Current;
                    }
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return current;
            }
        }
    }
}
