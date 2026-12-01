using System;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace ArchotechEye_InvisibilityDetection;

internal static class ArchotechEyeVisibilityUtility
{
    public const float DetectionRadius = 36f;

    private static HediffDef cachedArchotechEyeDef;
    private static ThingDef cachedRevenantDef;
    private static bool archotechEyeResolved;
    private static bool revenantResolved;
    private static bool missingArchotechEyeLogged;
    private static readonly Func<Pawn, bool> ControlledMutant = ResolveControlledMutant();

    private static Func<Pawn, bool> ResolveControlledMutant()
    {
        MethodInfo getter = AccessTools.PropertyGetter(typeof(Pawn), "IsColonyMutantPlayerControlled") ??
            AccessTools.PropertyGetter(typeof(Pawn), "IsColonySubhumanPlayerControlled");
        return getter == null || getter.IsStatic || getter.ReturnType != typeof(bool) ? null :
            (Func<Pawn, bool>)Delegate.CreateDelegate(typeof(Func<Pawn, bool>), getter);
    }

    internal static bool IsActiveWatcher(Pawn pawn)
    {
        return pawn?.health?.capacities != null && pawn.Spawned && !pawn.Dead && !pawn.Downed && pawn.Awake();
    }

    internal static bool CanRevealForPlayer(Pawn pawn)
    {
        return pawn != null && (pawn.IsColonistPlayerControlled ||
            (pawn.MentalStateDef == null && ControlledMutant?.Invoke(pawn) == true));
    }

    internal static bool IsOriginallyHiddenFromPlayer(Pawn pawn)
    {
        if (pawn?.health?.hediffSet == null) return false;
        using (VisibilityContext.EnterOriginal()) return pawn.IsHiddenFromPlayer();
    }

    internal static void NotifyHediffRemoved(Pawn pawn, Hediff hediff)
    {
        if (pawn?.Map == null || hediff == null) return;
        if (hediff.def == ArchotechEyeDef)
            InvisibilityDetectionMapComponent.For(pawn.Map)?.PruneInactiveWatchers(checkEyes: true);
        AlphaAnimalsCompatibility.NotifyHediffRemoved(pawn, hediff);
    }

    public static HediffDef ArchotechEyeDef
    {
        get
        {
            if (archotechEyeResolved)
            {
                return cachedArchotechEyeDef;
            }

            archotechEyeResolved = true;
            try
            {
                cachedArchotechEyeDef = HediffDef.Named("ArchotechEye");
            }
            catch (Exception ex)
            {
                cachedArchotechEyeDef = null;
                if (!missingArchotechEyeLogged)
                {
                    missingArchotechEyeLogged = true;
                    Log.Warning($"[{ArchotechEyeInvisibilityDetectionMod.HarmonyId}] ArchotechEye hediff was not found. Detection will stay disabled. Exception: {ex.GetType().Name}");
                }
            }

            return cachedArchotechEyeDef;
        }
    }

    public static ThingDef RevenantDef
    {
        get
        {
            if (revenantResolved)
            {
                return cachedRevenantDef;
            }

            revenantResolved = true;
            cachedRevenantDef = DefDatabase<ThingDef>.GetNamedSilentFail("Revenant");
            return cachedRevenantDef;
        }
    }

    public static bool HasArchotechEye(Pawn pawn)
    {
        HediffDef archotechEyeDef = ArchotechEyeDef;
        if (archotechEyeDef == null || pawn?.health?.hediffSet == null)
        {
            return false;
        }

        return pawn.health.hediffSet.HasHediff(archotechEyeDef);
    }

    public static bool IsVanillaInvisible(Pawn pawn)
    {
        if (pawn?.health?.hediffSet == null)
        {
            return false;
        }

        // Read the vanilla predicate without letting our observer override feed back into the cache.
        using (VisibilityContext.EnterOriginal())
        {
            return pawn.IsPsychologicallyInvisible();
        }
    }

    public static bool IsDetectedBy(Pawn observer, Pawn target)
    {
        if (observer?.health == null || !observer.Spawned || observer.Dead || target?.health == null ||
            !target.Spawned || observer == target || target.Dead)
        {
            return false;
        }

        Map map = observer.Map;
        if (map == null || target.Map != map)
        {
            return false;
        }

        return InvisibilityDetectionMapComponent.For(map)?.IsDetectedBy(observer, target) == true && IsActiveWatcher(observer);
    }

    public static bool IsDetectedForPlayer(Pawn target)
    {
        if (target?.health == null || !target.Spawned || target.Dead)
        {
            return false;
        }

        return InvisibilityDetectionMapComponent.For(target.Map)?.IsDetectedForPlayer(target) == true;
    }

    internal static bool IsAlphaStalkingDetectedForPlayer(Pawn target)
    {
        return target?.health != null && target.Spawned && !target.Dead &&
            InvisibilityDetectionMapComponent.For(target.Map)?.IsAlphaStalkingDetectedForPlayer(target) == true;
    }

    public static bool IsRevenant(Pawn pawn)
    {
        if (pawn == null)
        {
            return false;
        }

        ThingDef revenantDef = RevenantDef;
        if (revenantDef == null)
        {
            return false;
        }

        return pawn.def == revenantDef;
    }
}
