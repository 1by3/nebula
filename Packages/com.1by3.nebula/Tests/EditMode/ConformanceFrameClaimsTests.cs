using System;
using System.Collections.Generic;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 83 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> D12 and 8c, NEB-510):
    /// on a worker, each cluster of a frame takes its own region of simulation space, its claim. Measured here: members
    /// of different clusters stay at least the cluster reach apart in simulation space (by their raw
    /// <c>transform.position</c> too) through merges, splits and a cluster that grows into another's claim; a frame of
    /// one cluster is bit for bit as without claims; outside a callback, a simulation-space position names its cluster
    /// (conversions, physics scene, a ray cast); inside one, conversions go through the entity's cluster as before; a
    /// place near no cluster is reserved, and what is put at the position returned for it stands there; a re-claim is an
    /// origin shift that keeps sleep, velocities and frame positions; and the layout of 27, 80 and 216 claims.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>).
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameClaimsTests
    {
        /// <summary>Where the frame's clusters simulate: the fixture runs in both (NEB-513, D20).</summary>
        private readonly ClusterScenes _mode;

        public ConformanceFrameClaimsTests(ClusterScenes mode) { _mode = mode; }

        private bool Shared => _mode == ClusterScenes.Shared;

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _moverPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ConformanceMesh.Worker W1 => _mesh[0];

        /// <summary>Records what an origin shift tells a behaviour.</summary>
        private sealed class ShiftProbe : NetworkBehaviour
        {
            public readonly List<Vector3> Deltas = new List<Vector3>();

            public override void OnOriginShifted(Vector3 delta) => Deltas.Add(delta);
        }

        [SetUp]
        public void SetUp() => Build();

        private void Build()
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.DefaultClusterScenes = _mode;
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _material = new PhysicsMaterial("crate") { staticFriction = 0.6f, dynamicFriction = 0.6f, bounciness = 0f };
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * 1000f;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _scope = ContainerRegistry.RegisterRuntime(930, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "claims-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var mover = ConformanceFrameBodiesTests.CratePrefab("mover", 1f, 60f, _material);
            mover.AddComponent<ShiftProbe>();
            _moverPrefab = _mesh.RegisterPrefab(mover);

            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
        }

        [TearDown]
        public void TearDown() => Teardown();

        private void Teardown()
        {
            PhysicsFrames.ClaimsEnabled = true;
            PhysicsFrames.ClusterPassTicks = _passTicks;
            _mesh.Dispose();
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.DefaultClusterScenes = ClusterScenes.Separate;
            PhysicsFrames.SceneDisposer = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
            if (_material != null) Object.DestroyImmediate(_material);
        }

        private PhysicsFrame Frame => _planet.Carried.Frame;
        private float Reach => Frame.ClusterReach;

        private Container AddChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            return chunk;
        }

        /// <summary>A leased chunk at <paramref name="center"/>, with a 200 m slab of ground on its centre plane, tilted by 3 degrees.</summary>
        private Container AddGroundChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = AddChunk(runtimeId, center);
            var ground = new GameObject("ground");
            ground.transform.SetParent(chunk.transform, false);
            ground.transform.localPosition = new Vector3(0f, -0.5f, 0f);
            ground.transform.localRotation = Quaternion.Euler(0f, 0f, 3f);
            ground.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            return chunk;
        }

        private NetworkIdentity CrateOnGround(Container chunk, float x, float z, ushort prefab = 0) =>
            ConformanceFrameBodiesTests.SpawnIn(W1, prefab == 0 ? _cratePrefab : prefab, chunk, new Vector3(x, 0.56f + x * Mathf.Tan(3f * Mathf.Deg2Rad), z), Quaternion.Euler(0f, 0f, 3f));

        private void Tick(int ticks)
        {
            for (int i = 0; i < ticks; i++) W1.Tick(_tick++);
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>
        /// The invariants after a pass: claims are disjoint and hold every member of their cluster; members (and the
        /// entities under them) of different clusters are at least the reach apart in simulation space. The closest pair.
        /// </summary>
        private double CheckClaims(string when)
        {
            var frame = Frame;
            var clusters = frame.Clusters;
            if (clusters.Count < 2) return double.MaxValue;
            double unit = frame.ClaimUnit;
            Assert.That(unit, Is.GreaterThan(0.0), $"{when}: a frame of {clusters.Count} clusters has claims");
            int cells = 0;
            var points = new List<(FrameCluster, Vector3, string)>();
            foreach (var c in clusters)
            {
                if (c.Members.Count == 0) continue;
                Assert.IsTrue(c.HasClaim, $"{when}: cluster {frame.IndexOfCluster(c)} with members holds a claim");
                cells += c.ClaimSize.x * c.ClaimSize.y * c.ClaimSize.z;
                for (int x = c.ClaimLo.x; x < c.ClaimLo.x + c.ClaimSize.x; x++)
                    for (int y = c.ClaimLo.y; y < c.ClaimLo.y + c.ClaimSize.y; y++)
                        for (int z = c.ClaimLo.z; z < c.ClaimLo.z + c.ClaimSize.z; z++)
                            Assert.AreSame(c, frame.ClaimCells[new Vector3Int(x, y, z)], $"{when}: the lattice cell is the claim's");
                foreach (var m in new List<Transform>(c.Members))
                {
                    var p = m.position;
                    var lo = (Vector3)c.ClaimLo * (float)unit;
                    var hi = (Vector3)(c.ClaimLo + c.ClaimSize) * (float)unit;
                    Assert.IsTrue(p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z,
                        $"{when}: {m.name} at {p} is inside its cluster's claim {lo}..{hi}");
                    points.Add((c, p, m.name));
                    foreach (var id in m.GetComponentsInChildren<NetworkIdentity>()) points.Add((c, id.transform.position, id.name));
                }
            }
            Assert.AreEqual(cells, frame.ClaimCells.Count, $"{when}: no lattice cell is held twice or by a cluster without members");
            double closest = double.MaxValue;
            for (int i = 0; i < points.Count; i++)
                for (int j = i + 1; j < points.Count; j++)
                {
                    if (points[i].Item1 == points[j].Item1) continue;
                    double d = (points[i].Item2 - points[j].Item2).magnitude;
                    closest = Math.Min(closest, d);
                    Assert.That(d, Is.GreaterThanOrEqualTo(Reach), $"{when}: {points[i].Item3} and {points[j].Item3} of different clusters are {d:0} m apart in simulation space");
                }
            return closest;
        }

        /// <summary>The frame-local direction from <paramref name="from"/>'s claim to <paramref name="to"/>'s along their farthest-apart axis: growing that way, one meets the other.</summary>
        private static Vector3 Toward(FrameCluster from, FrameCluster to)
        {
            var d = (Vector3)(2 * to.ClaimLo + to.ClaimSize - 2 * from.ClaimLo - from.ClaimSize);
            if (Math.Abs(d.x) >= Math.Abs(d.y) && Math.Abs(d.x) >= Math.Abs(d.z)) return new Vector3(Math.Sign(d.x), 0f, 0f);
            if (Math.Abs(d.y) >= Math.Abs(d.z)) return new Vector3(0f, Math.Sign(d.y), 0f);
            return new Vector3(0f, 0f, Math.Sign(d.z));
        }

        // ------------------------------------------------------------------------------------ 1: a reach apart, always

        [Test]
        public void MembersOfDifferentClustersStayAReachApartThroughMergesSplitsAndAReclaim()
        {
            const float span = 12_288f;
            var a = AddGroundChunk(8300, new Vector3(1_024f, 0f, 0f));
            var b = AddGroundChunk(8301, new Vector3(1_024f + span, 0f, 0f));
            var c = AddGroundChunk(8302, new Vector3(1_024f, 0f, span));
            for (int i = 0; i < 10; i++) CrateOnGround(a, -20f + 4f * i, 0f);
            for (int i = 0; i < 3; i++) CrateOnGround(b, -4f + 4f * i, 0f);
            CrateOnGround(c, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assert.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(3), "three places, three clusters");
            double closest = CheckClaims("after the layout");

            // A mover flies from A through B and on: it joins B's cluster and leaves A's and B's.
            NetworkIdentity mover = null;
            W1.Act(() =>
            {
                mover = NetworkPrefabs.Instantiate(_moverPrefab, Vector3.zero, Quaternion.identity, _planet.Carried.ContentRoot);
                W1.Instance.SpawnServerDriven(mover, _planet.Carried);
                mover.PlaceInFrame(_planet.Carried, new Double3(1_024.0 + 300.0, 50.0, 600.0), Quaternion.identity);
            });
            var body = mover.GetComponent<Rigidbody>();
            body.useGravity = false;
            body.linearDamping = 0f;
            body.angularDamping = 0f;
            body.position = mover.transform.position;
            body.linearVelocity = new Vector3(800f, 0f, 0f);
            var cluster = Frame.ClusterOf(mover);
            int changes = 0, passes = 0;
            int flight = NetworkTime.SecondsToTicks((span + 8_000.0) / 800.0);
            for (int t = 0; t < flight; t++)
            {
                Tick(1);
                var now = Frame.ClusterOf(mover);
                if (now != cluster) { changes++; cluster = now; }
                if (Frame.SincePass == 0) { passes++; closest = Math.Min(closest, CheckClaims($"pass at tick {_tick - 1}")); }
            }
            Assert.That(changes, Is.GreaterThanOrEqualTo(3), "the mover joined and left clusters");

            // C grows chunk by chunk towards A's claim until its claim meets A's: one of them takes a new one.
            var moves = 0;
            var growth = Toward(Frame.ClusterOf(c), Frame.ClusterOf(a)) * 2_048f;
            for (int i = 1; i <= 16 && moves == 0; i++)
            {
                var owners = new Dictionary<FrameCluster, (Vector3Int, Vector3Int)>();
                foreach (var k in Frame.Clusters) if (k.HasClaim) owners[k] = (k.ClaimLo, k.ClaimSize);
                AddChunk(8310UL + (ulong)i, new Vector3(1_024f, 0f, span) + growth * i);
                foreach (var kv in owners)
                {
                    var k = kv.Key;
                    if (k.Released || !k.HasClaim) continue;
                    var (lo, size) = kv.Value;
                    bool overlaps = k.ClaimLo.x < lo.x + size.x && k.ClaimLo.x + k.ClaimSize.x > lo.x
                                    && k.ClaimLo.y < lo.y + size.y && k.ClaimLo.y + k.ClaimSize.y > lo.y
                                    && k.ClaimLo.z < lo.z + size.z && k.ClaimLo.z + k.ClaimSize.z > lo.z;
                    if (!overlaps) moves++;
                }
                Tick(PhysicsFrames.ClusterPassTicks);
                passes++;
                closest = Math.Min(closest, CheckClaims($"growth {i}"));
            }
            TestContext.WriteLine($"{passes} passes checked; {changes} cluster changes of the mover; {moves} re-claims; {Frame.Clusters.Count} clusters; the closest two members of different clusters {closest:0} m apart (reach {Reach} m)");
            Assert.That(moves, Is.GreaterThanOrEqualTo(1), "a cluster that grew into another's claim made one of them take a new claim");
        }

        // ------------------------------------------------------------------------------------ 2: one cluster, as before

        private List<string> RunOneCluster(out int shifted)
        {
            shifted = 0;
            // One cluster 8 km long (touching chunks), a crowd at one end and a kinematic body carried along it, its
            // origin following (shifts happen); conversions asked of the frame outside a callback.
            var record = new List<string>();
            var chunks = new List<Container>();
            for (int i = 0; i < 5; i++) chunks.Add(AddGroundChunk(8320UL + (ulong)i, new Vector3(2_048f * i, Top, 0f)));
            // Kinematic: what is compared is Nebula's arithmetic, not two runs of PhysX.
            for (int i = 0; i < 6; i++) CrateOnGround(chunks[0], -10f + 4f * i, 0f).GetComponent<Rigidbody>().isKinematic = true;
            var carried = W1.SpawnServerDriven(_moverPrefab, _planet.Carried, Vector3.zero, Quaternion.identity);
            carried.GetComponent<Rigidbody>().isKinematic = true;
            for (int t = 0; t < 400; t++)
            {
                var at = new Double3(25.0 * t, Top + 20.0, 5.0);
                W1.Act(() => carried.PlaceInFrame(_planet.Carried, at, Quaternion.identity));
                Tick(1);
                var frame = Frame;
                var s = frame.LocalToSimulation(at);
                if (frame.Clusters[0].Origin != Double3.Zero) shifted++;
                record.Add($"{t} clusters {frame.Clusters.Count} origin {frame.Clusters[0].Origin} s {s.x:R},{s.y:R},{s.z:R} back {frame.SimulationToLocalPrecise(s)}");
                var root = frame.Clusters[0].Root;
                for (int i = 0; i < root.childCount; i++)
                {
                    var m = root.GetChild(i);
                    record.Add($"  {m.name} {m.localPosition.x:R},{m.localPosition.y:R},{m.localPosition.z:R} {m.localRotation}");
                    foreach (var id in m.GetComponentsInChildren<NetworkIdentity>())
                        record.Add($"    {id.name} {id.transform.position.x:R},{id.transform.position.y:R},{id.transform.position.z:R}");
                }
            }
            return record;
        }

        [Test]
        public void AFrameOfOneClusterIsBitForBitAsWithoutClaims()
        {
            var with = RunOneCluster(out int shifts);
            Teardown();
            _tick = 1;
            PhysicsFrames.ClaimsEnabled = false;
            Build();
            var without = RunOneCluster(out _);
            PhysicsFrames.ClaimsEnabled = true;
            Assert.AreEqual(without.Count, with.Count, "the same members every tick");
            for (int i = 0; i < with.Count; i++) Assert.AreEqual(without[i], with[i], $"line {i}");
            TestContext.WriteLine($"{with.Count} values compared bit for bit over 400 ticks; {shifts} ticks with the origin away from zero");
            Assert.That(shifts, Is.GreaterThan(0), "the origin followed the carried body (so shifts were compared too)");
        }

        // ------------------------------------------------------------------------------------ 3: a position names its cluster

        [Test]
        public void OutsideACallbackAPositionNamesItsCluster()
        {
            var places = new[] { new Vector3(0f, Top, 0f), new Vector3(60_000f, Top, 0f), new Vector3(0f, Top, 60_000f), new Vector3(-60_000f, Top, -30_000f) };
            var crates = new List<NetworkIdentity>();
            for (int i = 0; i < places.Length; i++)
            {
                var chunk = AddGroundChunk(8330UL + (ulong)i, places[i]);
                crates.Add(CrateOnGround(chunk, 0f, 0f));
                crates.Add(CrateOnGround(chunk, 30f, 10f));
            }
            Tick(NetworkTime.SecondsToTicks(1.5));
            Assert.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(4), "a cluster per place");
            CheckClaims("settled");
            Assert.IsNull(PhysicsFrames.Current, "outside every callback");
            double worst = 0.0;
            var seen = new HashSet<FrameCluster>();
            foreach (var crate in crates)
            {
                var cluster = Frame.ClusterOf(crate);
                seen.Add(cluster);
                var p = crate.transform.position;
                var local = Frame.SimulationToLocalPrecise(p);
                worst = Math.Max(worst, Distance(local, crate.FramePosition));
                Assert.That(Distance(local, crate.FramePosition), Is.LessThan(1e-3), $"{crate}: SimulationToLocalPrecise(transform.position) is its frame position");
                Assert.AreSame(cluster, Frame.ClusterAtSimulation(p), $"{crate}: ClusterAtSimulation names its cluster");
                Assert.AreEqual(cluster.PhysicsScene, Frame.PhysicsSceneAt(p), $"{crate}: PhysicsSceneAt is its scene");
                var down = -(Vector3)Vector3.up;
                Assert.IsTrue(Frame.PhysicsSceneAt(p).Raycast(p, down, out var hit, 5f), $"{crate}: a ray down through PhysicsSceneAt hits something");
                Assert.AreEqual("ground", hit.collider.name, $"{crate}: the ground under it");
            }
            TestContext.WriteLine($"{crates.Count} crates in {seen.Count} clusters: SimulationToLocalPrecise(transform.position) within {worst * 1000:0.000} mm of the frame position");
            Assert.That(seen.Count, Is.GreaterThanOrEqualTo(4));
        }

        // ------------------------------------------------------------------------------------ 4: inside a callback, as before

        [Test]
        public void InsideACallbackConversionsGoThroughTheEntitysCluster()
        {
            var home = AddGroundChunk(8340, new Vector3(0f, Top, 0f));
            var away = AddGroundChunk(8341, new Vector3(20_000f, Top, 0f));
            var entity = CrateOnGround(home, 0f, 0f);
            CrateOnGround(away, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            var homeCluster = Frame.ClusterOf(entity);
            Assume.That(Frame.ClusterOf(away), Is.Not.SameAs(homeCluster), "the far place is another cluster");
            var target = entity.FramePosition + new Double3(20_000.0, 0.0, 0.0); // where the other cluster sits
            using (PhysicsFrames.Enter(entity))
            {
                var s = Frame.LocalToSimulation(target);
                var offset = s - entity.transform.position;
                var expected = (target - entity.FramePosition).ToVector3();
                double error = (offset - expected).magnitude / expected.magnitude;
                TestContext.WriteLine($"20 km away through the entity's cluster: {offset} for {expected} ({error * 100:0.0000} %)");
                Assert.That(error, Is.LessThan(1e-3), "the right direction and distance to 0.1 %");
                Assert.That(Distance(Frame.SimulationToLocalPrecise(s), target), Is.LessThan(0.01), "local to simulation and back");
                Assert.AreSame(homeCluster, Frame.ClusterAtSimulation(s), "inside a callback the position is in the entity's cluster's space");
                var sf = Frame.LocalToSimulation(target.ToVector3());
                Assert.That(Distance(Double3.From(Frame.SimulationToLocal(sf)), target), Is.LessThan(0.05), "and in float");
            }
        }

        // ------------------------------------------------------------------------------------ 5: a reserved place

        [Test]
        public void APlaceNearNoClusterIsReservedAndWhatIsPutThereStandsThere()
        {
            var a = AddGroundChunk(8350, new Vector3(0f, Top, 0f));
            var b = AddGroundChunk(8351, new Vector3(60_000f, Top, 0f));
            CrateOnGround(a, 0f, 0f);
            CrateOnGround(b, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(0.5));
            int before = Frame.Clusters.Count;

            // By setting the container from where the transform is (a spawn at the returned position).
            var p = new Double3(30_000.0, Top + 30_000.0, 0.0); // 30 km from both
            var s = Frame.LocalToSimulation(p);
            Assert.AreEqual(1, Frame.ReservationCount, "a place is reserved (NEB-512: a claim, no cluster until something comes)");
            Assert.AreEqual(before, Frame.Clusters.Count, "no cluster yet");
            NetworkIdentity spawned = null;
            W1.Act(() =>
            {
                spawned = NetworkPrefabs.Instantiate(_cratePrefab, s, Quaternion.identity, null);
                W1.Instance.SpawnServerDriven(spawned, _planet.Carried);
            });
            spawned.GetComponent<Rigidbody>().isKinematic = true;
            var cluster = Frame.ClusterOf(spawned);
            TestContext.WriteLine($"spawned at {s}: frame position {spawned.FramePosition}, {Distance(spawned.FramePosition, p) * 1000:0.000} mm from the place; cluster {Frame.IndexOfCluster(cluster)} of {Frame.Clusters.Count}");
            Assert.That(Distance(spawned.FramePosition, p), Is.LessThan(1e-3), "what was spawned at the returned position stands at the place");
            Assert.AreNotSame(Frame.ClusterOf(a), cluster, "in a cluster of its own");
            Assert.AreNotSame(Frame.ClusterOf(b), cluster);

            // By Attach, and under ContentRootAt.
            var q = new Double3(-30_000.0, Top, 40_000.0);
            var sq = Frame.LocalToSimulation(q);
            var go = new GameObject("placed");
            var root = _planet.Carried.ContentRootAt(q);
            go.transform.SetParent(root, false);
            go.transform.position = sq;
            Assert.That(Distance(Frame.LocalOf(go.transform), q), Is.LessThan(1e-3), "under ContentRootAt at the returned position it stands at the place");
            var attached = new GameObject("attached");
            Frame.Attach(attached.transform, q + new Double3(5.0, 0.0, 0.0));
            Assert.AreSame(Frame.ClusterOf(go.transform), Frame.ClusterOf(attached.transform), "Attach beside it joins the same cluster");

            // A reservation nothing uses goes after a few passes.
            Tick(PhysicsFrames.ClusterPassTicks);
            int withUsed = Frame.Clusters.Count;
            var unused = new Double3(0.0, -Top, 0.0);
            int reservations = Frame.ReservationCount;
            Frame.LocalToSimulation(unused);
            Assert.AreEqual(reservations + 1, Frame.ReservationCount, "reserved");
            Assert.AreEqual(withUsed, Frame.Clusters.Count, "with no cluster");
            Tick(PhysicsFrames.ClusterPassTicks * (PhysicsFrames.ReservedPasses + 2));
            Assert.AreEqual(0, Frame.ReservationCount, "an unused reservation is released");
            Assert.AreEqual(withUsed, Frame.Clusters.Count);
            Assert.That(Distance(spawned.FramePosition, p), Is.LessThan(1e-3), "and what was placed stays");
            CheckClaims("at the end");
            Object.DestroyImmediate(go);
            Object.DestroyImmediate(attached);
        }

        // ------------------------------------------------------------------------------------ 6: a re-claim is an origin shift

        [Test]
        public void AReclaimKeepsSleepVelocityAndFramePositions()
        {
            var heavy = AddGroundChunk(8360, new Vector3(0f, 0f, 0f));
            for (int i = 0; i < 12; i++) CrateOnGround(heavy, -24f + 4f * i, 0f);
            var light = AddGroundChunk(8361, new Vector3(0f, 0f, 12_288f));
            var sleeper = CrateOnGround(light, 0f, 0f, _moverPrefab);
            var flyer = CrateOnGround(light, 40f, 40f);
            Tick(NetworkTime.SecondsToTicks(2.0));
            Assume.That(sleeper.GetComponent<Rigidbody>().IsSleeping(), Is.True, "the sleeper settled");
            var lightCluster = Frame.ClusterOf(sleeper);
            Assume.That(Frame.ClusterOf(heavy), Is.Not.SameAs(lightCluster));
            var fb = flyer.GetComponent<Rigidbody>();
            fb.useGravity = false;
            fb.linearVelocity = new Vector3(1f, 2f, 3f);
            fb.angularVelocity = new Vector3(0f, 0.5f, 0f);
            var probe = sleeper.GetComponent<ShiftProbe>();

            // The light cluster grows towards the heavy one's claim chunk by chunk until its claim would meet it.
            bool reclaimed = false;
            var growth = Toward(lightCluster, Frame.ClusterOf(heavy)) * 2_048f;
            for (int i = 1; i <= 12 && !reclaimed; i++)
            {
                var lo = lightCluster.ClaimLo;
                var size = lightCluster.ClaimSize;
                var sleeperAt = sleeper.FramePosition;
                var flyerAt = flyer.FramePosition;
                var simBefore = sleeper.transform.position;
                probe.Deltas.Clear();
                AddChunk(8370UL + (ulong)i, new Vector3(0f, 0f, 12_288f) + growth * i);
                if (lightCluster.Released) break;
                bool overlaps = lightCluster.ClaimLo.x < lo.x + size.x && lightCluster.ClaimLo.x + lightCluster.ClaimSize.x > lo.x
                                && lightCluster.ClaimLo.y < lo.y + size.y && lightCluster.ClaimLo.y + lightCluster.ClaimSize.y > lo.y
                                && lightCluster.ClaimLo.z < lo.z + size.z && lightCluster.ClaimLo.z + lightCluster.ClaimSize.z > lo.z;
                if (overlaps) continue;
                reclaimed = true;
                var moved = sleeper.transform.position - simBefore;
                TestContext.WriteLine($"growth {i}: the light cluster's claim {lo}+{size} -> {lightCluster.ClaimLo}+{lightCluster.ClaimSize}; members moved {moved} in simulation space; OnOriginShifted {string.Join(", ", probe.Deltas)}; " +
                                      $"sleeper {Distance(sleeper.FramePosition, sleeperAt) * 1000:0.0000} mm, flyer {Distance(flyer.FramePosition, flyerAt) * 1000:0.0000} mm in the frame");
                Assert.That(probe.Deltas.Count, Is.EqualTo(1), "OnOriginShifted once");
                Assert.That((probe.Deltas[0] - moved).magnitude, Is.LessThan(1e-2f), "with the delta it moved by");
                Assert.IsTrue(sleeper.GetComponent<Rigidbody>().IsSleeping(), "the sleeper sleeps");
                Assert.That((fb.linearVelocity - new Vector3(1f, 2f, 3f)).magnitude, Is.LessThan(1e-4f), "the flyer's velocity is kept");
                Assert.That((fb.angularVelocity - new Vector3(0f, 0.5f, 0f)).magnitude, Is.LessThan(1e-4f), "and its spin");
                Assert.That(Distance(sleeper.FramePosition, sleeperAt), Is.LessThan(2e-3), "frame positions kept to float precision");
                Assert.That(Distance(flyer.FramePosition, flyerAt), Is.LessThan(2e-3));
            }
            Assert.IsTrue(reclaimed, "the light cluster took a new claim");
            Tick(PhysicsFrames.ClusterPassTicks);
            CheckClaims("after the re-claim");
        }

        // ------------------------------------------------------------------------------------ the layout

        [Test]
        public void TheLayoutOfManyOneCellClusters()
        {
            var lines = new List<string>();
            foreach (float reach in new[] { 2048f, 3072f })
                foreach (int n in new[] { 27, 80, 216 })
                {
                    var frame = Frame;
                    frame.ClusterReach = reach;
                    var made = new List<GameObject>();
                    try
                    {
                        // n places 24 km apart on a cube grid, each one member in the middle of a cell.
                        int side = (int)Math.Ceiling(Math.Pow(n, 1.0 / 3.0) - 1e-9);
                        for (int i = 0; i < n; i++)
                        {
                            var go = new GameObject("one");
                            made.Add(go);
                            int x = i % side, y = i / side % side, z = i / (side * side);
                            frame.Attach(go.transform, new Double3((x - side / 2) * 24_576.0 + reach * 0.5, (y - side / 2) * 24_576.0 + reach * 0.5, (z - side / 2) * 24_576.0 + reach * 0.5));
                        }
                        PhysicsFrames.PassOver(frame);
                        PhysicsFrames.PassOver(frame);
                        int claimed = 0;
                        double farthest = 0.0;
                        foreach (var c in frame.Clusters)
                        {
                            if (!c.HasClaim) continue;
                            claimed++;
                            var lo = c.ClaimLo;
                            var hi = c.ClaimLo + c.ClaimSize;
                            double fx = Math.Max(Math.Abs(lo.x), Math.Abs(hi.x)), fy = Math.Max(Math.Abs(lo.y), Math.Abs(hi.y)), fz = Math.Max(Math.Abs(lo.z), Math.Abs(hi.z));
                            farthest = Math.Max(farthest, Math.Sqrt(fx * fx + fy * fy + fz * fz) * frame.ClaimUnit);
                        }
                        double step = Math.Pow(2.0, Math.Floor(Math.Log(farthest, 2.0)) - 23.0);
                        lines.Add($"| {n} | {reach:0} | {farthest / 1000.0:0.0} km | {step * 1000.0:0.00} mm |");
                        Assert.That(claimed, Is.GreaterThanOrEqualTo(n), $"{n} clusters at reach {reach}: each holds a claim");
                        CheckClaims($"{n} at reach {reach}");
                    }
                    finally
                    {
                        foreach (var go in made) if (go != null) Object.DestroyImmediate(go);
                        PhysicsFrames.PassOver(frame);
                        PhysicsFrames.PassOver(frame);
                    }
                }
            TestContext.WriteLine("| clusters | reach (m) | farthest claim corner | float step there |");
            foreach (var line in lines) TestContext.WriteLine(line);
        }
    }
}
