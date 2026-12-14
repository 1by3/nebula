using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 95 (<c>docs/frame-clusters.md</c> 8o, D37 to D41, NEB-525): nothing a worker simulates in a
    /// clustered frame sits far from Unity's origin in its cluster's simulation space. A ship drops in 50 km from a town
    /// resting on a planet, flies to it leasing ground chunks under it (so it is never alone in its cluster), rests beside
    /// it, and leaves. Every tick: each simulated body's distance from Unity's origin in its cluster's simulation space;
    /// each resting crate's step in the frame and whether it woke; the clusters' origin moves.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes. Both scene modes. The reach is Holoverse's, 3,072 m.
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceClusterOriginTests
    {
        private readonly ClusterScenes _mode;

        public ConformanceClusterOriginTests(ClusterScenes mode) { _mode = mode; }

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;
        private const float Reach = 3072f;
        private const double Millimetre = 1e-3;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _shipPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ulong _nextChunk = 9500;
        private readonly Dictionary<int, Container> _trail = new Dictionary<int, Container>();
        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame Frame => _planet.Carried.Frame;

        /// <summary>Moves its entity by <see cref="Velocity"/> in simulation space every tick, as a kinematic ship would.</summary>
        private sealed class Cruise : NetworkBehaviour
        {
            public Vector3 Velocity;
            public override void NetworkTick(uint tick, float deltaTime) => transform.position += Velocity * deltaTime;
        }

        [SetUp]
        public void SetUp()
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
            _scope = ContainerRegistry.RegisterRuntime(961, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "cluster-origin-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var ship = ConformanceFrameBodiesTests.CratePrefab("ship", 8f, 20000f, _material);
            ship.GetComponent<Rigidbody>().isKinematic = true;
            ship.AddComponent<Cruise>();
            _shipPrefab = _mesh.RegisterPrefab(ship);
            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
            Frame.ClusterReach = Reach;
            _trail.Clear();
        }

        [TearDown]
        public void TearDown()
        {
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

        // ------------------------------------------------------------------------------------ helpers

        private Container Chunk(Vector3 center, int colliders)
        {
            var chunk = ContainerRegistry.RegisterRuntime(_nextChunk++,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            for (int i = 0; i < colliders; i++)
            {
                var slab = new GameObject("ground");
                slab.transform.SetParent(chunk.transform, false);
                slab.transform.localPosition = new Vector3(i * 60f - 60f, -0.5f, 0f);
                slab.AddComponent<BoxCollider>().size = new Vector3(i == 0 ? 200f : 50f, 1f, i == 0 ? 200f : 50f);
            }
            return chunk;
        }

        /// <summary>
        /// The ground chunks a ship leases on its way, as an allocator would: the one under it and the next ahead, each
        /// with a few colliders, released two reaches behind it. They make the ship's cluster heavier than the town's.
        /// </summary>
        private void KeepTrail(double x)
        {
            int at = (int)Math.Round(x / Reach);
            for (int k = at - 1; k <= at + 1; k++)
            {
                if (Math.Abs(k) <= 1 || _trail.ContainsKey(k)) continue; // the town's own ground stands at k = 0
                _trail[k] = Chunk(new Vector3(k * Reach, Top, 0f), 6);
            }
            foreach (var k in new List<int>(_trail.Keys))
            {
                if (Math.Abs(k - x / Reach) <= 2.0) continue;
                var chunk = _trail[k];
                _trail.Remove(k);
                ContainerRegistry.UnregisterRuntime(chunk.RuntimeId);
                if (chunk != null) Object.DestroyImmediate(chunk.gameObject);
            }
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>
        /// Where a body really is in the frame: its body's pose in its cluster's simulation space (a float there) plus the
        /// cluster's origin, in double. Unlike <see cref="NetworkIdentity.FramePosition"/>, composed from local poses, it
        /// shows the float rounding a re-placement far from Unity's origin gives a body.
        /// </summary>
        private Double3 Physical(NetworkIdentity e) => Frame.ClusterOf(e).MemberOrigin + Double3.From(e.GetComponent<Rigidbody>().position);

        /// <summary>What one phase of the flight measured.</summary>
        private sealed class Phase
        {
            public string Name;
            public double TownFarthest, ShipFarthest, CrateStep, WorstOver = double.MinValue;
            public string WorstOverAt;
            public int Woken, Ticks;
            public long OriginShifts, Moves;
            public override string ToString() =>
                $"{Name}: {Ticks} ticks, town bodies at most {TownFarthest:0} m from Unity's origin, ship {ShipFarthest:0} m, worst against the bound {WorstOver:0} m ({WorstOverAt}), worst resting-crate step {CrateStep * 1000:0.0000} mm, woken {Woken}, origin shifts {OriginShifts}, member moves {Moves}";
        }

        private sealed class Flight
        {
            public NetworkIdentity Ship;
            public List<NetworkIdentity> Crates = new List<NetworkIdentity>();
            public Double3[] Last;
            public bool[] Slept;
        }

        private Phase Fly(Flight f, string name, Vector3 velocity, double untilX, int restTicks = 0)
        {
            var p = new Phase { Name = name };
            var cruise = f.Ship.GetComponent<Cruise>();
            long shifts = PhysicsFrames.ClusterOriginShifts, moves = PhysicsFrames.ClusterMemberMoves;
            int guard = 0;
            while (true)
            {
                double x = f.Ship.FramePosition.X;
                bool moving = velocity != Vector3.zero && (velocity.x < 0f ? x > untilX : x < untilX);
                if (!moving && p.Ticks >= restTicks) break;
                cruise.Velocity = moving ? velocity : Vector3.zero;
                if (moving) KeepTrail(x);
                W1.Tick(_tick++);
                p.Ticks++;
                Assert.Less(++guard, 200_000, "the flight ends");
                p.ShipFarthest = Math.Max(p.ShipFarthest, f.Ship.transform.position.magnitude);
                Check(f, f.Ship, p);
                foreach (var crate in f.Crates) Check(f, crate, p);
                for (int i = 0; i < f.Crates.Count; i++)
                {
                    var crate = f.Crates[i];
                    p.TownFarthest = Math.Max(p.TownFarthest, crate.transform.position.magnitude);
                    var now = Physical(crate);
                    p.CrateStep = Math.Max(p.CrateStep, Distance(now, f.Last[i]));
                    f.Last[i] = now;
                    bool asleep = crate.GetComponent<Rigidbody>().IsSleeping();
                    if (f.Slept[i] && !asleep) p.Woken++;
                    f.Slept[i] = asleep;
                }
            }
            p.OriginShifts = PhysicsFrames.ClusterOriginShifts - shifts;
            p.Moves = PhysicsFrames.ClusterMemberMoves - moves;
            cruise.Velocity = Vector3.zero;
            Debug.Log($"[cluster-origin] {_mode}: {p}; clusters {Frame.Clusters.Count}, FarthestSimulated {Frame.FarthestSimulated:0} m");
            return p;
        }

        /// <summary>
        /// D37's bound for one body: <see cref="PhysicsFrames.OriginShiftThreshold"/> plus its distance from the bulk of
        /// what its cluster simulates (D43; at most the extent, half of it for two bodies; D5: a cluster is never cut), plus, in a frame of several clusters, the distance of the place
        /// its claim may take: the cluster that held the frame's origin keeps where it is, any other sits at most
        /// <see cref="PhysicsFrames.ClaimSlack"/> beyond the free place nearest Unity's origin, two claim cells out in a
        /// frame of two. Records how far under (negative) or over the bound the body is.
        /// </summary>
        private void Check(Flight f, NetworkIdentity body, Phase p)
        {
            var cluster = Frame.ClusterOf(body);
            var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var hi = -lo;
            int n = 0;
            foreach (var e in f.Crates) Grow(e);
            Grow(f.Ship);
            void Grow(NetworkIdentity e)
            {
                if (Frame.ClusterOf(e) != cluster) return;
                n++;
                lo = Vector3.Min(lo, e.transform.position);
                hi = Vector3.Max(hi, e.transform.position);
            }
            // The origin centres on the bulk (D43): the box's centre for one or two bodies, the median for more, which a
            // straggler may stand the whole extent from.
            double bound = PhysicsFrames.OriginShiftThreshold + (hi - lo).magnitude * (n >= 3 ? 1.0 : 0.5);
            if (Frame.ClaimUnit > 0.0 && cluster != Frame.Anchor) bound += (2.0 + PhysicsFrames.ClaimSlack(Frame)) * Frame.ClaimUnit;
            double over = body.transform.position.magnitude - bound;
            if (over > p.WorstOver) { p.WorstOver = over; p.WorstOverAt = $"{body.name} at tick {p.Ticks}, bound {bound:0} m"; }
        }

        // ------------------------------------------------------------------------------------ the scenario

        [Test]
        public void ATownStaysNearItsOriginWhileAShipTravelsMergesRestsAndSplits()
        {
            // The town: its ground, three crates at rest, alone in the frame (one cluster, its origin on it).
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            var f = new Flight();
            for (int i = 0; i < 3; i++) f.Crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(i * 3f - 3f, 0.5f, 0.2f)));
            for (int i = 0; i < NetworkTime.SecondsToTicks(3.0); i++) W1.Tick(_tick++);
            f.Last = new Double3[f.Crates.Count];
            f.Slept = new bool[f.Crates.Count];
            for (int i = 0; i < f.Crates.Count; i++)
            {
                f.Last[i] = Physical(f.Crates[i]);
                f.Slept[i] = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                Assume.That(f.Slept[i], Is.True, "the town's crates rest and sleep");
            }
            // A ship drops out 50 km east, 150 m up, and the chunk under it is leased.
            KeepTrail(50_000.0);
            f.Ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, new Vector3(50_000f, Top + 150f, 0f));
            var arrive = Fly(f, "arrival", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.EqualTo(2), "two clusters, claims on");
            var travel = Fly(f, "travel 50 km at 1,000 m/s", new Vector3(-1000f, 0f, 0f), 400.0);
            var merge = Fly(f, "merge and rest", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(3.0));
            Assert.AreEqual(1, Frame.Clusters.Count, "the ship and the town merged");
            var leave = Fly(f, "leave 25 km", new Vector3(1000f, 0f, 0f), 25_000.0);
            var split = Fly(f, "split and rest", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(3.0));
            Assert.AreEqual(2, Frame.Clusters.Count, "the ship split off");

            foreach (var p in new[] { arrive, travel, merge, leave, split })
            {
                Assert.That(p.WorstOver, Is.LessThanOrEqualTo(0.0), $"{p.Name}: every simulated body within D37's bound every tick ({p.WorstOverAt})");
                Assert.That(p.CrateStep, Is.LessThan(0.1 * Millimetre), $"{p.Name}: no resting crate stepped 0.1 mm");
                Assert.AreEqual(0, p.Woken, $"{p.Name}: no resting crate woke");
            }
            Assert.That(split.TownFarthest, Is.LessThan(PhysicsFrames.OriginShiftThreshold), "the town, alone again, within OriginShiftThreshold of Unity's origin");
            Assert.That(merge.TownFarthest, Is.LessThan(PhysicsFrames.OriginShiftThreshold), "and with the ship resting beside it");
            Assert.That(Frame.FarthestSimulated, Is.EqualTo(Math.Max(split.ShipFarthest, split.TownFarthest)).Within(Reach), "the runtime counter reads the same");
        }

        // ------------------------------------------------------------------------------------ scenario 96

        /// <summary>What scenario 96 measured over one leg.</summary>
        private sealed class Leg
        {
            public string Name;
            public int Ticks, Woken, OriginMovesAtRest;
            public double TownFarthest, ShipFarthest, ShipExtent, ShipMerged, MergedExtent, WorstOver = double.MinValue, CrateStep;
            public string WorstOverAt, OriginMoveAt;
            public override string ToString() =>
                $"{Name}: {Ticks} ticks, town at most {TownFarthest:0} m from Unity's origin, worst against the bound {WorstOver:0} m ({WorstOverAt}), " +
                $"town origin moved {OriginMovesAtRest} times while nothing in its cluster moved ({OriginMoveAt}), worst crate step {CrateStep * 1000:0.0000} mm, woken {Woken}, " +
                $"ship at most {ShipFarthest:0} m from Unity's origin (its cluster then {ShipExtent:0} m across), {ShipMerged:0} m while in the town's cluster ({MergedExtent:0} m across)";
        }

        /// <summary>
        /// One leg of scenario 96: the ship cruises at <paramref name="velocity"/> until its frame position passes
        /// <paramref name="until"/> along the velocity (or rests <paramref name="rest"/> ticks). Every tick: while the town's
        /// cluster simulates the most of the frame's clusters (D41), each town crate stands within
        /// <see cref="PhysicsFrames.OriginShiftThreshold"/> plus half the extent of what that cluster simulates of Unity's
        /// origin (plus what the ship moved since the last cluster pass, when it is in the town's cluster); and while the town's cluster holds only the resting town, now and the tick before, its origin does not move.
        /// </summary>
        private Leg Pass(Flight f, List<NetworkIdentity> others, string name, Vector3 velocity, Vector3 until, int rest = 0)
        {
            var leg = new Leg { Name = name };
            var cruise = f.Ship.GetComponent<Cruise>();
            var direction = velocity.normalized;
            FrameCluster lastCluster = null;
            Double3 lastOrigin = default;
            bool lastAlone = false;
            while (true)
            {
                var at = f.Ship.FramePosition;
                double ahead = velocity == Vector3.zero ? 0.0
                    : (until.x - at.X) * direction.x + (until.y - at.Y) * direction.y + (until.z - at.Z) * direction.z;
                bool moving = ahead > 0.0;
                if (!moving && leg.Ticks >= rest) break;
                cruise.Velocity = moving ? velocity : Vector3.zero;
                if (moving) KeepTrailAt(at);
                W1.Tick(_tick++);
                leg.Ticks++;
                Assert.Less(leg.Ticks, 200_000, "the leg ends");
                var town = Frame.ClusterOf(f.Crates[0]);
                bool shipIn = Frame.ClusterOf(f.Ship) == town;
                double shipAt = f.Ship.transform.position.magnitude;
                if (shipAt > leg.ShipFarthest)
                {
                    leg.ShipFarthest = shipAt;
                    leg.ShipExtent = shipIn ? Frame.LargestExtent : 0.0;
                }
                if (shipIn && shipAt > leg.ShipMerged)
                {
                    leg.ShipMerged = shipAt;
                    leg.MergedExtent = Frame.LargestExtent;
                }
                // The town's cluster simulates the most: the crates (and the ship when merged) against any other cluster's.
                int townCount = f.Crates.Count + (shipIn ? 1 : 0), most = 0;
                foreach (var c in Frame.Clusters)
                {
                    if (c == town) continue;
                    int n = Frame.ClusterOf(f.Ship) == c ? 1 : 0;
                    foreach (var o in others) if (Frame.ClusterOf(o) == c) n++;
                    most = Math.Max(most, n);
                }
                if (townCount > most)
                {
                    var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                    var hi = -lo;
                    foreach (var e in f.Crates) { lo = Vector3.Min(lo, e.transform.position); hi = Vector3.Max(hi, e.transform.position); }
                    if (shipIn) { lo = Vector3.Min(lo, f.Ship.transform.position); hi = Vector3.Max(hi, f.Ship.transform.position); }
                    // The origin follows at each pass (D19): plus what the ship has moved since the last one.
                    // The origin centres on the bulk (D43): the crates' median, so the ship never pulls the town.
                    double bound = PhysicsFrames.OriginShiftThreshold + (hi - lo).magnitude * (shipIn ? 1.0 : 0.5)
                                   + (shipIn ? velocity.magnitude * PhysicsFrames.ClusterPassTicks / NetworkTime.SecondsToTicks(1.0) : 0.0);
                    foreach (var e in f.Crates)
                    {
                        double d = e.transform.position.magnitude;
                        leg.TownFarthest = Math.Max(leg.TownFarthest, d);
                        if (d - bound > leg.WorstOver) { leg.WorstOver = d - bound; leg.WorstOverAt = $"tick {leg.Ticks}, {d:0} m against {bound:0} m, {Frame.Clusters.Count} clusters"; }
                    }
                }
                // Nothing in the town's cluster moved: its origin stays.
                bool alone = !shipIn;
                if (alone && lastAlone && town == lastCluster && town.MemberOrigin != lastOrigin)
                {
                    leg.OriginMovesAtRest++;
                    leg.OriginMoveAt ??= $"tick {leg.Ticks}: {lastOrigin} to {town.MemberOrigin}";
                }
                lastCluster = town;
                lastOrigin = town.MemberOrigin;
                lastAlone = alone;
                for (int i = 0; i < f.Crates.Count; i++)
                {
                    var now = Physical(f.Crates[i]);
                    leg.CrateStep = Math.Max(leg.CrateStep, Distance(now, f.Last[i]));
                    f.Last[i] = now;
                    bool asleep = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                    if (f.Slept[i] && !asleep) leg.Woken++;
                    f.Slept[i] = asleep;
                }
            }
            cruise.Velocity = Vector3.zero;
            Debug.Log($"[cluster-origin] {_mode}: {leg}; clusters {Frame.Clusters.Count}, FarthestSimulated {Frame.FarthestSimulated:0} m");
            return leg;
        }

        /// <summary>Half the spacing of floats at <paramref name="d"/> metres from Unity's origin.</summary>
        private static double HalfSpacing(double d) => d < 1.0 ? 1e-7 : Math.Pow(2.0, Math.Floor(Math.Log(d, 2.0)) - 24.0);

        /// <summary><see cref="KeepTrail"/> for a ship anywhere on the planet's top: the chunks under it and around, off the town's.</summary>
        private void KeepTrailAt(Double3 at)
        {
            int ax = (int)Math.Round(at.X / Reach), az = (int)Math.Round(at.Z / Reach);
            for (int x = ax - 1; x <= ax + 1; x++)
                for (int z = az - 1; z <= az + 1; z++)
                {
                    if (Math.Abs(x) <= 1 && Math.Abs(z) <= 1) continue; // the town's own ground
                    int key = x * 100_003 + z;
                    if (_trail.ContainsKey(key)) continue;
                    _trail[key] = Chunk(new Vector3(x * Reach, Top, z * Reach), 6);
                }
            foreach (var key in new List<int>(_trail.Keys))
            {
                var chunk = _trail[key];
                var c = chunk.transform.localPosition;
                if (Math.Abs(c.x - at.X) <= 2.0 * Reach && Math.Abs(c.z - at.Z) <= 2.0 * Reach) continue;
                _trail.Remove(key);
                ContainerRegistry.UnregisterRuntime(chunk.RuntimeId);
                if (chunk != null) Object.DestroyImmediate(chunk.gameObject);
            }
        }

        /// <summary>
        /// Conformance scenario 96 (<c>docs/frame-clusters.md</c> 8o, D37, NEB-525 follow-up): a town resting in the middle
        /// of a frame of four clusters (three far yards with a crate each) keeps its origin while a ship with a trail of
        /// chunks comes to it, merges, leaves and splits, three times, from different sides. Scenario 95 made one pass in a
        /// frame of two.
        /// </summary>
        [Test]
        public void ATownKeepsTheMiddleThroughThreePassesInAFrameOfFourClusters()
        {
            _trail.Clear();
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            var f = new Flight();
            for (int i = 0; i < 3; i++) f.Crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(i * 3f - 3f, 0.5f, 0.2f)));
            var others = new List<NetworkIdentity>();
            foreach (var yard in new[] { new Vector3(-60_000f, Top, 0f), new Vector3(0f, Top, 60_000f), new Vector3(0f, Top, -60_000f) })
                others.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, Chunk(yard, 2), new Vector3(0f, 0.5f, 0f)));
            for (int i = 0; i < NetworkTime.SecondsToTicks(3.0); i++) W1.Tick(_tick++);
            Assume.That(Frame.Clusters.Count, Is.EqualTo(4), "the town and three yards, four clusters");
            f.Last = new Double3[f.Crates.Count];
            f.Slept = new bool[f.Crates.Count];
            for (int i = 0; i < f.Crates.Count; i++)
            {
                f.Last[i] = Physical(f.Crates[i]);
                f.Slept[i] = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                Assume.That(f.Slept[i], Is.True, "the town's crates rest and sleep");
            }
            KeepTrailAt(new Double3(30_000.0, Top, 0.0));
            f.Ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, new Vector3(30_000f, Top + 150f, 0f));
            var legs = new List<Leg>();
            int merges = 0, splits = 0;
            // Three passes: from the east, the north-east and the south, each to rest beside the town and away again.
            var ways = new[] { new Vector3(1f, 0f, 0f), new Vector3(0.7071f, 0f, 0.7071f), new Vector3(0f, 0f, -1f) };
            var beside = new Vector3(400f, Top + 150f, 0f);
            for (int pass = 0; pass < ways.Length; pass++)
            {
                var away = beside + ways[pass] * 25_000f;
                if (pass > 0)
                {
                    // Round to the next pass's side, far from the town (still split off).
                    legs.Add(Pass(f, others, $"pass {pass + 1}: round to its side", (away - f.Ship.FramePosition.ToVector3()).normalized * 1000f, away));
                }
                else legs.Add(Pass(f, others, "drop-out", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(1.0)));
                legs.Add(Pass(f, others, $"pass {pass + 1}: approach", (beside - away).normalized * 1000f, beside));
                legs.Add(Pass(f, others, $"pass {pass + 1}: merge and rest", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)));
                if (Frame.ClusterOf(f.Ship) == Frame.ClusterOf(f.Crates[0])) merges++;
                legs.Add(Pass(f, others, $"pass {pass + 1}: leave", (away - beside).normalized * 1000f, away));
                legs.Add(Pass(f, others, $"pass {pass + 1}: split and rest", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)));
                if (Frame.ClusterOf(f.Ship) != Frame.ClusterOf(f.Crates[0])) splits++;
            }
            Assert.AreEqual(3, merges, "the ship merged into the town's cluster each pass");
            Assert.AreEqual(3, splits, "and split off each time");
            Assert.AreEqual(Frame.ClusterOf(f.Crates[0]), Frame.Anchor, "the town holds the middle");
            Assert.That(Frame.FarthestInAnchor, Is.LessThan(PhysicsFrames.OriginShiftThreshold), "the runtime counter for the cluster that simulates the most");
            foreach (var leg in legs)
            {
                Assert.That(leg.WorstOver, Is.LessThanOrEqualTo(0.0), $"{leg.Name}: the town, simulating the most, within OriginShiftThreshold plus half its cluster's extent of Unity's origin every tick ({leg.WorstOverAt})");
                Assert.AreEqual(0, leg.OriginMovesAtRest, $"{leg.Name}: the town's origin does not move while nothing in its cluster moves ({leg.OriginMoveAt})");
                // A shift moves a resting body only by the rounding of its new float pose: half a float's spacing where it stands.
                Assert.That(leg.CrateStep, Is.LessThanOrEqualTo(HalfSpacing(leg.TownFarthest)), $"{leg.Name}: no resting crate stepped more than its pose's float rounding");
                Assert.AreEqual(0, leg.Woken, $"{leg.Name}: no resting crate woke");
            }
        }

        /// <summary>
        /// What the layout gives a frame of many small clusters (D42, D12): a town of three crates and 3, 19 or 199 yards
        /// of one crate each, 12 km apart, at rest. How far from Unity's origin the town's and the yards' crates stand.
        /// </summary>
        [Test, Explicit("a measure, not a check")]
        public void HowFarSmallClustersSitInFramesOfFourTwentyAndTwoHundred()
        {
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            var town = new List<NetworkIdentity>();
            for (int i = 0; i < 3; i++) town.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(i * 3f - 3f, 0.5f, 0.2f)));
            var yards = new List<NetworkIdentity>();
            int next = 0;
            foreach (int clusters in new[] { 4, 20, 200 })
            {
                while (yards.Count < clusters - 1)
                {
                    // A 16 x 16 grid 12 km apart about the town, skipping its spot; each yard at another place in its cell.
                    int gx = next % 16 - 8, gz = next / 16 - 8;
                    next++;
                    if (gx == 0 && gz == 0) continue;
                    var at = new Vector3(gx * 12_288f + (next * 389 % 3072), Top, gz * 12_288f + (next * 761 % 3072));
                    yards.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, Chunk(at, 1), new Vector3(0f, 0.5f, 0f)));
                }
                for (int i = 0; i < 90; i++) W1.Tick(_tick++);
                double townFar = 0;
                foreach (var e in town) townFar = Math.Max(townFar, e.transform.position.magnitude);
                var far = new List<double>();
                foreach (var e in yards) far.Add(e.transform.position.magnitude);
                far.Sort();
                Debug.Log($"[cluster-origin] layout {_mode}: {Frame.Clusters.Count} clusters; town {townFar:0} m from Unity's origin (FarthestInAnchor {Frame.FarthestInAnchor:0} m, anchor is the town: {Frame.Anchor == Frame.ClusterOf(town[0])}); " +
                          $"yards nearest {far[0]:0} m, median {far[far.Count / 2]:0} m, farthest {far[far.Count - 1]:0} m; FarthestSimulated {Frame.FarthestSimulated:0} m");
            }
        }

        // ------------------------------------------------------------------------------------ scenario 97

        /// <summary>What scenario 97 measured over one leg.</summary>
        private sealed class Visit
        {
            public string Name;
            public int Ticks, TownShifts, Woken;
            public double TownWorst = double.MinValue, ShipWorst = double.MinValue, TownFarthest, ShipLone, ShipBeforeSplit, StepWorst;
            public string TownWorstAt, ShipWorstAt;
            public override string ToString() =>
                $"{Name}: {Ticks} ticks; town at most {TownFarthest:0} m from Unity's origin, worst against its own bound {TownWorst:0} m ({TownWorstAt}), " +
                $"origin shifts the town's bodies got {TownShifts}, worst crate step {StepWorst * 1000:0.0000} mm, woken {Woken}; " +
                $"lone ship worst against its claim's centre bound {ShipWorst:0} m ({ShipWorstAt}), lone ship at most {ShipLone:0} m from Unity's origin, " +
                $"ship on the last tick in the town's cluster {ShipBeforeSplit:0} m";
        }

        private FrameCluster _townCluster;
        private Double3 _townOrigin;

        /// <summary>
        /// One leg of scenario 97. Every tick: the town's crates within <see cref="PhysicsFrames.OriginShiftThreshold"/> plus
        /// half the town's own extent of Unity's origin, the ship not counted (D43); every change of the town's cluster or
        /// of its origin counted (an origin shift its bodies receive); and while the ship is in a claimed cluster of its own,
        /// its distance from its claim's centre within the threshold plus half a lattice cell's diagonal, plus what it
        /// moves between two passes (D44).
        /// </summary>
        private Visit Fly97(Flight f, string name, Vector3 velocity, Vector3 until, int rest = 0)
        {
            var v = new Visit { Name = name };
            var cruise = f.Ship.GetComponent<Cruise>();
            var direction = velocity.normalized;
            double perPass = velocity.magnitude * PhysicsFrames.ClusterPassTicks / NetworkTime.SecondsToTicks(1.0);
            double unit = Frame.ClaimUnit;
            while (true)
            {
                var at = f.Ship.FramePosition;
                double ahead = velocity == Vector3.zero ? 0.0
                    : (until.x - at.X) * direction.x + (until.y - at.Y) * direction.y + (until.z - at.Z) * direction.z;
                bool moving = ahead > 0.0;
                if (!moving && v.Ticks >= rest) break;
                cruise.Velocity = moving ? velocity : Vector3.zero;
                if (moving) KeepTrailAt(at);
                var townBefore = Frame.ClusterOf(f.Crates[0]);
                bool shipWasIn = Frame.ClusterOf(f.Ship) == townBefore;
                double shipWasAt = f.Ship.transform.position.magnitude;
                W1.Tick(_tick++);
                v.Ticks++;
                Assert.Less(v.Ticks, 200_000, "the leg ends");
                var town = Frame.ClusterOf(f.Crates[0]);
                if (town != _townCluster || town.MemberOrigin != _townOrigin) v.TownShifts++;
                _townCluster = town;
                _townOrigin = town.MemberOrigin;
                bool shipIn = Frame.ClusterOf(f.Ship) == town;
                if (shipWasIn && !shipIn) v.ShipBeforeSplit = Math.Max(v.ShipBeforeSplit, shipWasAt);
                // The town, against its own bound.
                var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                var hi = -lo;
                foreach (var e in f.Crates) { lo = Vector3.Min(lo, e.transform.position); hi = Vector3.Max(hi, e.transform.position); }
                double bound = PhysicsFrames.OriginShiftThreshold + (hi - lo).magnitude * 0.5;
                foreach (var e in f.Crates)
                {
                    double d = e.transform.position.magnitude;
                    v.TownFarthest = Math.Max(v.TownFarthest, d);
                    if (d - bound > v.TownWorst) { v.TownWorst = d - bound; v.TownWorstAt = $"tick {v.Ticks}, {d:0} m against {bound:0} m, ship in the town's cluster {shipIn}"; }
                }
                // The ship alone: near its claim's centre.
                var own = Frame.ClusterOf(f.Ship);
                // From the first cluster pass after it appeared (before that it stands where its spawn put it).
                if (!shipIn && own.HasClaim && unit > 0.0 && (name != "drop-out" || v.Ticks > PhysicsFrames.ClusterPassTicks))
                {
                    var centre = new Vector3((float)((own.ClaimLo.x + own.ClaimSize.x * 0.5) * unit), (float)((own.ClaimLo.y + own.ClaimSize.y * 0.5) * unit),
                        (float)((own.ClaimLo.z + own.ClaimSize.z * 0.5) * unit));
                    double off = (f.Ship.transform.position - centre).magnitude;
                    double shipBound = PhysicsFrames.OriginShiftThreshold + unit * 0.8660254037844386 + perPass;
                    v.ShipLone = Math.Max(v.ShipLone, f.Ship.transform.position.magnitude);
                    if (off - shipBound > v.ShipWorst) { v.ShipWorst = off - shipBound; v.ShipWorstAt = $"tick {v.Ticks}, {off:0} m from its claim's centre against {shipBound:0} m, claim {own.ClaimLo}+{own.ClaimSize}"; }
                }
                for (int i = 0; i < f.Crates.Count; i++)
                {
                    var now = Physical(f.Crates[i]);
                    v.StepWorst = Math.Max(v.StepWorst, Distance(now, f.Last[i]));
                    f.Last[i] = now;
                    bool asleep = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                    if (f.Slept[i] && !asleep) v.Woken++;
                    f.Slept[i] = asleep;
                }
            }
            cruise.Velocity = Vector3.zero;
            Debug.Log($"[cluster-origin] {_mode}: {v}; clusters {Frame.Clusters.Count}, FarthestSimulated {Frame.FarthestSimulated:0} m, FarthestInAnchor {Frame.FarthestInAnchor:0} m");
            return v;
        }

        /// <summary>
        /// Conformance scenario 97 (<c>docs/frame-clusters.md</c> 8o, D43, D44, NEB-525): a town of twenty resting crates,
        /// in a frame with three far yards, is not moved at all by a ship that comes to it, rests beside it, leaves 18 km
        /// with chunks leased under it (which keep it joined to the town for a while, D5), comes back and leaves again; and
        /// the ship, alone in its cluster, stays near its claim's centre while it flies.
        /// </summary>
        [Test]
        public void ATownIsNotMovedByAShipThatComesAndGoesAndALoneShipStaysNearItsClaim()
        {
            _trail.Clear();
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            var f = new Flight();
            for (int i = 0; i < 20; i++) f.Crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3((i % 5) * 3f - 6f, 0.5f, (i / 5) * 3f - 4.5f)));
            foreach (var yard in new[] { new Vector3(-60_000f, Top, 0f), new Vector3(0f, Top, 60_000f), new Vector3(0f, Top, -60_000f) })
                ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, Chunk(yard, 2), new Vector3(0f, 0.5f, 0f));
            for (int i = 0; i < NetworkTime.SecondsToTicks(4.0); i++) W1.Tick(_tick++);
            Assume.That(Frame.Clusters.Count, Is.EqualTo(4), "the town and three yards, four clusters");
            f.Last = new Double3[f.Crates.Count];
            f.Slept = new bool[f.Crates.Count];
            for (int i = 0; i < f.Crates.Count; i++)
            {
                f.Last[i] = Physical(f.Crates[i]);
                f.Slept[i] = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                Assume.That(f.Slept[i], Is.True, "the town's crates rest and sleep");
            }
            _townCluster = Frame.ClusterOf(f.Crates[0]);
            _townOrigin = _townCluster.MemberOrigin;
            var far = new Vector3(18_000f, Top + 150f, 0f);
            var beside = new Vector3(400f, Top + 150f, 0f);
            KeepTrailAt(Double3.From(far));
            f.Ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, far);
            var legs = new List<Visit>
            {
                Fly97(f, "drop-out", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(1.0)),
                Fly97(f, "come", new Vector3(-1000f, 0f, 0f), beside),
                Fly97(f, "stay", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)),
                Fly97(f, "leave 18 km", new Vector3(1000f, 0f, 0f), far),
                Fly97(f, "away", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)),
                Fly97(f, "come back slowly", new Vector3(-250f, 0f, 0f), beside),
                Fly97(f, "stay again", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)),
                Fly97(f, "leave again", new Vector3(1000f, 0f, 0f), far),
                Fly97(f, "away again", Vector3.zero, Vector3.zero, NetworkTime.SecondsToTicks(3.0)),
            };
            Assert.AreNotEqual(Frame.ClusterOf(f.Ship), Frame.ClusterOf(f.Crates[0]), "the ship split off at the end");
            foreach (var v in legs)
            {
                Assert.That(v.TownWorst, Is.LessThanOrEqualTo(0.0), $"{v.Name}: the town within OriginShiftThreshold plus half its own extent of Unity's origin every tick ({v.TownWorstAt})");
                Assert.AreEqual(0, v.TownShifts, $"{v.Name}: the town's bodies received no origin shift");
                Assert.That(v.ShipWorst, Is.LessThanOrEqualTo(0.0), $"{v.Name}: the lone ship near its claim's centre every tick ({v.ShipWorstAt})");
                Assert.AreEqual(0, v.Woken, $"{v.Name}: no resting crate woke");
                Assert.That(v.StepWorst, Is.LessThan(0.1 * Millimetre), $"{v.Name}: no resting crate stepped");
            }
        }

        // ------------------------------------------------------------------------------------ cost (explicit)

        /// <summary>
        /// What following costs: a ship with its trail of chunks flying 20 km through the frame at 300 and 600 m/s (how
        /// many ticks carry an origin shift or a member move, and those ticks' time against the others'), and one
        /// cluster origin shift with 200 resting bodies in the cluster.
        /// </summary>
        [Test, Explicit("a measure, not a check")]
        public void TheCostOfFollowingAtThreeAndSixHundredMetresASecond()
        {
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(0f, 0.5f, 0f));
            for (int i = 0; i < 60; i++) W1.Tick(_tick++);
            foreach (float speed in new[] { 300f, 600f })
            {
                double start = 30_000.0 + (speed > 400f ? 30_000.0 : 0.0);
                KeepTrail(start);
                var ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, new Vector3((float)start, Top + 150f, 0f));
                for (int i = 0; i < 30; i++) W1.Tick(_tick++);
                var cruise = ship.GetComponent<Cruise>();
                cruise.Velocity = new Vector3(speed, 0f, 0f);
                var watch = new Stopwatch();
                int ticks = 0, withShift = 0;
                double shiftMs = 0, plainMs = 0;
                while (ship.FramePosition.X < start + 20_000.0)
                {
                    KeepTrail(ship.FramePosition.X);
                    long before = PhysicsFrames.ClusterOriginShifts + PhysicsFrames.ClusterMemberMoves;
                    watch.Restart();
                    W1.Tick(_tick++);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    ticks++;
                    if (PhysicsFrames.ClusterOriginShifts + PhysicsFrames.ClusterMemberMoves != before) { withShift++; shiftMs += ms; }
                    else plainMs += ms;
                }
                cruise.Velocity = Vector3.zero;
                Debug.Log($"[cluster-origin] cost {speed:0} m/s over 20 km: {ticks} ticks, {withShift} with an origin shift or member move ({withShift * 100.0 / ticks:0.00} %), " +
                          $"{(withShift > 0 ? shiftMs / withShift : 0):0.000} ms a tick with one against {plainMs / Math.Max(1, ticks - withShift):0.000} ms without; ship {ship.transform.position.magnitude:0} m from Unity's origin at the end, FarthestSimulated {Frame.FarthestSimulated:0} m");
                W1.Act(() => W1.Instance.Despawn(ship));
                foreach (var k in new List<int>(_trail.Keys)) { var c = _trail[k]; ContainerRegistry.UnregisterRuntime(c.RuntimeId); if (c != null) Object.DestroyImmediate(c.gameObject); }
                _trail.Clear();
                for (int i = 0; i < 30; i++) W1.Tick(_tick++);
            }
            // One origin shift of a cluster holding 200 resting bodies.
            var yard = Chunk(new Vector3(-60_000f, Top, 0f), 1);
            var crates = new List<NetworkIdentity>();
            for (int i = 0; i < 200; i++) crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, yard, new Vector3((i % 20) * 4f - 40f, 0.5f, (i / 20) * 4f - 20f)));
            for (int i = 0; i < 180; i++) W1.Tick(_tick++);
            var cluster = Frame.ClusterOf(crates[0]);
            var origin = cluster.Origin;
            var w = new Stopwatch();
            double total = 0;
            for (int i = 0; i < 20; i++)
            {
                w.Restart();
                PhysicsFrames.ShiftOrigin(cluster, origin + new Double3((i & 1) == 0 ? 1024.0 : 0.0, 0.0, 0.0));
                total += w.Elapsed.TotalMilliseconds;
            }
            int asleep = 0;
            foreach (var c in crates) if (c.GetComponent<Rigidbody>().IsSleeping()) asleep++;
            Debug.Log($"[cluster-origin] cost one cluster origin shift with 200 bodies: {total / 20:0.000} ms ({asleep} of 200 still asleep), {Frame.Clusters.Count} clusters");
        }
    }
}
