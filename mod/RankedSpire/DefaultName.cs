using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// An account without a name gets the player's Steam name, so nobody has to pick one. They can change it on the menu's card.
/// A name the player has is never replaced. All on the main thread, but for the requests.
/// </summary>
internal static class DefaultName
{
    private static readonly HashSet<string> Settled = new(); // accounts that need nothing more from us
    private static bool _busy;

    /// <summary>The server says this account has no name.</summary>
    public static void Give()
    {
        string account = RankedAccount.Fingerprint;
        if (_busy || Settled.Contains(account))
        {
            return;
        }
        if (Fit(SteamName()) is not { } name)
        {
            Settled.Add(account);
            Log.Info($"[{RankedSpireMod.Id}] ranked: no Steam name that can be used; the player can pick one");
            return;
        }
        _busy = true;
        Try(account, name, 0);
    }

    /// <summary>The player is picking a name themselves: theirs must be the last.</summary>
    public static void Stop() => Settled.Add(RankedAccount.Fingerprint);

    private static void Try(string account, string name, int attempt)
    {
        // Name, Name-2, Name-3, then Name- and four digits.
        string end = attempt == 0 ? "" : attempt < 3 ? $"-{attempt + 1}" : $"-{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000, 10000)}";
        string wanted = name[..Math.Min(name.Length, 20 - end.Length)].TrimEnd() + end;
        Task.Run(async () =>
        {
            string? error = null;
            try
            {
                await RankedAccount.PostAsync("name", new { op = "name", name = wanted });
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            Callable.From(() =>
            {
                bool taken = error?.StartsWith("409") == true, refused = error?.StartsWith("4") == true;
                if (taken && attempt < 6 && !Settled.Contains(account) && RankedAccount.Fingerprint == account)
                {
                    Try(account, name, attempt + 1);
                    return;
                }
                _busy = false;
                Log.Info($"[{RankedSpireMod.Id}] ranked: default name {wanted}: {error ?? "set"}");
                if (error == null || refused)
                {
                    Settled.Add(account); // otherwise the server wasn't reached: the menu asks again soon
                }
                if (error == null)
                {
                    RankedProfile.Load();
                }
            }).CallDeferred();
        });
    }

    private static string? SteamName()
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

    /// <summary>The nearest name the server takes: 3 to 20 plain letters, digits, spaces, _ or -. Null if too little is left.</summary>
    private static string? Fit(string? name)
    {
        if (name == null)
        {
            return null;
        }
        // "Zoë" is Zoe with an accent after the e; the accent goes, other signs become spaces.
        string plain = string.Concat(name.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        plain = Regex.Replace(plain, "[^A-Za-z0-9_-]+", " ").Trim();
        plain = plain[..Math.Min(plain.Length, 20)].TrimEnd();
        return plain.Length >= 3 ? plain : null;
    }
}
