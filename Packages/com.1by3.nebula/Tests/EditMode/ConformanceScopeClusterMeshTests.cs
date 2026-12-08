using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 88, the mesh half (<c>docs/frame-clusters.md</c> D21 to D28, NEB-508 phase 2): a scope's space
    /// simulated in clusters on a worker, seen from the rest of the mesh. Interest is filed by absolute position whatever
    /// cluster an entity stands in, on the worker and on a gateway sharing its process (the Editor's dev loop, NEB-337);
    /// a chunk handed between workers and a ship flown across a seam between workers keep every pose; and what a client is
    /// told (container-local positions, and the lease rows' absolute placements) does not depend on any cluster.
    /// <para>
    /// Tier B: real <see cref="NebulaWorker"/>s on the <see cref="ConformanceMesh"/> and, for the dev loop, a real
    /// <see cref="NebulaGateway"/> in the same process over the same registry. The mesh is one process, so its workers
    /// share one set of scope clusters; what crosses between them is the wire, which is what this checks.
    /// </para>
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceScopeClusterMeshTests
    {
        private const string Scope = "space/cluster-mesh";
        private const float Cell = 2048f;
        private const double Millimetre = 1e-3;
        private const ulong ClientId = 88;
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly Type GatewayType = typeof(NebulaGateway);
        /// <summary>10^9 m out: a float there is 64 m apart.</summary>
        private static readonly Double3 Far = new Double3(1_000_000_000.0 + 512.37, 0.0, 300_000.61);

        private ConformanceMesh _mesh;
        private RuntimeGrid _space;
        private ushort _rockPrefab, _shipPrefab;
        private int _passTicks;
        private float _bucketSize;
        private uint _tick = 1;
        private GameObject _gatewayHost;
        private NebulaGateway _gateway;
        private readonly Dictionary<Vector3Int, Container> _chunks = new Dictionary<Vector3Int, Container>();
        private readonly Dictionary<Container, Vector3Int> _coords = new Dictionary<Container, Vector3Int>();

        private ConformanceMesh.Worker W1 => _mesh[0];
        private ConformanceMesh.Worker W2 => _mesh[1];
        private ulong Id => _space.InstanceId;

        /// <summary>Moves its entity by <see cref="Velocity"/> in simulation space every tick, as a kinematic ship would.</summary>
        private sealed class Cruise : NetworkBehaviour
        {
            public Vector3 Velocity;
            public float LastDt;
            public override void NetworkTick(uint tick, float deltaTime)
            {
                LastDt = deltaTime;
                transform.position += Velocity * deltaTime;
            }
        }

        private void Build(int workers)
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            _bucketSize = ContainerRegistry.RuntimeBucketSize;
            ContainerRegistry.RuntimeBucketSize = Cell * 4f;
            ScopeClusters.Reset();
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _mesh = new ConformanceMesh(workers);
            _space = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_space, NebulaRoles.Worker, true, null);
            var rock = new GameObject("rock-prefab");
            rock.AddComponent<NetworkIdentity>();
            _rockPrefab = _mesh.RegisterPrefab(rock);
            var ship = new GameObject("ship-prefab");
            ship.AddComponent<NetworkIdentity>();
            ship.AddComponent<Cruise>();
            _shipPrefab = _mesh.RegisterPrefab(ship);
            _tick = 1;
        }

        [TearDown]
        public void TearDown()
        {
            if (_gatewayHost != null) Object.DestroyImmediate(_gatewayHost);
            PhysicsFrames.ClusterPassTicks = _passTicks;
            ContainerRegistry.RuntimeBucketSize = _bucketSize;
            _mesh?.Dispose();
            _mesh = null;
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaChunks.ResetForNewSession();
            ScopeClusters.Reset();
            ScopeFrames.Remove(Scope);
            _chunks.Clear();
            _coords.Clear();
        }

        // ------------------------------------------------------------------------------------ helpers

        /// <summary>A chunk of the scope leased to <paramref name="owner"/>, registered from its lease row.</summary>
        private Container Chunk(Vector3Int coord, ConformanceMesh.Worker owner)
        {
            var info = new InstanceContainerInfo { InstanceId = Id, ScopeKey = Scope, PartId = _space.PartIdOf(coord) };
            var chunk = ContainerRegistry.RegisterRuntime(_space.IdOf(coord), _space.PlacementOf(coord), info);
            Assert.IsNotNull(chunk, $"chunk {coord} registers");
            ContainerRegistry.ApplyLease(chunk.ContainerId, owner.Id, owner.Index, 1);
            _chunks[coord] = chunk;
            _coords[chunk] = coord;
            return chunk;
        }

        private static Vector3Int CoordOf(Double3 absolute) => new Vector3Int((int)Math.Floor(absolute.X / Cell), (int)Math.Floor(absolute.Y / Cell), (int)Math.Floor(absolute.Z / Cell));

        private static Double3 ChunkAbs(Vector3Int c) => new Double3((c.x + 0.5) * Cell, (c.y + 0.5) * Cell, (c.z + 0.5) * Cell);

        /// <summary>An absolute position read back from simulation space by position (what the worker does).</summary>
        private Double3 Absolute(Component c) => ContainerRegistry.ToAbsolutePrecise(Double3.From(c.transform.position), Id);

        /// <summary>Where a client puts an entity: its container's absolute placement (the lease row) plus its container-local position.</summary>
        private Double3 AsAClientSeesIt(NetworkIdentity e) => ChunkAbs(_coords[e.Container]) + Double3.From(e.LocalPosition);

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        private void Tick(params ConformanceMesh.Worker[] workers)
        {
            foreach (var w in workers) w.Tick(_tick);
            _mesh.Pump();
            _tick++;
        }

        private NetworkIdentity Authority(ulong netId)
        {
            foreach (var w in _mesh.Workers)
            {
                var e = w.Find(netId);
                if (e != null && e.HasAuthority) return e;
            }
            return null;
        }

        private ConformanceMesh.Worker AuthorityWorker(ulong netId)
        {
            foreach (var w in _mesh.Workers)
            {
                var e = w.Find(netId);
                if (e != null && e.HasAuthority) return w;
            }
            return null;
        }

        private ulong WorkerRegionOf(ConformanceMesh.Worker worker, NetworkIdentity entity)
        {
            ulong region = 0;
            worker.Act(() => region = (ulong)typeof(NebulaWorker).GetMethod("RegionOf", Flags, null, new[] { typeof(NetworkIdentity) }, null)
                .Invoke(worker.Instance, new object[] { entity }));
            return region;
        }

        /// <summary>The region an absolute position of the scope is filed under, by the worker's own grid.</summary>
        private ulong RegionAt(ConformanceMesh.Worker worker, Double3 absolute)
        {
            var grid = (InterestGrid)worker.GetField("_interestGrid");
            return RegionKeys.Salt(grid.RegionOf(absolute.X, absolute.Y, absolute.Z), Id, 0UL);
        }

        // ------------------------------------------------------------------------------------ gateway plumbing (as scenario 14's)

        private object Field(string name) => GatewayType.GetField(name, Flags).GetValue(_gateway);
        private object Call(string name, params object[] args) => GatewayType.GetMethod(name, Flags).Invoke(_gateway, args);

        /// <summary>A gateway in this process, its interest set up, holding the lease rows of <paramref name="leased"/> as the control plane writes them.</summary>
        private void StartGateway(params Container[] leased)
        {
            _gatewayHost = new GameObject("gateway");
            _gateway = _gatewayHost.AddComponent<NebulaGateway>();
            GatewayType.GetField("<Config>k__BackingField", Flags).SetValue(_gateway, _mesh.Config);
            GatewayType.GetField("_transport", Flags).SetValue(_gateway, new ConformanceMesh.RecordingTransport());
            Call("InitializeInterest");
            var rows = (IDictionary)Field("_ownershipById");
            foreach (var c in leased)
            {
                var placement = _space.PlacementOf(_coords[c]);
                rows[c.ContainerId] = new ContainerOwnershipEntry
                {
                    Instance = c.Instance, ContainerIndex = ContainerRef.RuntimeIndex, ContainerId = c.ContainerId,
                    WorkerId = c.OwnerWorkerId, WorkerIndex = c.OwnerWorkerIndex, Epoch = 1, State = LeaseState.Active,
                    HasBounds = true, BoundsCenter = placement.Center.ToVector3(), BoundsSize = placement.Size,
                    HasPlacement = true, Placement = placement,
                };
            }
        }

        private object WorkerConn(ConformanceMesh.Worker worker)
        {
            var type = GatewayType.GetNestedType("WorkerConn", BindingFlags.NonPublic);
            var conn = Activator.CreateInstance(type, true);
            type.GetField("WorkerId").SetValue(conn, worker.Id);
            type.GetField("Index").SetValue(conn, worker.Index);
            type.GetField("Ready").SetValue(conn, true);
            return conn;
        }

        private object Client()
        {
            var type = GatewayType.GetNestedType("ClientConn", BindingFlags.NonPublic);
            var client = Activator.CreateInstance(type, true);
            type.GetField("ClientId").SetValue(client, ClientId);
            type.GetField("PeerId").SetValue(client, 7);
            type.GetField("Welcomed").SetValue(client, true);
            type.GetField("ScopeKey").SetValue(client, Scope);
            type.GetField("LastScope").SetValue(client, Id);
            ((IDictionary)Field("_clientsById")).Add(ClientId, client);
            return client;
        }

        private static T Of<T>(object client, string field) => (T)client.GetType().GetField(field).GetValue(client);

        private void Announce(ConformanceMesh.Worker worker, NetworkIdentity entity, ulong ownerClientId = 0)
        {
            var msg = EntitySpawnMsg.From(entity, new NetworkWriter(256), forGateway: true);
            msg.OwnerClientId = ownerClientId;
            Call("OnEntitySpawn", WorkerConn(worker), msg);
        }

        private ulong GatewayRegionOf(ulong netId)
        {
            var record = ((IDictionary)Field("_entities"))[netId];
            return (ulong)GatewayType.GetMethod("RegionOf", Flags).Invoke(_gateway, new[] { record });
        }

        // ------------------------------------------------------------------------------------ the dev loop: one worker and its gateway

        [Test]
        public void TheInProcessGatewayFilesAndSubscribesAnEntityInAFarClusterWhereItsWorkerDoes()
        {
            Build(1);
            var home = Chunk(Vector3Int.zero, W1);
            var farCoord = CoordOf(Far);
            var far = Chunk(farCoord, W1);
            var local = (Far - ChunkAbs(farCoord)).ToVector3();
            var pawn = ConformanceFrameBodiesTests.SpawnIn(W1, _rockPrefab, far, local + new Vector3(-2f, 0f, 0f));
            var rock = ConformanceFrameBodiesTests.SpawnIn(W1, _rockPrefab, far, local);
            var near = ConformanceFrameBodiesTests.SpawnIn(W1, _rockPrefab, home, new Vector3(3.5f, 0f, -7.25f));
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count, "two groups 10^9 m apart are two clusters");
            Assert.IsFalse(ScopeClusters.ClusterOf(rock).IsPrimary, "the far rock stands in the second cluster");
            Assert.That(rock.transform.position.magnitude, Is.LessThan(20_000f), "simulated near Unity's origin");
            var rockAbs = Far;
            var nearAbs = ChunkAbs(Vector3Int.zero) + new Double3(3.5, 0.0, -7.25);

            // 1. The worker files each entity under its absolute position, whichever cluster it stands in.
            ulong rockRegion = WorkerRegionOf(W1, rock);
            Assert.AreEqual(RegionAt(W1, rockAbs), rockRegion, "the far rock's region is its absolute position's");
            Assert.AreEqual(RegionAt(W1, nearAbs), WorkerRegionOf(W1, near), "and the home rock's");
            // Through the primary's origin (what the worker did before), the far rock would be filed 10^9 m from where it is.
            var grid = (InterestGrid)W1.GetField("_interestGrid");
            var primary = ScopeFrames.Of(Id).PrimaryCell;
            Assert.AreNotEqual(rockRegion, RegionKeys.Salt(NebulaWorker.RegionOfFrame(grid, primary, Vector3.one * Cell, rock.transform.position), Id, 0UL),
                "the primary cluster's origin puts it somewhere else (the bug this guards)");

            // 2. The gateway in the same process files them where the worker does, by the rows and by position.
            StartGateway(home, far);
            var client = Client();
            Announce(W1, pawn, ClientId);
            Announce(W1, rock);
            Announce(W1, near);
            Assert.AreEqual(rockRegion, GatewayRegionOf(rock.NetId), "the gateway's region of the far rock is the worker's");
            Assert.AreEqual(WorkerRegionOf(W1, pawn), GatewayRegionOf(pawn.NetId), "and the pawn's");
            Assert.AreEqual(WorkerRegionOf(W1, near), GatewayRegionOf(near.NetId), "and the home rock's");
            var seen = (Double3)Call("WorldPosition", rock.ContainerRef, rock.LocalPosition);
            Assert.That(Distance(seen, rockAbs), Is.LessThan(Millimetre), "and puts the rock at its absolute position");

            // 3. Its client, standing 2 m from the far rock, subscribes the rock's region from the worker that leases it.
            Call("EvaluateClient", client, 0.0);
            var regions = Of<HashSet<ulong>>(client, "Regions");
            CollectionAssert.Contains(regions, rockRegion, "the client's subscription covers the rock's region");
            CollectionAssert.DoesNotContain(regions, WorkerRegionOf(W1, near), "and not the home rock's, 10^9 m away");
            CollectionAssert.AreEqual(new[] { W1.Id }, (List<string>)Call("WorkersForRegion", rockRegion), "asked of the worker that leases the chunk");
            CollectionAssert.Contains(Of<HashSet<string>>(client, "KnownContainers"), far.ContainerId, "and the client was sent its chunk's row");

            // 4. That subscription, carried to the worker as the gateway's link would carry it, gets the rock sent, at its chunk-local position.
            var gateway = _mesh.AddGateway("gw1");
            _mesh.LinkGateway(gateway);
            Tick(W1);
            _mesh.Delivered.Clear();
            var set = regions.ToList();
            _mesh.FromGateway(gateway, W1, w => new InterestSubscribeMsg
            {
                Seq = 1, Grid = (InterestGrid)Field("_interestGrid"),
                Flags = InterestSubscribeFlags.Full | InterestSubscribeFlags.Commit,
                Add = set, Remove = new List<ulong>(), FociRegions = new List<ulong>(), Entities = new List<ulong>(),
                SetCount = (uint)set.Count, SetHash = RegionSubscription.Hash(set),
            }.Write(w));
            Tick(W1);
            var spawns = _mesh.DeliveredOf(MsgId.EntitySpawn, gateway.Id).Select(m => m.Read(r => EntitySpawnMsg.Read(r))).ToList();
            Assert.IsTrue(spawns.Any(s => s.NetId == rock.NetId), "the worker sends the gateway the rock its client stands next to");
            var sent = spawns.First(s => s.NetId == rock.NetId);
            Assert.IsFalse(spawns.Any(s => s.NetId == near.NetId), "and not the home rock");
            Assert.That(Distance(ChunkAbs(farCoord) + Double3.From(sent.LocalPosition), rockAbs), Is.LessThan(Millimetre),
                "the spawn carries the rock's chunk-local position: the row's placement plus it is where the rock is");
            Debug.Log($"[scope-clusters] dev loop: far rock in cluster {ScopeClusters.ClusterOf(rock).Cell}, region {rockRegion:x} on the worker and the gateway; " +
                      $"gateway's absolute {Distance(seen, rockAbs) * 1000:0.000} mm off; the spawn's chunk-local {sent.LocalPosition} puts it {Distance(ChunkAbs(farCoord) + Double3.From(sent.LocalPosition), rockAbs) * 1000:0.000} mm off");
        }

        // ------------------------------------------------------------------------------------ two workers

        [Test]
        public void AChunkOfAFarClusterHandedToAnotherWorkerKeepsEveryPose()
        {
            Build(2);
            Chunk(Vector3Int.zero, W1);
            var farCoord = CoordOf(Far);
            var far = Chunk(farCoord, W1);
            Chunk(farCoord + Vector3Int.right, W2);
            var locals = new[] { new Vector3(0.37f, 0.5f, 0.61f), new Vector3(-511.25f, 3f, 260.125f), new Vector3(1000.5f, -2f, -1000.75f) };
            var rocks = locals.Select(l => ConformanceFrameBodiesTests.SpawnIn(W1, _rockPrefab, far, l)).ToList();
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count);
            Tick(W1, W2);
            var before = rocks.Select(r => (Abs: Absolute(r), Local: r.LocalPosition)).ToList();

            // The control plane deals the far chunk to w2 (a rebalance): w1 hands everything in it over on its next tick.
            ContainerRegistry.ApplyLease(far.ContainerId, W2.Id, W2.Index, 2);
            Tick(W1, W2);
            Tick(W1, W2);
            double worst = 0.0, worstClient = 0.0;
            for (int i = 0; i < rocks.Count; i++)
            {
                var now = Authority(rocks[i].NetId);
                Assert.IsNotNull(now, $"rock {i} has an authority");
                Assert.AreSame(W2, AuthorityWorker(rocks[i].NetId), $"rock {i} is w2's now");
                Assert.AreEqual(before[i].Local, now.LocalPosition, $"rock {i}'s chunk-local position came over the wire bit for bit");
                worst = Math.Max(worst, Distance(Absolute(now), before[i].Abs));
                worstClient = Math.Max(worstClient, Distance(AsAClientSeesIt(now), before[i].Abs));
            }
            Debug.Log($"[scope-clusters] chunk handed w1 -> w2 in a far cluster: {rocks.Count} rocks, worst absolute move {worst * 1000:0.000} mm, as a client places them {worstClient * 1000:0.000} mm");
            Assert.That(worst, Is.LessThan(Millimetre), "nothing moved");
            Assert.That(worstClient, Is.LessThan(Millimetre), "and a client places them where they were");
        }

        [Test]
        public void AShipFlownAcrossASeamBetweenWorkersInAFarClusterKeepsItsLine()
        {
            Build(2);
            PhysicsFrames.ClusterPassTicks = 2;
            Chunk(Vector3Int.zero, W1);
            var farCoord = CoordOf(Far);
            var from = Chunk(farCoord, W1);
            Chunk(farCoord + Vector3Int.right, W2);
            var ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, from, new Vector3(700.25f, 1.5f, -3.75f));
            var v = new Vector3(600f, 0f, 0f);
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count, "the ship's group and the home chunk's");
            var start = Absolute(ship);
            var dir = new Double3(1.0, 0.0, 0.0);
            double worstLine = 0.0, worstStep = 0.0, worstClient = 0.0;
            int handedAt = -1, ticks = 120;
            double step = 0.0;
            for (int i = 0; i < ticks; i++)
            {
                var now = Authority(ship.NetId);
                Assert.IsNotNull(now, $"tick {i}: the ship has an authority");
                // Its velocity is the game's to replicate; the mesh hands over the pose only.
                now.GetComponent<Cruise>().Velocity = v;
                var owner = AuthorityWorker(ship.NetId);
                if (handedAt < 0 && owner == W2) handedAt = i;
                Tick(W1, W2);
                now = Authority(ship.NetId);
                if (now == null) continue;
                var cruise = now.GetComponent<Cruise>();
                if (cruise.LastDt > 0f) step = v.x * (double)cruise.LastDt;
                var abs = Absolute(now);
                var d = abs - start;
                double along = d.X * dir.X + d.Y * dir.Y + d.Z * dir.Z;
                var perp = d - new Double3(dir.X * along, dir.Y * along, dir.Z * along);
                worstLine = Math.Max(worstLine, Math.Sqrt(perp.X * perp.X + perp.Y * perp.Y + perp.Z * perp.Z));
                if (step > 0.0) worstStep = Math.Max(worstStep, Math.Abs(along - Math.Round(along / step) * step));
                worstClient = Math.Max(worstClient, Distance(AsAClientSeesIt(now), abs));
            }
            var last = Authority(ship.NetId);
            double flown = (Absolute(last) - start).X;
            Debug.Log($"[scope-clusters] ship across a seam between workers 10^9 m out: handed to w2 at tick {handedAt}, flew {flown:0.000} m in {ticks} ticks ({flown / step:0.00} ticks of motion), " +
                      $"worst off its line {worstLine * 1000:0.000} mm, off its tick lattice {worstStep * 1000:0.000} mm, client view vs worker {worstClient * 1000:0.000} mm, " +
                      $"followed {ScopeClusters.Followed}, re-posed {ScopeClusters.Reposes}; simulated at {last.transform.position}");
            Assert.That(handedAt, Is.GreaterThan(0), "w1 handed the ship to w2 as it crossed the seam");
            Assert.AreSame(W2, AuthorityWorker(ship.NetId));
            Assert.AreSame(_chunks[farCoord + Vector3Int.right], last.Container, "and it is in w2's chunk");
            Assert.That(worstLine, Is.LessThan(Millimetre), "it never left its line by a millimetre");
            Assert.That(worstStep, Is.LessThan(Millimetre), "nor jumped along it: every pose is a whole number of ticks of motion from the start");
            Assert.That(worstClient, Is.LessThan(Millimetre), "and a client places it where the worker simulates it");
            Assert.That(last.transform.position.magnitude, Is.LessThan(20_000f), "simulated near Unity's origin on w2 too");
        }
    }
}
