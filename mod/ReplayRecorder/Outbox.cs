using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2Competitive.ReplayRecorder;

/// <summary>
/// Uploads to the ranked server (room recordings, saves, the run's result), kept on disk until the server takes them.
/// Each is a file in <c>ranked/outbox</c> next to the account key, sent strictly in order: a failure to reach the
/// server (or a server error) is retried with backoff, holding back everything after it; a refusal (4xx) is final,
/// since sending it again can't change the answer. What is left at a quit or crash goes out on the next launch, before
/// a new run is registered or a run continued.
/// </summary>
internal static class Outbox
{
    private static readonly object Gate = new();
    private static Task _sender = Task.CompletedTask;
    private static long _last;

    public static string Folder => Path.Combine(Path.GetDirectoryName(RankedAccount.KeyPath)!, "outbox");

    public static int PendingCount
    {
        get
        {
            lock (Gate)
            {
                return Pending().Length;
            }
        }
    }

    private static string[] Pending() =>
        Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToArray() : Array.Empty<string>();

    /// <summary>Queue a signed request. <paramref name="replaces"/>: drop queued ones of the same op it makes stale.</summary>
    public static void Add(string op, object body, Func<JsonElement, bool>? replaces = null)
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(body);
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            if (replaces != null)
            {
                // Not the head of the queue: it may be in flight.
                foreach (string f in Pending().Skip(1).Where(f => f.EndsWith($".{op}.json", StringComparison.Ordinal)))
                {
                    using JsonDocument queued = JsonDocument.Parse(File.ReadAllBytes(f));
                    if (replaces(queued.RootElement))
                    {
                        File.Delete(f);
                    }
                }
            }
            long seq = Math.Max(_last + 1, Pending().Select(f => long.TryParse(Path.GetFileName(f).Split('.')[0], out long n) ? n + 1 : 0)
                .DefaultIfEmpty(0).Max());
            _last = seq;
            string path = Path.Combine(Folder, $"{seq:D10}.{op}.json");
            File.WriteAllBytes(path + ".tmp", raw);
            File.Move(path + ".tmp", path);
        }
        Kick();
    }

    /// <summary>Start sending, if anything is queued and nothing is sending.</summary>
    public static void Kick()
    {
        if (string.IsNullOrEmpty(RankedMode.Address))
        {
            return;
        }
        lock (Gate)
        {
            if (_sender.IsCompleted && Pending().Length > 0)
            {
                _sender = Task.Run(SendAll);
            }
        }
    }

    /// <summary>Wait until everything queued has been sent. False if that took longer than <paramref name="timeout"/>.</summary>
    public static bool Drain(TimeSpan timeout)
    {
        Kick();
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            Task sender;
            lock (Gate)
            {
                if (Pending().Length == 0)
                {
                    return true;
                }
                sender = _sender;
            }
            TimeSpan left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                Log.Warn($"[{ReplayRecorderMod.Id}] ranked: {Pending().Length} upload(s) still waiting for the server");
                return false;
            }
            sender.Wait(left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200));
            Kick();
        }
    }

    private static async Task SendAll()
    {
        var backoff = TimeSpan.FromSeconds(0.5);
        while (true)
        {
            string? head;
            lock (Gate)
            {
                head = Pending().FirstOrDefault();
            }
            if (head == null)
            {
                return;
            }
            string op = Path.GetFileName(head).Split('.')[1];
            byte[] raw;
            try
            {
                raw = await File.ReadAllBytesAsync(head).ConfigureAwait(false);
            }
            catch (IOException)
            {
                continue; // replaced while we looked
            }
            (int status, string text) answer;
            try
            {
                answer = await RankedAccount.SendAsync(op, raw).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                answer = (0, e.Message);
            }
            if (answer.status is >= 200 and < 300 || answer.status is >= 400 and < 500)
            {
                Sent(op, raw, answer.status, answer.text);
                lock (Gate)
                {
                    File.Delete(head);
                }
                backoff = TimeSpan.FromSeconds(0.5);
                continue;
            }
            Log.Warn($"[{ReplayRecorderMod.Id}] ranked: {op} upload failed ({(answer.status == 0 ? answer.text : answer.status.ToString())}), " +
                     $"retrying in {backoff.TotalSeconds:0.#} s");
            await Task.Delay(backoff).ConfigureAwait(false);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 10));
        }
    }

    private static void Sent(string op, byte[] raw, int status, string text)
    {
        using JsonDocument body = JsonDocument.Parse(raw);
        string run = body.RootElement.TryGetProperty("run", out var r) ? r.GetString() ?? "?" : "?";
        if (status >= 400)
        {
            Log.Error($"[{ReplayRecorderMod.Id}] ranked: the server refused the {op} upload for run {run} ({status}: {text})");
        }
        else if (op == "abandon")
        {
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: run {run} recorded as an abandoned loss");
        }
        else if (op == "finish")
        {
            using JsonDocument answer = JsonDocument.Parse(text);
            Log.Info($"[{ReplayRecorderMod.Id}] ranked: run {run} finished ({body.RootElement.GetProperty("result").GetString()}, " +
                     $"{body.RootElement.GetProperty("k").GetInt32()} seeds); its secret is now public: " +
                     answer.RootElement.GetProperty("secret").GetString());
        }
    }
}
