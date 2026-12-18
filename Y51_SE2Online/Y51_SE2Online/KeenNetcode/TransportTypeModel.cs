using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.VRage.Library.Serialization.Network;

namespace Y51_SE2Online.KeenNetcode;

internal static class TransportTypeModel
{
    // These engine components stay in the local platform scene. They are not sent as
    // gameplay data, but their serialization metadata otherwise changes wire type IDs.
    private static readonly HashSet<string> LocalPlatformComponents = new(StringComparer.Ordinal)
    {
        "ClientPlugin.Platform.LinuxMemoryEngineComponent",
        "ClientPlugin.Platform.LinuxRenderEngineComponent",
        "ClientPlugin.Platform.LinuxSystemEngineComponent",
        "ClientPlugin.Platform.LinuxWindowsEngineComponent",
        "ClientPlugin.Platform.SdlInputComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinInputEngineComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinMemoryEngineComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinPlatformEngineComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinRenderEngineComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinSystemEngineComponent",
        "Keen.VRage.Platform.Windows.EngineComponents.WinWindowsEngineComponent",
    };

    public static void Install(Harmony harmony)
    {
        var build = AccessTools.DeclaredMethod(typeof(GlobalTypeModel), "BuildGlobalTypeModel");
        var moveNext = AccessTools.AsyncMoveNext(build);
        harmony.Patch(moveNext, transpiler: new HarmonyMethod(
            typeof(TransportTypeModel), nameof(FilterModelInputs)));
    }

    private static IEnumerable<CodeInstruction> FilterModelInputs(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var filter = AccessTools.DeclaredMethod(typeof(TransportTypeModel), nameof(ExcludeLocalComponents));
        int inputs = 0;
        for (int index = code.Count - 2; index >= 0; index--)
        {
            // The earlier reads pass mutable sets to the metadata collectors. Only
            // filter the two enumerations after all collectors have finished.
            if (code[index].opcode != OpCodes.Ldfld || code[index].operand is not FieldInfo field
                || field.DeclaringType != typeof(GlobalTypeModel)
                || field.Name is not ("_allTypes" or "_allTypeNames")
                || code[index + 1].opcode != OpCodes.Ldsfld
                || code[index + 1].operand is not FieldInfo selector
                || selector.FieldType != typeof(Func<Type, string>))
                continue;
            code.Insert(index + 1, new CodeInstruction(OpCodes.Call, filter));
            inputs++;
        }
        if (inputs != 2)
            throw new InvalidOperationException($"Expected two transport model inputs, found {inputs}.");
        return code;
    }

    private static IEnumerable<Type> ExcludeLocalComponents(IEnumerable<Type> types) =>
        types.Where(type => type.FullName is not string name || !LocalPlatformComponents.Contains(name));
}
