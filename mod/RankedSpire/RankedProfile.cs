using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2Competitive.RankedSpire;

/// <summary>The player's own record as the server has it, for the menu card and the abandon warning.</summary>
internal static class RankedProfile
{
    /// <summary>All standard ranked runs at one ascension, or all Dread runs, any character.</summary>
    public sealed record Board(int Ascension, int Wins, int Losses, int Streak, int Best, bool Dread = false);

    public sealed record Data(string? Name, List<Board> Boards);

    public static Data? Latest;
    private static bool _loading;
    private static int _generation;

    /// <summary>Another profile, another account: drop what is known and ignore answers on their way.</summary>
    public static void Forget()
    {
        _generation++;
        _loading = false;
        Latest = null;
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static Board? At(int ascension, bool dread) =>
        Latest?.Boards.FirstOrDefault(b => b.Dread == dread && (dread || b.Ascension == ascension));

    private static Board Read(JsonElement b, int ascension, bool dread) => new(ascension, b.GetProperty("wins").GetInt32(),
        b.GetProperty("losses").GetInt32(), b.GetProperty("currentStreak").GetInt32(), b.GetProperty("bestStreak").GetInt32(), dread);

    /// <summary>Ask the server in the background, and send the player's name if it changed. Call on the main thread.</summary>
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
                    ? by.EnumerateObject().Select(b => Read(b.Value, int.Parse(b.Name), dread: false)).ToList()
                    : new List<Board>();
                if (root.TryGetProperty("dread", out var dread) && dread.ValueKind == JsonValueKind.Object)
                {
                    boards.Add(Read(dread, 10, dread: true));
                }
                data = new Data(Text("name"), boards);
            }
            catch (Exception e)
            {
                Log.Info($"[{RankedSpireMod.Id}] ranked: can't load the player's record ({e.Message})");
            }
            Callable.From(() =>
            {
                if (generation != _generation)
                {
                    return;
                }
                _loading = false;
                Latest = data ?? Latest;
                if (data != null)
                {
                    SteamName.Send(data.Name);
                }
            }).CallDeferred();
        });
    }
}
