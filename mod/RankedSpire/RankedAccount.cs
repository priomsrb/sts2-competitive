using System;
using System.Linq;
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

namespace Sts2Competitive.RankedSpire;

/// <summary>
/// The player's ranked account: a key pair made quietly on first launch (no login). The public key is the account;
/// the private key stays in the game's user folder and signs every request to the ranked server, so nobody else can
/// register runs, ask for seeds or report results for this account.
/// </summary>
internal static class RankedAccount
{
    private static readonly Dictionary<string, ECDsa> Keys = new();
    private static readonly object FolderGate = new();
    private static string? _folder;

    // One spelling of each folder (the game gives forward slashes): senders and keys are looked up by it.
    private static string Root => Path.GetFullPath(Path.Combine(Godot.OS.GetUserDataDir(), "ranked"));

    /// <summary>
    /// Where the current game profile's ranked account lives: its key, its uploads, its ranked switch and the note that
    /// its saved run is unranked. Each profile is its own account, with its own name, record and run. The folder is
    /// outside the game's profile folder on purpose: deleting a profile must not wipe a bad record, so a new profile
    /// in the same slot keeps the account.
    /// </summary>
    public static string Folder
    {
        get
        {
            if (CommandLineHelperValue("ranked-key") is { } given)
            {
                return Path.GetDirectoryName(Path.GetFullPath(given))!;
            }
            lock (FolderGate)
            {
                return _folder ??= FindFolder();
            }
        }
    }

    /// <summary>Every account folder on this computer that has a key.</summary>
    public static IEnumerable<string> AllFolders() => CommandLineHelperValue("ranked-key") != null || !Directory.Exists(Root)
        ? new[] { Folder }
        : Directory.GetFiles(Root, "account.pem", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!).ToArray();

    private static string FindFolder()
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        string player = MegaCrit.Sts2.Core.Saves.UserDataPathProvider.GetAccountScopedBasePath(null)["user://".Length..];
        string folder = Path.Combine(Root, player.Replace('/', Path.DirectorySeparatorChar), $"profile{saves.CurrentProfileId}");
        Directory.CreateDirectory(folder);
        // Before accounts were per profile there was one for all of them: it goes to the profile in use. The key moves
        // last, so a move cut short is finished next time.
        if (!File.Exists(Path.Combine(Root, "account.pem")))
        {
            return folder;
        }
        try
        {
            if (Directory.Exists(Path.Combine(Root, "outbox")) && !Directory.Exists(Path.Combine(folder, "outbox")))
            {
                Directory.Move(Path.Combine(Root, "outbox"), Path.Combine(folder, "outbox"));
            }
            foreach (string name in new[] { "unranked-run", "ranked-off", "account.pem" })
            {
                if (File.Exists(Path.Combine(Root, name)) && !File.Exists(Path.Combine(folder, name)))
                {
                    File.Move(Path.Combine(Root, name), Path.Combine(folder, name));
                }
            }
            Log.Info($"[{RankedSpireMod.Id}] ranked: the account now belongs to profile {saves.CurrentProfileId}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never start a new account because of this: use the old folder until it can be moved.
            Log.Error($"[{RankedSpireMod.Id}] ranked: can't move the account to its profile ({e.Message})");
            return Root;
        }
        return folder;
    }

    /// <summary>The player switched (or the game first read) the profile: from here on it's another account.</summary>
    public static void ProfileChanged()
    {
        lock (FolderGate)
        {
            _folder = null;
        }
        Run = null;
        ServerSaves.Forget();
        RankedMenu.Forget();
        RankedProfile.Forget();
    }

    private static string? CommandLineHelperValue(string name) => MegaCrit.Sts2.Core.Helpers.CommandLineHelper.GetValue(name);

    private static ECDsa Key => KeyOf(Folder);

    private static ECDsa KeyOf(string folder)
    {
        lock (Keys)
        {
            if (Keys.TryGetValue(folder, out ECDsa? known))
            {
                return known;
            }
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string path = CommandLineHelperValue("ranked-key") ?? Path.Combine(folder, "account.pem");
            if (File.Exists(path))
            {
                key.ImportFromPem(File.ReadAllText(path));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
                Log.Info($"[{RankedSpireMod.Id}] ranked: made a new account key");
            }
            Keys[folder] = key;
            Log.Info($"[{RankedSpireMod.Id}] ranked: account {FingerprintOf(key)}");
            return key;
        }
    }

