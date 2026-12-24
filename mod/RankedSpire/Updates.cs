using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// Tells the player about a newer version of this mod. The website says which is the newest (/mod/latest.json, made by
/// tools/packmod.py); players get it from there themselves. A newer version is only a notice: the server decides which
/// versions are too old to start a ranked run (MIN_MOD), and a run in progress can always be finished.
/// </summary>
internal static class Updates
{
    /// <summary>This mod's version, from RankedSpire.json when it was built.</summary>
    public static string Mine { get; } = typeof(Updates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "ModVersion").Value!;

    /// <summary>The newer version there is to get; null if there is none, or we don't know.</summary>
    public static string? Newer { get; private set; }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static bool _asking;

    /// <summary>Ask the website in the background, then call <paramref name="found"/> on the main thread if there is a newer version.</summary>
    public static void Check(Action found)
    {
        if (Newer != null)
        {
            found();
            return;
        }
        if (_asking || string.IsNullOrEmpty(RankedMode.Address))
        {
            return;
        }
        _asking = true;
        string url = RankedMode.Address.TrimEnd('/') + "/mod/latest.json";
        Task.Run(async () =>
        {
            string? latest = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(await Http.GetStringAsync(url));
                latest = doc.RootElement.GetProperty("version").GetString();
            }
            catch (Exception e)
            {
                Log.Info($"[{RankedSpireMod.Id}] updates: can't tell if there is a newer version ({e.Message})");
            }
            Callable.From(() =>
            {
                _asking = false;
                if (Version.TryParse(latest, out Version? there) && there > Version.Parse(Mine))
                {
                    Newer = there.ToString();
                    Log.Info($"[{RankedSpireMod.Id}] updates: {Newer} is out, this is {Mine}");
                    found();
                }
            }).CallDeferred();
        });
    }

    /// <summary>Open the website's Install page in the player's browser.</summary>
    public static void OpenPage() => OS.ShellOpen(RankedMode.Address!.TrimEnd('/') + "/#install");
}
