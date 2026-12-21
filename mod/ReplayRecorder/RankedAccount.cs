using System;
using System.Collections.Generic;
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
        // After every upload queued before it (the run's last segments), so the server has the whole run.
        ServerSaves.Enqueue(async () =>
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
    private static void Prefix()
    {
        if (!string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active)
        {
            InputSeeds.Resolve("run end");
        }
    }

    // After the recorder archives (and queues the upload of) the last segment and the end state.
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(bool isVictory)
    {
        if (!string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active)
        {
            RankedAccount.Finish(isVictory);
        }
    }
}

/// <summary>
/// The server keeps each ranked run's latest save: the game uploads every save as it writes it, in order, and
/// Continue loads the server's copy. The local save file is only a cache, so editing it changes nothing.
/// </summary>
internal static class ServerSaves
{
    private static Task _uploads = Task.CompletedTask;
    private static readonly object QueueGate = new();

    /// <summary>Runs <paramref name="send"/> after everything queued before it: the server sees uploads in order.</summary>
    public static void Enqueue(Func<Task> send)
    {
        lock (QueueGate)
        {
            _uploads = _uploads.ContinueWith(_ => send()).Unwrap();
        }
    }

    /// <summary>
    /// Sends a room's recording (the replay and its sidecars) so the server can verify the run itself once it ends.
    /// </summary>
    public static void UploadSegment(string mcrPath)
    {
        if (!Active || RankedAccount.Run is not { } run)
        {
            return;
        }
        var files = new Dictionary<string, string>();
        foreach (string path in new[] { mcrPath, mcrPath + ".inputs.json", mcrPath + ".events.json" })
        {
            if (File.Exists(path))
            {
                files[Path.GetFileName(path)] = Convert.ToBase64String(File.ReadAllBytes(path));
            }
        }
        string name = Path.GetFileName(mcrPath);
        Enqueue(async () =>
        {
            try
            {
                await RankedAccount.PostAsync("segment", new { op = "segment", run, name, files });
            }
            catch (Exception e)
            {
                Log.Error($"[{ReplayRecorderMod.Id}] ranked: could not upload {name} ({e.Message})");
            }
        });
    }

    public static bool Active => !string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active;

    public static void Upload(MegaCrit.Sts2.Core.Saves.SerializableRun save)
    {
        if (RankedAccount.Run is not { } run)
        {
            return;
        }
        // Resolve first, so the seed count the save is tagged with includes every input before it.
        InputSeeds.Resolve("save");
        int k = RankedAccount.NextK;
        string json = JsonSerializer.Serialize(save,
            MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.GetTypeInfo<MegaCrit.Sts2.Core.Saves.SerializableRun>());
        Enqueue(async () =>
        {
            try
            {
                await RankedAccount.PostAsync("save", new { op = "save", run, k, save = json });
            }
            catch (Exception e)
            {
                Log.Error($"[{ReplayRecorderMod.Id}] ranked: could not upload the save at seed {k} ({e.Message})");
            }
        });
    }

    /// <summary>Continue: the account's active run as the server has it, or null if the server has none.</summary>
    public static MegaCrit.Sts2.Core.Saves.SerializableRun? Load(out string? why)
    {
        // A save written just before (save and quit) must reach the server before it is read back.
        _uploads.Wait(TimeSpan.FromSeconds(10));
        try
        {
            JsonElement answer = RankedAccount.Post("load", new { op = "load" });
            why = null;
            return JsonSerializer.Deserialize(answer.GetProperty("save").GetString()!,
                MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.GetTypeInfo<MegaCrit.Sts2.Core.Saves.SerializableRun>());
        }
        catch (Exception e)
        {
            why = e.Message;
            return null;
        }
    }
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager), nameof(MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.SaveRun),
    new[] { typeof(MegaCrit.Sts2.Core.Saves.SerializableRun), typeof(bool) })]
internal static class UploadSavePatch
{
    private static void Prefix(MegaCrit.Sts2.Core.Saves.SerializableRun save, bool isMultiplayer)
    {
        if (ServerSaves.Active && !isMultiplayer)
        {
            ServerSaves.Upload(save);
        }
    }
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager), nameof(MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.LoadRunSave))]
internal static class LoadServerSavePatch
{
    private static void Postfix(ref MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun> __result)
    {
        if (!ServerSaves.Active)
        {
            return;
        }
        var typeInfo = MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.GetTypeInfo<MegaCrit.Sts2.Core.Saves.SerializableRun>();
        if (ServerSaves.Load(out string? why) is not { } fromServer)
        {
            // No active run on the server: a local save is stale (a finished run) and can't be continued.
            if (__result.Success)
            {
                Log.Info($"[{ReplayRecorderMod.Id}] ranked: ignoring the local save, the server has no run to continue ({why})");
            }
            __result = new MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun>(
                MegaCrit.Sts2.Core.Saves.ReadSaveStatus.FileNotFound);
            return;
        }
        bool same = __result.Success && __result.SaveData != null
                    && JsonSerializer.Serialize(__result.SaveData, typeInfo) == JsonSerializer.Serialize(fromServer, typeInfo);
        Log.Info($"[{ReplayRecorderMod.Id}] ranked: continuing from the server's save" +
                 (same ? " (the local save matches it)" : __result.Success ? " (the local save DIFFERS; it is ignored)" : " (no local save)"));
        __result = new MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun>(fromServer);
    }
}