    /// <summary>The short form shown next to a display name (the server shows the same).</summary>
    public static string Fingerprint => FingerprintOf(Key);

    private static string FingerprintOf(ECDsa key) =>
        Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..12].ToLowerInvariant();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static HttpRequestMessage Signed(string op, byte[] raw, string? folder)
    {
        ECDsa key = KeyOf(folder ?? Folder);
        string id;
        byte[] signature;
        lock (key)
        {
            id = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            signature = key.SignData(raw, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        var request = new HttpRequestMessage(HttpMethod.Post, RankedMode.Address!.TrimEnd('/') + "/" + op)
        {
            Content = new ByteArrayContent(raw),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-Account", id);
        request.Headers.Add("X-Signature", Convert.ToBase64String(signature));
        return request;
    }

    /// <summary>Send a signed request off the main thread. Throws with the server's message if it refuses.</summary>
    public static async Task<JsonElement> PostAsync(string op, object body, string? folder = null)
    {
        var (status, text) = await SendAsync(op, JsonSerializer.SerializeToUtf8Bytes(body), folder: folder).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(text);
        if (status is < 200 or >= 300)
        {
            throw new InvalidOperationException(doc.RootElement.TryGetProperty("error", out var e) ? $"{status}: {e.GetString()}" : $"{status}");
        }
        return doc.RootElement.Clone();
    }

    /// <summary>Send an already-serialized body: the status code and the answer's text. Throws if the server can't be reached.</summary>
    public static async Task<(int status, string text)> SendAsync(string op, byte[] raw, System.Threading.CancellationToken stop = default,
        string? folder = null)
    {
        using HttpRequestMessage request = Signed(op, raw, folder);
        using HttpResponseMessage response = await Http.SendAsync(request, stop).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
        if (!text.StartsWith('{'))
        {
            // Our server always answers with a JSON object. This is someone on the way: Cloudflare (a 404 page while it
            // spreads a new version, say) or a hotel's Wi-Fi login. So the server wasn't reached, whatever the code says.
            throw new HttpRequestException($"{(int)response.StatusCode}, not from the ranked server: {text[..Math.Min(text.Length, 80)]}");
        }
        return ((int)response.StatusCode, text);
    }

    /// <summary>The same, waiting for the answer: only at run start and Continue, which are loads anyway.</summary>
    public static JsonElement Post(string op, object body, string? folder = null)
    {
        // Run on the thread pool so the wait can't deadlock on the game's synchronization context.
        return Task.Run(() => PostAsync(op, body, folder)).GetAwaiter().GetResult();
    }

    // ---- The ranked run in progress ----

    /// <summary>The run the server registered for us (its seed), and the next seed number to ask for.</summary>
    public static string? Run;

    public static int NextK;

    /// <summary>The rules the server registered the run under (see <see cref="InputSeeds.Rules"/>); 1 if it doesn't say.</summary>
    public static int Rules = 1;

    public static void TakeRules(JsonElement answer) =>
        Rules = answer.TryGetProperty("rules", out var r) ? r.GetInt32() : 1;

    /// <summary>The server turned the last registration down because of this game version.</summary>
    public static bool WrongGame;

    /// <summary>The server turned the last registration down because this mod is too old.</summary>
    public static bool ModTooOld;

    /// <summary>
    /// A new ranked run: register it, with the settings that decide which boards it counts on, and play the seed the server picked. Null if that failed, with
    /// <paramref name="activeRun"/> if the reason is another run in progress. Waits; call it off the main thread.
    /// </summary>
    public static string? Register(object settings, out string? activeRun)
    {
        activeRun = null;
        if (!Outbox.Drain(TimeSpan.FromSeconds(10)))
        {
            Log.Error($"[{RankedSpireMod.Id}] ranked: the last run's uploads haven't reached the server");
            return null;
        }
        try
        {
            JsonElement answer = Post("register", new
            {
                op = "register", nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), rules = InputSeeds.CurrentRules,
                version = Compatibility.BuiltFor, mod = Updates.Mine, settings,
            });
            Run = answer.GetProperty("run").GetString();
            NextK = 0;
            TakeRules(answer);
            Log.Info($"[{RankedSpireMod.Id}] ranked: registered run {Run} for account {Fingerprint} " +
                     $"(secret commitment {answer.GetProperty("commitment").GetString()})");
            return Run;
        }
        catch (Exception e)
        {
            var active = System.Text.RegularExpressions.Regex.Match(e.Message, @"^409: .*active run \((\w+)\)");
            activeRun = active.Success ? active.Groups[1].Value : null;
            ModTooOld = e.Message.StartsWith("426") && e.Message.Contains("update the mod");
            WrongGame = e.Message.StartsWith("426") && !ModTooOld;
            Log.Error($"[{RankedSpireMod.Id}] ranked: could not register a run ({e.Message})");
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
            TakeRules(answer);
            Log.Info($"[{RankedSpireMod.Id}] ranked: resumed run {run} at seed {NextK}" +
                     (answer.GetProperty("active").GetBoolean() ? "" : " (the server says it is finished)"));
        }
        catch (Exception e)
        {
            // The menu loaded the run a moment ago, with every seed given out since its save: the next number follows.
            Run = run;
            NextK = ServerSaves.LoadedSeed.k + 1 + ServerSaves.LoadedSince.Count;
            Log.Warn($"[{RankedSpireMod.Id}] ranked: could not ask for the state of run {run} ({e.Message}); going on from seed {NextK}");
        }
    }

    /// <summary>
    /// The player abandoned the run (in the run, or from the main menu): it counts as a loss. The server doesn't
    /// verify it, since a loss can only hurt the player's record.
    /// </summary>
    public static void Abandon(string run)
    {
        if (Run == run)
        {
            Run = null;
        }
        Log.Info($"[{RankedSpireMod.Id}] ranked: run {run} abandoned, reporting it as a loss");
        Outbox.Add("abandon", new { op = "abandon", run });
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
        Outbox.Add("finish", new { op = "finish", run, k, result = victory ? "win" : "loss" });
    }
}

[HarmonyPatch]
internal static class ProfileChangedPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() => new[]
    {
        nameof(MegaCrit.Sts2.Core.Saves.SaveManager.InitProfileId), nameof(MegaCrit.Sts2.Core.Saves.SaveManager.SwitchProfileId),
    }.Select(name => (System.Reflection.MethodBase)AccessTools.Method(typeof(MegaCrit.Sts2.Core.Saves.SaveManager), name));

    private static void Postfix() => RankedAccount.ProfileChanged();
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
internal static class FinishRankedRunPatch
{
    /// <param name="__state">The run had already ended: the game ignores a second end, and so does this.</param>
    private static void Prefix(RunManager __instance, out bool __state)
    {
        __state = __instance.HasRunEnded;
        if (!string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active)
        {
            if (RunManager.Instance.IsAbandoned)
            {
                InputSeeds.StopWaiting(); // a loss either way: don't wait for a server that may be out of reach
            }
            InputSeeds.Resolve("run end");
        }
    }

    // After the recorder archives (and queues the upload of) the last segment and the end state.
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(RunManager __instance, bool isVictory, bool __state)
    {
        if (!__state && !string.IsNullOrEmpty(InputSeeds.Server) && !ReplayCheck.Active)
        {
            if (__instance.IsAbandoned && RankedAccount.Run is { } run)
            {
                RankedAccount.Abandon(run);
            }
            else
            {
                RankedAccount.Finish(isVictory);
            }
        }
    }
}

/// <summary>
/// The server keeps each ranked run's latest save: the game uploads every save as it writes it, in order, and
/// Continue loads the server's copy. The local save file is only a cache, so editing it changes nothing.
/// </summary>
internal static class ServerSaves
{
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
        Outbox.Add("segment", new { op = "segment", run, name = Path.GetFileName(mcrPath), files });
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
        // Tagged with the seed in effect (the server continues from seed k - 1). That is the last one drawn, except
        // after Continue: the game saves again on loading, still at the seed the save was written under, while seeds
        // drawn later in the quit room are ahead of it. Tagging those would move the save point past them, and a
        // second quit in that room would come back to a room rolled from a different seed.
        int k = InputSeeds.CurrentK + 1;
        string json = JsonSerializer.Serialize(save,
            MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.GetTypeInfo<MegaCrit.Sts2.Core.Saves.SerializableRun>());
        // A newer save makes the run's queued ones stale: only the latest matters.
        Outbox.Add("save", new { op = "save", run, k, save = json }, queued => queued.GetProperty("run").GetString() == run);
    }

    /// <summary>What the server says about continuing.</summary>
    public enum Answer { Found, NoRun, Unreachable }

    /// <summary>Asking only reads, so a request that got lost on the way is sent again before giving up.</summary>
    private static JsonElement Load(string folder)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return RankedAccount.Post("load", new { op = "load" }, folder);
            }
            catch (System.Net.Http.HttpRequestException e) when (attempt < 3)
            {
                Log.Info($"[{RankedSpireMod.Id}] ranked: asking for the run again ({e.GetBaseException().Message})");
                System.Threading.Thread.Sleep(300);
            }
        }
    }

    /// <summary>
    /// Continue: the account's active run as the server has it. Blocks (up to about 25 s if the server is down), so
    /// the main menu calls it off the main thread.
    /// </summary>
    public static Answer Check(out MegaCrit.Sts2.Core.Saves.SerializableRun? save, out string why)
    {
        // One at a time: the menu can start a check while Continue makes another (or the first still waits for a server
        // that is out of reach), and both would send the room's unsent inputs and note their seeds twice.
        lock (Checking)
        {
            return CheckOnce(out save, out why);
        }
    }

    private static readonly object Checking = new();

    private static Answer CheckOnce(out MegaCrit.Sts2.Core.Saves.SerializableRun? save, out string why)
    {
        save = null;
        // The account asked about: the player can switch profile while the answer is on its way.
        string folder = RankedAccount.Folder;
        // A save written just before (save and quit) must reach the server before it is read back: continuing from
        // an older copy would replay differently from the recording.
        if (!Outbox.Drain(TimeSpan.FromSeconds(15)))
        {
            why = "the run's latest uploads haven't reached the server yet";
            return Answer.Unreachable;
        }
        try
        {
            JsonElement answer = Load(folder);
            if (folder != RankedAccount.Folder)
            {
                why = "the profile was switched";
                return Answer.Unreachable;
            }
            save = JsonSerializer.Deserialize(answer.GetProperty("save").GetString()!,
                MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.GetTypeInfo<MegaCrit.Sts2.Core.Saves.SerializableRun>());
            RankedAccount.TakeRules(answer);
            // The seed the save was written under (number k - 1), for Continue to resume from.
            int k = answer.GetProperty("k").GetInt32();
            LoadedSeed = answer.TryGetProperty("seedAtSave", out var s) && s.ValueKind == JsonValueKind.String
                ? (k - 1, Convert.ToUInt64(s.GetString(), 16)) : (-1, 0UL);
            // The seeds given out since, for resuming a fight quit midway, and the room as last sent.
            LoadedSince = answer.TryGetProperty("since", out var since)
                ? since.EnumerateArray().Select(e => (e.GetProperty("k").GetInt32(), Convert.ToUInt64(e.GetProperty("seed").GetString(), 16),
                    e.GetProperty("input").GetString())).ToList()
                : new();
            LastSegment = answer.TryGetProperty("lastSegment", out var seg)
                ? (seg.GetProperty("name").GetString()!, seg.GetProperty("files").EnumerateObject()
                    .ToDictionary(f => f.Name, f => Convert.FromBase64String(f.Value.GetString()!)))
                : null;
            LoadedRun = answer.GetProperty("run").GetString()!;
            SendUnsent(LoadedRun, folder);
            why = "";
            return Answer.Found;
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("404", StringComparison.Ordinal))
        {
            why = e.Message;
            return Answer.NoRun;
        }
        catch (Exception e)
        {
            why = e is AggregateException { InnerException: { } inner } ? inner.Message : e.Message;
            return Answer.Unreachable;
        }
    }

    /// <summary>
    /// The room quit in may hold inputs whose seed requests never got through (quit during an outage). Their numbers are
    /// in its recording, so no other input may take them: ask for them now, before the run goes on.
    /// </summary>
    private static void SendUnsent(string run, string folder)
    {
        var (loaded, since) = (LoadedSeed, LoadedSince);
        if (LastSegment is not { } seg || !seg.files.TryGetValue(seg.name + ".inputs.json", out byte[]? json))
        {
            return;
        }
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("unsent", out var unsent))
        {
            return;
        }
        foreach (var (k, input) in unsent.EnumerateArray().Select(u => (u.GetProperty("K").GetInt32(), u.GetProperty("Input").GetString()!)))
        {
            if (k != loaded.k + 1 + since.Count)
            {
                continue; // it had reached the server: its seed came with the save
            }
            JsonElement answer = RankedAccount.Post("seed", new { op = "seed", run, k, input }, folder);
            since.Add((k, Convert.ToUInt64(answer.GetProperty("seed").GetString(), 16), input));
            Log.Info($"[{RankedSpireMod.Id}] ranked: sent input {k}, made just before quitting");
        }
    }

    /// <summary>The run the values below are about.</summary>
    public static string? LoadedRun;

    /// <summary>The number of the last recording the server had of this run when it was loaded, or 0.</summary>
    public static int LastSegmentNumber(string run) =>
        run == LoadedRun && LastSegment is { } seg && int.TryParse(seg.name.Split('_')[0], out int n) ? n : 0;

    public static void Forget()
    {
        Checked = null;
        LoadedRun = null;
        LoadedSeed = (-1, 0UL);
        LoadedSince = new();
        LastSegment = null;
    }

    /// <summary>The seed number and seed in effect when the server's save was written.</summary>
    public static (int k, ulong seed) LoadedSeed = (-1, 0UL);

    /// <summary>Every seed the server handed out after that save, with the inputs it logged for each.</summary>
    public static List<(int k, ulong seed, string? input)> LoadedSince = new();

    /// <summary>The run's latest room recording as the server has it (name, files).</summary>
    public static (string name, Dictionary<string, byte[]> files)? LastSegment;

    /// <summary>A check the main menu made in the background, waiting for the menu's next LoadRunSave.</summary>
    public static (Answer answer, MegaCrit.Sts2.Core.Saves.SerializableRun? save, string why)? Checked;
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
        InputSeeds.NoteSaved();
        if (!ReplayCheck.Active && !isMultiplayer)
        {
            RunLog.NoteSaved(save);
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
        ServerSaves.Answer answer;
        MegaCrit.Sts2.Core.Saves.SerializableRun? fromServer;
        string why;
        if (RankedMenu.Refreshing)
        {
            // The main menu: never wait on the server here. Use the background check's answer, or report nothing
            // to continue until it arrives (the menu shows that it is checking).
            if (ServerSaves.Checked is not { } done)
            {
                __result = new MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun>(
                    MegaCrit.Sts2.Core.Saves.ReadSaveStatus.FileNotFound);
                return;
            }
            (answer, fromServer, why) = done;
        }
        else
        {
            answer = ServerSaves.Check(out fromServer, out why);
        }
        if (answer != ServerSaves.Answer.Found || fromServer == null)
        {
            // No active run on the server: a local save is stale (a finished run) and can't be continued.
            if (__result.Success)
            {
                Log.Info($"[{RankedSpireMod.Id}] ranked: not continuing the local save: " + (answer == ServerSaves.Answer.NoRun
                    ? $"the server has no run to continue ({why})" : $"the server can't be reached ({why})"));
            }
            __result = new MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun>(
                MegaCrit.Sts2.Core.Saves.ReadSaveStatus.FileNotFound);
            return;
        }
        bool same = __result.Success && __result.SaveData != null
                    && JsonSerializer.Serialize(__result.SaveData, typeInfo) == JsonSerializer.Serialize(fromServer, typeInfo);
        Log.Info($"[{RankedSpireMod.Id}] ranked: continuing from the server's save" +
                 (same ? " (the local save matches it)" : __result.Success ? " (the local save DIFFERS; it is ignored)" : " (no local save)"));
        __result = new MegaCrit.Sts2.Core.Saves.ReadSaveResult<MegaCrit.Sts2.Core.Saves.SerializableRun>(fromServer);
    }
}
