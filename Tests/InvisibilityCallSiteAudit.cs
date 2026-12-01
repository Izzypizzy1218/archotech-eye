using System;
using System.Reflection;
using RimWorld;

internal static partial class Program
{
    private static void AuditInvisibilityCallers()
    {
        MethodInfo predicate = typeof(InvisibilityUtility).GetMethod(nameof(InvisibilityUtility.IsPsychologicallyInvisible));
        int token = predicate.MetadataToken;
        byte[] expected = BitConverter.GetBytes(token);
        foreach (Type type in predicate.Module.Assembly.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                byte[] il = method.GetMethodBody()?.GetILAsByteArray();
                if (il == null) continue;
                for (int i = 0; i + 4 < il.Length; i++)
                {
                    if (il[i] == 0x28 && il[i + 1] == expected[0] && il[i + 2] == expected[1] &&
                        il[i + 3] == expected[2] && il[i + 4] == expected[3])
                    {
                        Console.WriteLine("AUDIT: " + type.FullName + "." + method.Name);
                        break;
                    }
                }
            }
        }
    }
}
