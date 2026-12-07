using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Nebula
{
    /// <summary>What a claim on a shared-cache key came to (<see cref="NebulaSharedCache.ClaimAsync"/>).</summary>
    public enum SharedCacheClaimStatus
    {
        /// <summary>The cache cannot coordinate work (no cache, a backend without claims, or a failed request): compute the data yourself.</summary>
        Unsupported = 0,
        /// <summary>This process holds the claim: compute the data and store it (<see cref="NebulaSharedCache.PutAsync"/>, which ends the claim), or release it.</summary>
        Granted = 1,
        /// <summary>Another process holds the claim and is computing the data: wait for it to be stored.</summary>
        Held = 2,
        /// <summary>The key is already stored: read it.</summary>
        Stored = 3,
    }

    /// <summary>
    /// The answer to a claim on a shared-cache key: who is computing the data, and for how much longer the claim runs. A claim is an in-flight
    /// marker, not a lock: it expires by itself (<see cref="RemainingSeconds"/>) unless its owner renews it, and it ends when the key is stored.
    /// </summary>
    public readonly struct SharedCacheClaim
    {
        public readonly SharedCacheClaimStatus Status;
        /// <summary>Who holds the claim (a worker id), when <see cref="Status"/> is <see cref="SharedCacheClaimStatus.Granted"/> or <see cref="SharedCacheClaimStatus.Held"/>.</summary>
        public readonly string Owner;
        /// <summary>Seconds until the claim expires unless its owner renews it.</summary>
        public readonly float RemainingSeconds;

        public SharedCacheClaim(SharedCacheClaimStatus status, string owner, float remainingSeconds)
        {
            Status = status;
            Owner = owner ?? "";
            RemainingSeconds = remainingSeconds;
        }

        public static SharedCacheClaim Unsupported => new SharedCacheClaim(SharedCacheClaimStatus.Unsupported, "", 0f);
        public static SharedCacheClaim Stored => new SharedCacheClaim(SharedCacheClaimStatus.Stored, "", 0f);

        public override string ToString() => Status == SharedCacheClaimStatus.Granted || Status == SharedCacheClaimStatus.Held
            ? $"{Status} by {Owner}, {RemainingSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s left"
            : Status.ToString();
    }

    /// <summary>
    /// The claims on shared-cache keys one store has handed out: which process is computing which key, and until when. Thread-safe; the
    /// orchestrator's <see cref="SharedCacheHost"/> keeps one for the workers of a mesh, and a <see cref="LocalSharedCacheClient"/> keeps one for
    /// its process. Claims live in memory only: an orchestrator that restarts forgets them, and a worker waiting on one then claims the key itself.
    /// </summary>
    public sealed class SharedCacheClaims
    {
        /// <summary>The longest a claim may run before its owner renews it, in seconds. Longer requests are clamped.</summary>
        public const float MaxClaimSeconds = 600f;

        private struct Entry
        {
            public string Owner;
            public long DeadlineMs;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, Entry> _claims = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<long> _nowMs;

        public SharedCacheClaims() { _nowMs = () => _clock.ElapsedMilliseconds; }

        /// <summary>Tests: a claim table on a clock of their own, in milliseconds.</summary>
        public SharedCacheClaims(Func<long> nowMs) { _nowMs = nowMs ?? throw new ArgumentNullException(nameof(nowMs)); }

        /// <summary>
        /// Claim <paramref name="key"/> for <paramref name="owner"/> for <paramref name="seconds"/> (clamped to <see cref="MaxClaimSeconds"/>):
        /// granted when nobody holds it, when the claim there has expired, or when <paramref name="owner"/> already holds it (which renews it);
        /// otherwise the holder and its time left. <paramref name="stored"/>, when given and true, answers <see cref="SharedCacheClaimStatus.Stored"/>
        /// without claiming. Zero or fewer seconds releases <paramref name="owner"/>'s claim instead (<see cref="Release"/>).
        /// </summary>
        public SharedCacheClaim TryClaim(string key, string owner, float seconds, Func<bool> stored = null)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(owner)) return SharedCacheClaim.Unsupported;
            if (!(seconds > 0f)) { Release(key, owner); return SharedCacheClaim.Unsupported; }
            seconds = Math.Min(seconds, MaxClaimSeconds);
            // A claim held by someone else is answered from memory, so a waiter that asks four times a second costs the store nothing; the
            // store is asked only when the claim is free, which is also when a stored key has just ended it.
            if (TryHeld(key, owner, out var answer)) return answer;
            if (stored != null && stored()) { Completed(key); return SharedCacheClaim.Stored; }
            lock (_gate)
            {
                long now = _nowMs();
                if (_claims.TryGetValue(key, out var held) && held.DeadlineMs > now && held.Owner != owner)
                    return new SharedCacheClaim(SharedCacheClaimStatus.Held, held.Owner, (held.DeadlineMs - now) / 1000f);
                _claims[key] = new Entry { Owner = owner, DeadlineMs = now + (long)(seconds * 1000f) };
                if (_claims.Count > 256) Sweep(now);
                return new SharedCacheClaim(SharedCacheClaimStatus.Granted, owner, seconds);
            }
        }

        private bool TryHeld(string key, string owner, out SharedCacheClaim answer)
        {
            lock (_gate)
            {
                long now = _nowMs();
                if (_claims.TryGetValue(key, out var held) && held.DeadlineMs > now && held.Owner != owner)
                {
                    answer = new SharedCacheClaim(SharedCacheClaimStatus.Held, held.Owner, (held.DeadlineMs - now) / 1000f);
                    return true;
                }
            }
            answer = default;
            return false;
        }

        /// <summary>Drop <paramref name="owner"/>'s claim on <paramref name="key"/> (it gave up without storing). Another owner's claim is left alone.</summary>
        public void Release(string key, string owner)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_gate)
                if (_claims.TryGetValue(key, out var held) && held.Owner == owner) _claims.Remove(key);
        }

        /// <summary>The key was stored: whoever claimed it is done.</summary>
        public void Completed(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_gate) _claims.Remove(key);
        }

        /// <summary>
        /// Drop every claim <paramref name="owner"/> holds: the orchestrator calls this when it declares a worker dead, so a worker waiting on one
        /// of them claims the key at its next poll instead of waiting the claim out. Returns how many were dropped.
        /// </summary>
        public int ReleaseAllOf(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            lock (_gate)
            {
                List<string> mine = null;
                foreach (var kv in _claims) if (kv.Value.Owner == owner) (mine ??= new List<string>()).Add(kv.Key);
                if (mine == null) return 0;
                foreach (var k in mine) _claims.Remove(k);
                return mine.Count;
            }
        }

        /// <summary>Claims that have not expired.</summary>
        public int Count
        {
            get
            {
                lock (_gate)
                {
                    long now = _nowMs();
                    int n = 0;
                    foreach (var e in _claims.Values) if (e.DeadlineMs > now) n++;
                    return n;
                }
            }
        }

        private void Sweep(long now)
        {
            List<string> stale = null;
            foreach (var kv in _claims) if (kv.Value.DeadlineMs <= now) (stale ??= new List<string>()).Add(kv.Key);
            if (stale != null) foreach (var k in stale) _claims.Remove(k);
        }

        /// <summary>The claim answer as the orchestrator sends it: <c>{"state":"granted","owner":"w2","remainingMs":30000}</c>.</summary>
        internal static string ToJson(in SharedCacheClaim claim)
        {
            string state = claim.Status == SharedCacheClaimStatus.Granted ? "granted" : claim.Status == SharedCacheClaimStatus.Held ? "held" : claim.Status == SharedCacheClaimStatus.Stored ? "stored" : "unsupported";
            return "{\"ok\":true,\"state\":\"" + state + "\",\"owner\":" + JsonWriter.Quote(claim.Owner ?? "") + ",\"remainingMs\":"
                + ((long)(claim.RemainingSeconds * 1000f)).ToString(CultureInfo.InvariantCulture) + "}";
        }

        /// <summary>Read an answer written by <see cref="ToJson"/>; <see cref="SharedCacheClaim.Unsupported"/> for anything else.</summary>
        internal static SharedCacheClaim FromJson(string json)
        {
            if (string.IsNullOrEmpty(json) || !PersistenceJson.TryParseObject(json, out var o, out _)) return SharedCacheClaim.Unsupported;
            string state = PersistenceJson.GetString(o, "state") ?? "";
            string owner = PersistenceJson.GetString(o, "owner") ?? "";
            double ms = o.TryGetValue("remainingMs", out var v) ? (v is double d ? d : v is long l ? l : 0) : 0;
            switch (state)
            {
                case "granted": return new SharedCacheClaim(SharedCacheClaimStatus.Granted, owner, (float)(ms / 1000.0));
                case "held": return new SharedCacheClaim(SharedCacheClaimStatus.Held, owner, (float)(ms / 1000.0));
                case "stored": return SharedCacheClaim.Stored;
                default: return SharedCacheClaim.Unsupported;
            }
        }
    }

    /// <summary>
    /// A shared-cache client that can coordinate work between processes (<see cref="NebulaSharedCache.ClaimAsync"/>). Both of Nebula's clients
    /// implement it; a client of your own may, and without it every caller computes on a miss, as before claims existed.
    /// </summary>
    public interface ISharedCacheClaims
    {
        /// <summary>Who this process claims as: its worker id once the worker has one, else an id made for the process.</summary>
        string ClaimOwner { get; }

        /// <summary>Claim, or renew this process's claim on, <paramref name="key"/> for <paramref name="seconds"/>. Never throws; a failure is <see cref="SharedCacheClaimStatus.Unsupported"/>.</summary>
        Task<SharedCacheClaim> ClaimAsync(string key, float seconds, CancellationToken ct = default);

        /// <summary>Give up this process's claim on <paramref name="key"/> without storing anything. Never throws.</summary>
        Task ReleaseAsync(string key);
    }

    /// <summary>How <see cref="NebulaSharedCache.GetOrClaimAsync"/> waits on another process's work. Zero (the default) for any field takes its default.</summary>
    public struct SharedWorkOptions
    {
        /// <summary>Default <see cref="ClaimSeconds"/>: 30 s.</summary>
        public const float DefaultClaimSeconds = 30f;
        /// <summary>Default <see cref="MaxWaitSeconds"/>: 60 s.</summary>
        public const float DefaultMaxWaitSeconds = 60f;
        /// <summary>Default <see cref="PollSeconds"/>: 0.25 s.</summary>
        public const float DefaultPollSeconds = 0.25f;

        /// <summary>How long a claim this process takes runs before it expires unless renewed: at least as long as the work usually takes.</summary>
        public float ClaimSeconds;
        /// <summary>The longest this process waits on another's claim before it computes the data itself anyway.</summary>
        public float MaxWaitSeconds;
        /// <summary>How often a waiter asks whether the data is stored, or the claim gone.</summary>
        public float PollSeconds;

        internal float Claim => ClaimSeconds > 0f ? ClaimSeconds : DefaultClaimSeconds;
        internal float MaxWait => MaxWaitSeconds > 0f ? MaxWaitSeconds : DefaultMaxWaitSeconds;
        internal float Poll => PollSeconds > 0f ? PollSeconds : DefaultPollSeconds;
    }

    /// <summary>How a <see cref="NebulaSharedCache.GetOrClaimAsync"/> came out.</summary>
    public enum SharedWorkOutcome
    {
        /// <summary>The key was stored when asked: <see cref="SharedWork.Bytes"/> holds it.</summary>
        Hit = 0,
        /// <summary>Another process was computing it; this one waited, and <see cref="SharedWork.Bytes"/> holds what it stored.</summary>
        HitAfterWait = 1,
        /// <summary>Nobody was computing it: this process holds the claim and computes it.</summary>
        Claimed = 2,
        /// <summary>Another process was computing it and its claim ran out, or its worker was declared dead, before it stored anything: this process took the claim over and computes it.</summary>
        TookOver = 3,
        /// <summary>Another process was still computing it after <see cref="SharedWorkOptions.MaxWaitSeconds"/>: this process computes it too, without a claim.</summary>
        TimedOut = 4,
        /// <summary>The cache cannot coordinate (none, a backend without claims, a failed request) or the call was cancelled: compute it, as on any miss.</summary>
        Uncoordinated = 5,
    }

    /// <summary>The result of <see cref="NebulaSharedCache.GetOrClaimAsync"/>: the stored bytes, or the instruction to compute them.</summary>
    public readonly struct SharedWork
    {
        public readonly SharedWorkOutcome Outcome;
        /// <summary>The stored object on a hit; null when this process must compute it.</summary>
        public readonly byte[] Bytes;
        /// <summary>Seconds spent waiting on another process's claim.</summary>
        public readonly float WaitedSeconds;
        /// <summary>The other process waited on, if any.</summary>
        public readonly string WaitedOn;

        public SharedWork(SharedWorkOutcome outcome, byte[] bytes, float waitedSeconds, string waitedOn)
        {
            Outcome = outcome;
            Bytes = bytes;
            WaitedSeconds = waitedSeconds;
            WaitedOn = waitedOn ?? "";
        }

        /// <summary>This process must compute the data (and should store it, which ends any claim it holds).</summary>
        public bool MustCompute => Bytes == null;

        /// <summary>This process holds the claim on the key: store the data when done, or <see cref="NebulaSharedCache.ReleaseAsync"/> it.</summary>
        public bool HoldsClaim => Outcome == SharedWorkOutcome.Claimed || Outcome == SharedWorkOutcome.TookOver;

        public override string ToString() => $"{Outcome}{(WaitedSeconds > 0f ? $" after {WaitedSeconds.ToString("0.00", CultureInfo.InvariantCulture)} s on {WaitedOn}" : "")}";
    }
}

