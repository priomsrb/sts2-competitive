using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>The player's own record as the server has it, for the menu card and the abandon warning.</summary>
internal static class RankedProfile
{
    /// <summary>All standard ranked runs at one ascension, any character.</summary>
    public sealed record Board(int Ascension, int Wins, int Losses, int Streak, int Best);

    /// <param name="Last">The newest finished run: checking, win, loss, abandoned, failed or error; null if none.</param>
    public sealed record Data(string? Name, List<Board> Boards, string? Last)
    {
        /// <summary>The board to show: ascension 10 once played, else the highest played.</summary>
        public Board? Main => Boards.FirstOrDefault(b => b.Ascension == 10) ?? Boards.MaxBy(b => b.Ascension);
    }

    public static Data? Latest;
    public static bool Unreachable;
    private static bool _loading;
    private static int _generation;

    /// <summary>Another profile, another account: drop what is known and ignore answers on their way.</summary>
    public static void Forget()
    {
        _generation++;
        _loading = false;
        Latest = null;
        Unreachable = false;
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static Board? At(int ascension) => Latest?.Boards.FirstOrDefault(b => b.Ascension == ascension);

    /// <summary>Ask the server in the background, then fill the menu card. Call on the main thread.</summary>
    public static void Load()
    {
        if (_loading)
        {
            return;
        }
        _loading = true;
        int generation = _generation;
        string url = RankedMode.Address!.TrimEnd('/') + "/profile?account=" + RankedAccount.Fingerprint;
        Task.Run(async () =>
        {
            Data? data = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(await Http.GetStringAsync(url));
                JsonElement root = doc.RootElement;
                string? Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var boards = root.TryGetProperty("byAscension", out var by)
                    ? by.EnumerateObject().Select(b => new Board(int.Parse(b.Name), b.Value.GetProperty("wins").GetInt32(),
                        b.Value.GetProperty("losses").GetInt32(), b.Value.GetProperty("currentStreak").GetInt32(),
                        b.Value.GetProperty("bestStreak").GetInt32())).ToList()
                    : new List<Board>();
                data = new Data(Text("name"), boards, Text("last"));
            }
            catch (Exception e)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: can't load the player's record ({e.Message})");
            }
            Callable.From(() =>
            {
                if (generation != _generation)
                {
                    return;
                }
                _loading = false;
                Unreachable = data == null;
                Latest = data ?? Latest;
                RankedMenu.FillCard();
            }).CallDeferred();
        });
    }
}
