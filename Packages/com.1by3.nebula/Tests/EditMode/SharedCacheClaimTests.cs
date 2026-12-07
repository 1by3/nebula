using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Nebula.Tests
{
    /// <summary>
    /// Shared work through the shared cache: a worker that misses a key another worker is already computing waits for that worker's result
    /// instead of computing it again. The claim table, two workers over the orchestrator's HTTP server, take-over when the owner is gone or its
    /// claim runs out, the waiter's time limit, an orchestrator without claims, and <see cref="NebulaSharedCache.GetOrComputeAsync"/>.
    /// </summary>
    public class SharedCacheClaimTests
    {
        private static byte[] Bytes(int length, byte seed = 3)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = (byte)(seed + i * 17);
            return bytes;
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static T Wait<T>(Task<T> task, float seconds = 20f)
        {
            Assert.That(task.Wait(TimeSpan.FromSeconds(seconds)), Is.True, "the call finished");
            return task.Result;
        }

        private static SharedWorkOptions Fast(float maxWait = 20f, float claim = 30f) => new SharedWorkOptions { ClaimSeconds = claim, MaxWaitSeconds = maxWait, PollSeconds = 0.05f };

        // ---------------------------------------------------------------------------------------- the table

        [Test]
        public void AClaimIsHeldByOneOwnerUntilItIsStoredReleasedOrRunsOut()
        {
            long now = 0;
            var claims = new SharedCacheClaims(() => now);
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("route:a", "w1", 10f).Status);
            var held = claims.TryClaim("route:a", "w2", 10f);
            Assert.AreEqual(SharedCacheClaimStatus.Held, held.Status);
            Assert.AreEqual("w1", held.Owner);
            Assert.AreEqual(10f, held.RemainingSeconds, 1e-3f);

            now = 8_000;
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("route:a", "w1", 10f).Status, "the owner renews its claim");
            now = 15_000;
            Assert.AreEqual(SharedCacheClaimStatus.Held, claims.TryClaim("route:a", "w2", 10f).Status, "renewed, it still runs");
            now = 18_001;
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("route:a", "w2", 10f).Status, "run out, it passes to the next asker");

            claims.Release("route:a", "w1");
            Assert.AreEqual(SharedCacheClaimStatus.Held, claims.TryClaim("route:a", "w1", 10f).Status, "releasing another owner's claim does nothing");
            claims.Release("route:a", "w2");
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("route:a", "w1", 10f).Status);

            claims.Completed("route:a");
            Assert.AreEqual(SharedCacheClaimStatus.Stored, claims.TryClaim("route:a", "w2", 10f, () => true).Status, "a stored key is read, not claimed");

            claims.TryClaim("b", "w3", 10f);
            claims.TryClaim("c", "w3", 10f);
            Assert.AreEqual(2, claims.ReleaseAllOf("w3"), "a dead worker's claims go with it");
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("b", "w1", 10f).Status);
            Assert.AreEqual(SharedCacheClaimStatus.Unsupported, claims.TryClaim("b", "w1", 0f).Status, "zero seconds releases");
            Assert.AreEqual(SharedCacheClaimStatus.Granted, claims.TryClaim("b", "w2", 10f).Status);
        }

        [Test]
        public void AClaimAnswerReadsBackAsItWasWritten()
        {
            var granted = SharedCacheClaims.FromJson(SharedCacheClaims.ToJson(new SharedCacheClaim(SharedCacheClaimStatus.Held, "w2", 12.5f)));
            Assert.AreEqual(SharedCacheClaimStatus.Held, granted.Status);
            Assert.AreEqual("w2", granted.Owner);
            Assert.AreEqual(12.5f, granted.RemainingSeconds, 1e-3f);
            Assert.AreEqual(SharedCacheClaimStatus.Unsupported, SharedCacheClaims.FromJson("{\"ok\":false}").Status);
        }

        // ---------------------------------------------------------------------------------------- two workers, one orchestrator

        private sealed class Mesh : IDisposable
        {
            public readonly OrchestratorHttpServer Http;
            public readonly MemorySharedCacheStore Store = new MemorySharedCacheStore();
            public readonly SharedCacheHost Host;
            public readonly RemoteSharedCacheClient W1, W2;

            public Mesh(bool claims = true)
            {
                int port = FreePort();
                Http = new OrchestratorHttpServer("localhost", (ushort)port, "<html></html>");
                Host = new SharedCacheHost(Store, null);
                Http.MapDirectPrefix(SharedCacheHost.Prefix, Host.MaxObjectBytes, req =>
                {
                    // An orchestrator that predates claims answers a POST with 405.
                    if (!claims && req.Method == "POST") return OrchestratorHttpServer.Response.Error(405, "the cache answers GET and PUT");
                    return Host.TryHandle(req, out var answer) ? answer : OrchestratorHttpServer.Response.Error(404, "no");
                });
                Http.Start();
                string url = $"http://localhost:{port}/";
                W1 = new RemoteSharedCacheClient(url) { ClaimOwner = "w1" };
                W2 = new RemoteSharedCacheClient(url) { ClaimOwner = "w2" };
            }

            public void Dispose()
            {
                W1.Dispose();
                W2.Dispose();
                Http.Dispose();
                Store.Dispose();
            }
        }

        [Test]
        public void ASecondWorkerWaitsForTheFirstWorkersResultInsteadOfComputingIt()
        {
            using (var mesh = new Mesh())
            {
                var first = Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W1, "route:p:1", Fast(), CancellationToken.None));
                Assert.AreEqual(SharedWorkOutcome.Claimed, first.Outcome, "nobody was computing it: w1 does");
                Assert.IsTrue(first.MustCompute && first.HoldsClaim);

                var call = Stopwatch.StartNew();
                var second = SharedWorkRunner.GetOrClaimAsync(mesh.W2, "route:p:1", Fast(), CancellationToken.None);
                Assert.Less(call.ElapsedMilliseconds, 200, "the waiter's call returns at once; it waits on the pool, not on the caller's thread");
                Assert.IsFalse(second.Wait(TimeSpan.FromMilliseconds(400)), "w2 waits while w1 computes");

                var bytes = Bytes(4000);
                Assert.IsTrue(mesh.W1.PutAsync("route:p:1", bytes).Wait(TimeSpan.FromSeconds(10)));
                var got = Wait(second);
                Assert.AreEqual(SharedWorkOutcome.HitAfterWait, got.Outcome);
                Assert.AreEqual(bytes, got.Bytes);
                Assert.AreEqual("w1", got.WaitedOn);
                Assert.AreEqual(0, mesh.Host.Claims.Count, "storing the key ended the claim");
            }
        }

        [Test]
        public void AWaiterTakesOverAtOnceWhenTheOwnerIsDeclaredDead()
        {
            using (var mesh = new Mesh())
            {
                Assert.AreEqual(SharedWorkOutcome.Claimed, Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W1, "route:p:2", Fast(), CancellationToken.None)).Outcome);
                var second = SharedWorkRunner.GetOrClaimAsync(mesh.W2, "route:p:2", Fast(), CancellationToken.None);
                Assert.IsFalse(second.Wait(TimeSpan.FromMilliseconds(300)));
                Assert.AreEqual(1, mesh.Host.ReleaseClaimsOf("w1"), "the orchestrator drops a dead worker's claims");
                var got = Wait(second, 5f);
                Assert.AreEqual(SharedWorkOutcome.TookOver, got.Outcome);
                Assert.IsTrue(got.HoldsClaim, "w2 now holds the claim, so a third worker would wait on w2");
                Assert.AreEqual(SharedCacheClaimStatus.Held, Wait(mesh.W1.ClaimAsync("route:p:2", 5f)).Status);
            }
        }

        [Test]
        public void AWaiterTakesOverWhenTheOwnersClaimRunsOut()
        {
            using (var mesh = new Mesh())
            {
                Assert.AreEqual(SharedCacheClaimStatus.Granted, Wait(mesh.W1.ClaimAsync("route:p:3", 0.4f)).Status);
                var got = Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W2, "route:p:3", Fast(), CancellationToken.None), 10f);
                Assert.AreEqual(SharedWorkOutcome.TookOver, got.Outcome, "w1 never stored it and never renewed its claim");
                Assert.Greater(got.WaitedSeconds, 0.2f);
            }
        }

        [Test]
        public void AWaiterComputesItItselfAfterItsTimeLimit()
        {
            using (var mesh = new Mesh())
            {
                Assert.AreEqual(SharedCacheClaimStatus.Granted, Wait(mesh.W1.ClaimAsync("route:p:4", 60f)).Status);
                var got = Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W2, "route:p:4", Fast(maxWait: 0.3f), CancellationToken.None), 10f);
                Assert.AreEqual(SharedWorkOutcome.TimedOut, got.Outcome);
                Assert.IsTrue(got.MustCompute);
                Assert.IsFalse(got.HoldsClaim, "it computes without the claim, which w1 still holds");
            }
        }

        [Test]
        public void AnOrchestratorWithoutClaimsLeavesEveryMissToBeComputedAsBefore()
        {
            using (var mesh = new Mesh(claims: false))
            {
                var got = Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W1, "route:p:5", Fast(), CancellationToken.None));
                Assert.AreEqual(SharedWorkOutcome.Uncoordinated, got.Outcome);
                Assert.IsTrue(got.MustCompute);
                Assert.AreEqual(SharedWorkOutcome.Uncoordinated, Wait(SharedWorkRunner.GetOrClaimAsync(mesh.W2, "route:p:5", Fast(), CancellationToken.None)).Outcome);
            }
        }

        // ---------------------------------------------------------------------------------------- compute through the facade

        [Test]
        public void GetOrComputeStoresTheResultAndReleasesTheClaimOfFailedWork()
        {
            using (var store = new MemorySharedCacheStore())
            using (var client = new LocalSharedCacheClient(store) { ClaimOwner = "w1" })
            {
                NebulaSharedCache.Install(client);
                try
                {
                    int computed = 0;
                    var bytes = Bytes(300);
                    var first = Wait(NebulaSharedCache.GetOrComputeAsync("trunk:1", _ => { Interlocked.Increment(ref computed); return Task.FromResult(bytes); }, Fast()));
                    Assert.AreEqual(bytes, first);
                    var again = Wait(NebulaSharedCache.GetOrComputeAsync("trunk:1", _ => { Interlocked.Increment(ref computed); return Task.FromResult(Bytes(1)); }, Fast()));
                    Assert.AreEqual(bytes, again, "the second call reads what the first stored");
                    Assert.AreEqual(1, computed);
                    Assert.AreEqual(0, client.Claims.Count);

                    var failed = NebulaSharedCache.GetOrComputeAsync("trunk:2", _ => throw new InvalidOperationException("no route"), Fast());
                    Assert.Throws<AggregateException>(() => failed.Wait(TimeSpan.FromSeconds(10)), "the work's own exception reaches the caller");
                    Assert.AreEqual(0, client.Claims.Count, "and its claim is released, so nobody waits it out");
                    Assert.IsNull(Wait(NebulaSharedCache.TryGetAsync("trunk:2")));
                }
                finally { NebulaSharedCache.Uninstall(client); }
            }
        }

        [Test]
        public void WithNoCacheEveryMissIsComputed()
        {
            NebulaSharedCache.Install(null);
            Assert.IsFalse(NebulaSharedCache.CanClaim);
            Assert.AreEqual(SharedCacheClaimStatus.Unsupported, Wait(NebulaSharedCache.ClaimAsync("k")).Status);
            Assert.AreEqual(SharedWorkOutcome.Uncoordinated, Wait(NebulaSharedCache.GetOrClaimAsync("k")).Outcome);
            Assert.AreEqual(Bytes(5), Wait(NebulaSharedCache.GetOrComputeAsync("k", _ => Task.FromResult(Bytes(5)))));
        }
    }
}