namespace Nebula
{
    /// <summary>The waiting and claiming behind <see cref="NebulaSharedCache.GetOrClaimAsync"/> and <see cref="NebulaSharedCache.GetOrComputeAsync"/>.</summary>
    internal static class SharedWorkRunner
    {
        public static Task<SharedWork> GetOrClaimAsync(ISharedCacheClient client, string key, SharedWorkOptions options, CancellationToken ct) =>
            Task.Run(() => RunAsync(client, key, options, ct));

        private static async Task<SharedWork> RunAsync(ISharedCacheClient client, string key, SharedWorkOptions options, CancellationToken ct)
        {
            byte[] bytes = await client.TryGetAsync(key, ct).ConfigureAwait(false);
            if (bytes != null) return new SharedWork(SharedWorkOutcome.Hit, bytes, 0f, "");
            if (!(client is ISharedCacheClaims claims) || ct.IsCancellationRequested) return new SharedWork(SharedWorkOutcome.Uncoordinated, null, 0f, "");
            var watch = Stopwatch.StartNew();
            string waitedOn = "";
            int storedButMissing = 0;
            while (true)
            {
                var claim = await claims.ClaimAsync(key, options.Claim, ct).ConfigureAwait(false);
                float waited = waitedOn.Length > 0 ? (float)watch.Elapsed.TotalSeconds : 0f;
                switch (claim.Status)
                {
                    case SharedCacheClaimStatus.Granted:
                        if (waitedOn.Length > 0) NebulaLog.Info($"shared cache: {key}: {waitedOn} stored nothing in {waited:0.0} s and its claim is gone; computing it here");
                        return new SharedWork(waitedOn.Length > 0 ? SharedWorkOutcome.TookOver : SharedWorkOutcome.Claimed, null, waited, waitedOn);
                    case SharedCacheClaimStatus.Stored:
                        bytes = await client.TryGetAsync(key, ct).ConfigureAwait(false);
                        if (bytes != null)
                        {
                            if (waitedOn.Length > 0) NebulaLog.Info($"shared cache: {key}: waited {waited:0.00} s for {waitedOn} to store it");
                            return new SharedWork(waitedOn.Length > 0 ? SharedWorkOutcome.HitAfterWait : SharedWorkOutcome.Hit, bytes, waited, waitedOn);
                        }
                        // Stored, yet the read missed (it failed, or the object failed its checksum and was removed): ask again once, then compute.
                        if (++storedButMissing >= 2) return new SharedWork(SharedWorkOutcome.Uncoordinated, null, waited, waitedOn);
                        continue;
                    case SharedCacheClaimStatus.Held:
                        if (waitedOn.Length == 0) NebulaLog.Info($"shared cache: {key}: {claim.Owner} is computing it ({claim.RemainingSeconds:0.0} s left on its claim); waiting for it");
                        waitedOn = claim.Owner;
                        if (watch.Elapsed.TotalSeconds >= options.MaxWait)
                        {
                            NebulaLog.Warn($"shared cache: {key}: {claim.Owner} still had not stored it after {options.MaxWait:0} s; computing it here too");
                            return new SharedWork(SharedWorkOutcome.TimedOut, null, (float)watch.Elapsed.TotalSeconds, waitedOn);
                        }
                        try { await Task.Delay(TimeSpan.FromSeconds(options.Poll), ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return new SharedWork(SharedWorkOutcome.Uncoordinated, null, (float)watch.Elapsed.TotalSeconds, waitedOn); }
                        continue;
                    default:
                        return new SharedWork(SharedWorkOutcome.Uncoordinated, null, waited, waitedOn);
                }
            }
        }

        public static Task<byte[]> GetOrComputeAsync(ISharedCacheClient client, string key, Func<CancellationToken, Task<byte[]>> compute, SharedWorkOptions options, CancellationToken ct) =>
            Task.Run(async () =>
            {
                var work = await RunAsync(client, key, options, ct).ConfigureAwait(false);
                if (!work.MustCompute) return work.Bytes;
                var claims = work.HoldsClaim ? client as ISharedCacheClaims : null;
                using (var renew = new CancellationTokenSource())
                {
                    Task renewing = claims != null ? RenewAsync(claims, key, options.Claim, renew.Token) : Task.CompletedTask;
                    byte[] bytes;
                    try { bytes = await compute(ct).ConfigureAwait(false); }
                    catch
                    {
                        renew.Cancel();
                        if (claims != null) await claims.ReleaseAsync(key).ConfigureAwait(false);
                        throw;
                    }
                    renew.Cancel();
                    try { await renewing.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    if (bytes != null && bytes.Length > 0) await client.PutAsync(key, bytes, ct).ConfigureAwait(false);
                    // A stored object ends the claim already; this covers a refused or failed put and a null result.
                    if (claims != null) await claims.ReleaseAsync(key).ConfigureAwait(false);
                    return bytes;
                }
            });

        /// <summary>Renew a claim every third of its length while the work runs.</summary>
        private static async Task RenewAsync(ISharedCacheClaims claims, string key, float seconds, CancellationToken ct)
        {
            var every = TimeSpan.FromSeconds(Math.Max(0.5f, seconds / 3f));
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(every, ct).ConfigureAwait(false);
                await claims.ClaimAsync(key, seconds, ct).ConfigureAwait(false);
            }
        }
    }
}
