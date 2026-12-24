using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// The name on the leaderboard is the player's Steam name. It is sent once each time the game starts, if the server has
/// another one, so a change on Steam carries over. Without Steam an account keeps the name it has, and one that has none is
/// called Test. The server takes out what can't be shown. All on the main thread, but for the request.
/// </summary>
internal static class SteamName
{
    private static readonly HashSet<string> Settled = new(); // accounts that need nothing more until the game restarts
    private static bool _busy;

    /// <param name="known">The name the server has for this account.</param>
    public static void Send(string? known)
    {
        string account = RankedAccount.Fingerprint;
        if (_busy || Settled.Contains(account))
        {
            return;
        }
        string? name = Read() ?? (known == null && PlatformUtil.PrimaryPlatform != PlatformType.Steam ? "Test" : null);
        if (name == null || name == known)
        {
            Settled.Add(account);
            return;
        }
        _busy = true;
        Task.Run(async () =>
        {
            string? error = null;
            try
            {
                await RankedAccount.PostAsync("name", new { op = "name", name });
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            Callable.From(() =>
            {
                _busy = false;
                Log.Info($"[{RankedSpireMod.Id}] ranked: name {name}: {error ?? "set"}");
                if (error == null || error.StartsWith("4"))
                {
                    Settled.Add(account); // otherwise the server wasn't reached: tried again when the record is next loaded
                }
            }).CallDeferred();
        });
    }

    private static string? Read()
    {
        if (CommandLineHelper.GetValue("test-steam-name") is { } test)
        {
            return test;
        }
        if (PlatformUtil.PrimaryPlatform != PlatformType.Steam)
        {
            return null;
        }
        ulong id = PlatformUtil.GetLocalPlayerId(PlatformType.Steam);
        string name = PlatformUtil.GetPlayerNameRaw(PlatformType.Steam, id);
        return name == id.ToString() ? null : name; // the game gives the ID if there is no name: that isn't for a public page
    }
}
