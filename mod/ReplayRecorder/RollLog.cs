using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Rngs;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// With <c>--log-rolls</c>, writes every gameplay random number the game draws to <c>user://logs/rolls.jsonl</c>, one
/// JSON line each: the stream (CombatTargets, Shuffle…), the call and its result, the game method that asked, and the
/// seed number and input it belongs to. For watching a run (tools/logview.py); it only reads, so it changes nothing.
/// Cosmetic randomness (Rng.Chaotic) is left out. Off by default: the verifier never logs rolls.
/// </summary>
internal static class RollLog
{
    public static readonly bool Enabled = CommandLineHelper.HasArg("log-rolls");

    private static readonly object Gate = new();
    private static StreamWriter? _out;
    private static readonly ConditionalWeakTable<Rng, string> Names = new();
    private static RunState? _namedFor;

    private static StreamWriter? Out
    {
        get
        {
            if (_out == null)
            {
                try
                {
                    string path = Godot.ProjectSettings.GlobalizePath("user://logs/rolls.jsonl");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    _out = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                        { AutoFlush = true };
                    Log.Info($"[{ReplayRecorderMod.Id}] logging every random roll to {path}");
                }
                catch (Exception e)
                {
                    Log.Warn($"[{ReplayRecorderMod.Id}] can't log rolls: {e.Message}");
                }
            }
            return _out;
        }
    }

    public static void Write(Rng rng, MethodBase method, object[] args, object result)
    {
        if (ReferenceEquals(rng, Rng.Chaotic))
        {
            return;
        }
        try
        {
            RunState? state = RunManager.Instance?.DebugOnlyGetState();
            (string by, string? via, bool visual) = Caller();
            string call = $"{method.Name}({string.Join(",", args.Select(Show))})";
            string line = JsonSerializer.Serialize(new
            {
                k = InputSeeds.CurrentK,
                why = InputSeeds.CurrentWhy,
                floor = state?.TotalFloor,
                stream = StreamName(rng, state),
                call = via == null ? call : $"{via} → {call}",
                result = Show(result),
                by,
                visual,
            });
            lock (Gate)
            {
                Out?.WriteLine(line);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{ReplayRecorderMod.Id}] roll log: {e.Message}");
        }
    }

    private static string Show(object? value) => value switch
    {
        float f => f.ToString("0.####"),
        double d => d.ToString("0.####"),
        null => "null",
        _ => value.ToString() ?? "",
    };

    /// <summary>The run's named streams; anything else (a monster's or an event's own generator) is "own".</summary>
    private static string StreamName(Rng rng, RunState? state)
    {
        if (state != null && !ReferenceEquals(state, _namedFor))
        {
            _namedFor = state;
            foreach (RunRngType type in Enum.GetValues<RunRngType>())
            {
                Names.AddOrUpdate(state.Rng.GetRng(type), type.ToString());
            }
            foreach (Player player in state.Players)
            {
                foreach (PlayerRngType type in Enum.GetValues<PlayerRngType>())
                {
                    Names.AddOrUpdate(player.PlayerRng.GetRng(type), type.ToString());
                }
            }
        }
        return Names.TryGetValue(rng, out string? name) ? name : "own";
    }

    /// <summary>
    /// The game method that asked (skipping Rng itself, shuffle and grab-bag helpers, and Harmony's wrappers), the
    /// helpers it went through, and whether it is screen-only code (map drawing, effects, backgrounds, music).
    /// </summary>
    private static (string by, string? via, bool visual) Caller()
    {
        string? via = null;
        foreach (StackFrame frame in new StackTrace(2, false).GetFrames())
        {
            MethodBase? m = frame.GetMethod();
            Type? type = m?.DeclaringType;
            if (m == null || type == null || type.Namespace?.StartsWith("HarmonyLib") == true ||
                type == typeof(RollLog) || type == typeof(RollLogPatch) || type.Namespace?.StartsWith("System") == true)
            {
                continue;
            }
            if (type.Namespace == "MegaCrit.Sts2.Core.Extensions" || type.Name.StartsWith("GrabBag"))
            {
                via = via == null ? m.Name : $"{m.Name} → {via}";
                continue;
            }
            if (type == typeof(Rng) || type.Name == "MegaRandom")
            {
                if (m.Name is "NextItem" or "WeightedNextItem" or "Shuffle" or "NextGaussianInt" or "NextGaussianDouble")
                {
                    via = m.Name;
                }
                continue;
            }
            Type outer = type;
            while (outer.DeclaringType != null)
            {
                outer = outer.DeclaringType;
            }
            bool visual = outer.Namespace?.Contains(".Nodes") == true || outer.Name == "BackgroundAssets";
            return (Describe(type, m.Name), via, visual);
        }
        return ("?", via, false);
    }

    /// <summary>Readable names for async methods and lambdas: <c>Outer.Method</c>.</summary>
    private static string Describe(Type type, string method)
    {
        while (type.Name.StartsWith("<") || type.Name.StartsWith("<>"))
        {
            int close = type.Name.IndexOf('>');
            if (method == "MoveNext" && close > 1)
            {
                method = type.Name[1..close];
            }
            if (type.DeclaringType == null)
            {
                break;
            }
            type = type.DeclaringType;
        }
        if (method.StartsWith("<"))
        {
            int close = method.IndexOf('>');
            if (close > 1)
            {
                method = method[1..close];
            }
        }
        return $"{type.Name}.{method}";
    }
}

/// <summary>Every primitive that advances an Rng; the helpers (NextItem, Shuffle…) all go through these.</summary>
[HarmonyPatch]
internal static class RollLogPatch
{
    private static bool Prepare() => RollLog.Enabled;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type t = typeof(Rng);
        yield return AccessTools.Method(t, nameof(Rng.NextBool), Type.EmptyTypes);
        yield return AccessTools.Method(t, nameof(Rng.NextInt), new[] { typeof(int) });
        yield return AccessTools.Method(t, nameof(Rng.NextInt), new[] { typeof(int), typeof(int) });
        yield return AccessTools.Method(t, nameof(Rng.NextUnsignedInt), new[] { typeof(uint), typeof(uint) });
        yield return AccessTools.Method(t, nameof(Rng.NextUnsignedLong), Type.EmptyTypes);
        yield return AccessTools.Method(t, nameof(Rng.NextUnsignedLong), new[] { typeof(ulong), typeof(ulong) });
        yield return AccessTools.Method(t, nameof(Rng.NextFloat), new[] { typeof(float), typeof(float) });
        yield return AccessTools.Method(t, nameof(Rng.NextDouble), Type.EmptyTypes);
        yield return AccessTools.Method(t, nameof(Rng.NextDouble), new[] { typeof(double), typeof(double) });
    }

    private static void Postfix(Rng __instance, MethodBase __originalMethod, object[] __args, object __result) =>
        RollLog.Write(__instance, __originalMethod, __args, __result);
}
