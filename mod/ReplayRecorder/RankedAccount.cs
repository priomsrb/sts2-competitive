using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// The player's ranked account: a key pair made quietly on first launch (no login). The public key is the account;
/// the private key stays in the game's user folder and signs every request to the ranked server, so nobody else can
/// register runs, ask for seeds or report results for this account.
/// </summary>
internal static class RankedAccount
{
    private static ECDsa? _key;

    private static string KeyPath => CommandLineHelperValue("ranked-key")
        ?? Path.Combine(Godot.OS.GetUserDataDir(), "ranked", "account.pem");

    private static string? CommandLineHelperValue(string name) => MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue(name);

    private static ECDsa Key
    {
        get
        {
            if (_key != null)
            {
                return _key;
            }
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string path = KeyPath;
            if (File.Exists(path))
            {
                key.ImportFromPem(File.ReadAllText(path));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: made a new account key");
            }
            _key = key;
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: account {Fingerprint}");
            return key;
        }
    }

    public static string Id => Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());

    /// <summary>The short form shown next to a display name (the server shows the same).</summary>
    public static string Fingerprint =>
        Convert.ToHexString(SHA256.HashData(Key.ExportSubjectPublicKeyInfo()))[..12].ToLowerInvariant();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static HttpRequestMessage Signed(string op, object body)
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(body);
        var request = new HttpRequestMessage(HttpMethod.Post, InputSeeds.Server!.TrimEnd('/') + "/" + op)
        {
            Content = new ByteArrayContent(raw),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-Account", Id);
        request.Headers.Add("X-Signature", Convert.ToBase64String(
            Key.SignData(raw, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
        return request;
    }

    /// <summary>Send a signed request off the main thread. Throws with the server's message if it refuses.</summary>
    public static async Task<JsonElement> PostAsync(string op, object body)
    {
        using HttpRequestMessage request = Signed(op, body);
        using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(text);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(doc.RootElement.TryGetProperty("error", out var e)
                ? $"{(int)response.StatusCode}: {e.GetString()}" : $"{(int)response.StatusCode}");
        }
        return doc.RootElement.Clone();
    }

    /// <summary>The same, waiting for the answer: only at run start and Continue, which are loads anyway.</summary>
    public static JsonElement Post(string op, object body)
    {
        // Run on the thread pool so the wait can't deadlock on the game's synchronization context.
        return Task.Run(() => PostAsync(op, body)).GetAwaiter().GetResult();
    }

    // ---- The ranked run in progress ----

    /// <summary>The run the server registered for us (its seed), and the next seed number to ask for.</summary>
    public static string? Run;

    public static int NextK;

    /// <summary>A new ranked run: register it, and play the seed the server picked.</summary>
    public static string? Register()
    {
        try
        {
            JsonElement answer = Post("register", new { op = "register", nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) });
            Run = answer.GetProperty("run").GetString();
            NextK = 0;
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: registered run {Run} for account {Fingerprint} " +
                     $"(secret commitment {answer.GetProperty("commitment").GetString()})");
            return Run;
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] ranked: could not register a run ({e.Message}); this run will not count");
            return null;
        }
    }

    /// <summary>Continue: pick up the run's seed count from the server (the server's log is the record).</summary>
    public static void Resume(string run)
    {
        try
        {
            JsonElement answer = Post("status", new { op = "status", run });
            Run = run;
            NextK = answer.GetProperty("next").GetInt32();
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: resumed run {run} at seed {NextK}" +
                     (answer.GetProperty("active").GetBoolean() ? "" : " (the server says it is finished)"));
        }
        catch (Exception e)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] ranked: could not resume run {run} ({e.Message})");
            Run = run;
        }
    }

    /// <summary>The run ended: report the result. The server answers with the run's secret.</summary>
    public static void Finish(bool victory)
    {
        if (Run == null)
        {
            return;
        }
        string run = Run;
        int k = NextK;
        Run = null;
        _ = Task.Run(async () =>
        {
            try
            {
                JsonElement answer = await PostAsync("finish", new { op = "finish", run, k, result = victory ? "win" : "loss" });
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: run {run} finished ({(victory ? "win" : "loss")}, {k} seeds); " +
                         $"its secret is now public: {answer.GetProperty("secret").GetString()}");
            }
            catch (Exception e)
            {
                Log.Error($"[{ReplayRecorderMod.Id}] ranked: could not report the end of run {run} ({e.Message})");
            }
        });
    }
}

/// <summary>A ranked single-player run starts with registration; the server picks its seed.</summary>
[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class RegisterRankedRunPatch
{
    private static void Prefix(StartRunLobby __instance, ref string seed)
    {
        if (string.IsNullOrEmpty(InputSeeds.Server) || Traverse.Create(__instance).Field("_isBeginningRun").GetValue<bool>()
            || __instance.NetService.Type != NetGameType.Singleplayer)
        {
            return;
        }
        if (RankedAccount.Register() is { } run)
        {
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: playing the server's seed {run} instead of {seed}");
            seed = run;
        }
    }
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class FinishRankedRunPatch
{
    private static void Prefix(bool isVictory)
    {
        if (!string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active)
        {
            InputSeeds.Resolve("run end");
            RankedAccount.Finish(isVictory);
        }
    }
}
