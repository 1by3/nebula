using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nebula
{
    /// <summary>
    /// A cache that every worker of a mesh shares, for data that is expensive to compute and the same every time:
    /// baked terrain, path data, generated layouts. A worker that needs such data asks the cache first
    /// (<see cref="TryGetAsync"/>) and, when it had to compute the data, stores it (<see cref="PutAsync"/>) so that no
    /// other worker, including a replacement for one that was shut down, has to compute it again.
    /// <para>
    /// The cache is content-addressed and write-once. Choose a key that names the exact inputs of the data, such as
    /// <c>terrain.v3.&lt;hash of the seed and settings&gt;</c>: the same key must always mean the same bytes. A key that
    /// is already stored is never replaced, and two workers that store the same key at once both succeed. To change
    /// what an existing key stands for, change the key (for example by bumping a version in it).
    /// </para>
    /// <para>
    /// Both calls are safe from any thread. They return at once, do their work on the thread pool and complete there,
    /// so they never block a tick and need no pump on the main thread. They do not throw for a backend failure: a
    /// read that cannot be answered gives null, a write that cannot be stored is dropped, and the worker computes the
    /// data itself. Treat the cache as an optimization, never as the only copy.
    /// </para>
    /// <para>
    /// Where the data lives depends on how the process runs, and the choice is made by the bootstrap
    /// (<see cref="NebulaConfig.SharedCacheMode"/>): in the Editor (including Multiplayer Play Mode) and in a
    /// single-process run it is a folder on the local disk; in a mesh started with <c>nebula start</c> and in
    /// Nebula Cloud it is stored by the orchestrator, in its database, and reached over HTTP. The cache is separate
    /// from persisted entities: clearing persistence does not clear it.
    /// </para>
    /// </summary>
    public static class NebulaSharedCache
    {
        private static volatile ISharedCacheClient _client;

        /// <summary>True when this process has a cache. When false, <see cref="TryGetAsync"/> always gives null and <see cref="PutAsync"/> does nothing.</summary>
        public static bool IsAvailable => _client != null;

        /// <summary>"folder", "memory", "remote", "sqlite" or "postgres", or "off" when there is no cache.</summary>
        public static string Backend => _client != null ? _client.Backend : "off";

        /// <summary>The counters of this process's cache client; all zero when there is no cache.</summary>
        public static SharedCacheStats Stats => _client != null ? _client.Stats : default;

        /// <summary>
        /// The object stored under <paramref name="key"/>, or null when there is none, the cache is unavailable, the
        /// request fails or times out, or <paramref name="ct"/> is cancelled. A key must be 1 to
        /// <see cref="SharedCacheKey.MaxKeyLength"/> characters from letters, digits and <c>. _ - :</c>, starting with a
        /// letter or digit; any other key is logged and answered with null.
        /// </summary>
        public static Task<byte[]> TryGetAsync(string key, CancellationToken ct = default)
        {
            var client = _client;
            return client != null ? client.TryGetAsync(key, ct) : Task.FromResult<byte[]>(null);
        }

        /// <summary>
        /// Store <paramref name="bytes"/> under <paramref name="key"/> unless that key is already stored. The task completes
        /// when the object is stored, found to be stored already, or given up on; it never faults for a backend
        /// failure. Do not change <paramref name="bytes"/> until the task completes. An empty object, one over
        /// <see cref="NebulaConfig.SharedCacheMaxObjectBytes"/>, or an invalid key is logged and dropped.
        /// </summary>
        public static Task PutAsync(string key, byte[] bytes, CancellationToken ct = default)
        {
            var client = _client;
            return client != null ? client.PutAsync(key, bytes, ct) : Task.CompletedTask;
        }

        /// <summary>Whether this process's cache can coordinate work between workers (<see cref="ClaimAsync"/>).</summary>
        public static bool CanClaim => _client is ISharedCacheClaims;

        /// <summary>
        /// Say that this process is computing the data for <paramref name="key"/>, so another worker that misses it waits for it
        /// (<see cref="GetOrClaimAsync"/>) instead of computing it too. <see cref="SharedCacheClaimStatus.Granted"/>: compute it, then
        /// <see cref="PutAsync"/> it (which ends the claim) or <see cref="ReleaseAsync"/> the claim. <see cref="SharedCacheClaimStatus.Held"/>: another
        /// worker is computing it. <see cref="SharedCacheClaimStatus.Stored"/>: read it. <see cref="SharedCacheClaimStatus.Unsupported"/>: compute it as on
        /// any miss. A claim runs <paramref name="seconds"/> (clamped to <see cref="SharedCacheClaims.MaxClaimSeconds"/>) unless renewed by claiming
        /// again, and the orchestrator drops every claim of a worker it declares dead. Safe from any thread; never throws for a backend failure.
        /// </summary>
        public static Task<SharedCacheClaim> ClaimAsync(string key, float seconds = SharedWorkOptions.DefaultClaimSeconds, CancellationToken ct = default)
        {
            return _client is ISharedCacheClaims claims ? claims.ClaimAsync(key, seconds, ct) : Task.FromResult(SharedCacheClaim.Unsupported);
        }

        /// <summary>Give up this process's claim on <paramref name="key"/> without storing anything (the work failed or was abandoned). Never throws.</summary>
        public static Task ReleaseAsync(string key)
        {
            return _client is ISharedCacheClaims claims ? claims.ReleaseAsync(key) : Task.CompletedTask;
        }

        /// <summary>
        /// Read <paramref name="key"/>, and on a miss find out who computes it: this process (it holds the claim, <see cref="SharedWork.HoldsClaim"/>),
        /// or another worker that is already computing it, in which case the task waits for that worker's result, asking every
        /// <see cref="SharedWorkOptions.PollSeconds"/> on the thread pool, and completes with the stored bytes. A waiter takes the claim over at once
        /// when the other worker's claim runs out or its worker is declared dead, and computes the data itself without a claim after
        /// <see cref="SharedWorkOptions.MaxWaitSeconds"/>. With no cache, or one that cannot coordinate, this is <see cref="TryGetAsync"/> and a miss
        /// means compute. The task never blocks the calling thread, never faults for a backend failure, and completes on the thread pool.
        /// <para>
        /// When <see cref="SharedWork.MustCompute"/> is true, compute the data and <see cref="PutAsync"/> it; if the work fails, call
        /// <see cref="ReleaseAsync"/> so the next waiter does not wait out the claim. For work that runs longer than its claim, use
        /// <see cref="GetOrComputeAsync"/>, which renews the claim while the work runs.
        /// </para>
        /// </summary>
        public static Task<SharedWork> GetOrClaimAsync(string key, SharedWorkOptions options = default, CancellationToken ct = default)
        {
            var client = _client;
            if (client == null) return Task.FromResult(new SharedWork(SharedWorkOutcome.Uncoordinated, null, 0f, ""));
            return SharedWorkRunner.GetOrClaimAsync(client, key, options, ct);
        }

        /// <summary>
        /// <see cref="GetOrClaimAsync"/>, then, when this process must compute the data, <paramref name="compute"/> on the thread pool with the claim
        /// renewed while it runs, its result stored (<see cref="PutAsync"/>, ending the claim) and returned. A compute that throws releases the claim
        /// and the exception reaches the caller. A compute that returns null stores nothing and releases the claim. Never blocks the calling thread.
        /// </summary>
        public static Task<byte[]> GetOrComputeAsync(string key, Func<CancellationToken, Task<byte[]>> compute, SharedWorkOptions options = default, CancellationToken ct = default)
        {
            if (compute == null) throw new ArgumentNullException(nameof(compute));
            var client = _client;
            if (client == null) return Task.Run(() => compute(ct), ct);
            return SharedWorkRunner.GetOrComputeAsync(client, key, compute, options, ct);
        }

        /// <summary>
        /// Make <paramref name="client"/> this process's cache. The bootstrap calls this; call it yourself only to
        /// supply your own <see cref="ISharedCacheClient"/>, for example in a test. Pass null to turn the cache off.
        /// The previous client is not disposed.
        /// </summary>
        public static void Install(ISharedCacheClient client) => _client = client;

        /// <summary>Turn the cache off if <paramref name="client"/> is the one installed.</summary>
        public static void Uninstall(ISharedCacheClient client)
        {
            if (ReferenceEquals(_client, client)) _client = null;
        }
    }
}
