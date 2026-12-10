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
    /// Conformance scenario 82 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> M2, NEB-505): one worker
    /// simulates far-apart places in one physics frame precisely, each in a cluster of its own, with its own scene and
    /// floating origin. Measured here: two crates on opposite sides of a planet both sleep and hold to 0.1 mm (before M2
    /// the far one, 400 km from the origin the town held, never slept); a lone body far from a crowd gets a cluster of
    /// its own; a body flown from one group to another joins and leaves their clusters without a change of velocity, a
    /// jump in its frame-local or wire position, or a woken sleeper, and hears the change as an origin shift; a ship's
    /// small frame never has a second cluster and is bit for bit as before; a chunk made between passes joins the
    /// cluster beside it or starts its own; and a carrier that changes cluster keeps its frame's motion samples.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>).
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameClusterPassTests
    {
        /// <summary>Where the frame's clusters simulate: the fixture runs in both (NEB-513, D20).</summary>
        private readonly ClusterScenes _mode;

        public ConformanceFrameClusterPassTests(ClusterScenes mode) { _mode = mode; }

        private bool Shared => _mode == ClusterScenes.Shared;

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const double Tolerance = 1e-4; // 0.1 mm

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _moverPrefab, _shipPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ConformanceMesh.Worker W1 => _mesh[0];

        /// <summary>Records what a cluster change tells a behaviour.</summary>
        private sealed class ShiftProbe : NetworkBehaviour
        {
            public readonly List<Vector3> Deltas = new List<Vector3>();
            public int SceneChanges;
            public FrameCluster CurrentAtShift;

            public override void OnOriginShifted(Vector3 delta)
            {
                Deltas.Add(delta);
                CurrentAtShift = PhysicsFrames.Current;
            }

            public override void OnPhysicsSceneChanged() => SceneChanges++;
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
            _scope = ContainerRegistry.RegisterRuntime(920, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "pass-planet";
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

            var ship = ConformanceFrameBodiesTests.HoldPrefab("pass-ship");
            ship.GetComponent<Container>().ContainerId = "pass-ship";
            _shipPrefab = _mesh.RegisterPrefab(ship);

            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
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

        /// <summary>A leased chunk of the planet's ground at <paramref name="center"/>, with a 200 m slab of ground on its centre plane, tilted by 3 degrees.</summary>
        private Container AddGroundChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = AddChunk(runtimeId, center);
            var ground = new GameObject("ground");
            ground.transform.SetParent(chunk.transform, false);
            ground.transform.localPosition = new Vector3(0f, -0.5f, 0f);
            ground.transform.localRotation = Quaternion.Euler(0f, 0f, 3f); // not quite level: friction holds what stands on it
            ground.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            return chunk;
        }

        /// <summary>A unit crate dropped a few centimetres onto the tilted ground of <paramref name="chunk"/> at (x, z).</summary>
        private NetworkIdentity CrateOnGround(Container chunk, float x, float z) =>
            ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, chunk, new Vector3(x, 0.56f + x * Mathf.Tan(3f * Mathf.Deg2Rad), z), Quaternion.Euler(0f, 0f, 3f));

        private void Tick(int ticks)
        {
            for (int i = 0; i < ticks; i++) W1.Tick(_tick++);
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        // ------------------------------------------------------------------------------------ 1: opposite sides

        [Test]
        public void TwoCratesOnOppositeSidesOfAPlanetBothSleepAndHold()
        {
            var near = AddGroundChunk(8200, new Vector3(0f, 204_800f, 0f));
            var far = AddGroundChunk(8201, new Vector3(0f, -204_800f, 0f));
            var nearCrate = CrateOnGround(near, 0f, 0f);
            var farCrate = CrateOnGround(far, 0f, 0f);
            // Sixty more bodies by the first crate: a town, which held the old origin (the mean of everything) near it.
            for (int i = 0; i < 60; i++) CrateOnGround(near, -14f + 4f * (i % 8), 5f + 4f * (i / 8));
            var crates = new[] { nearCrate, farCrate };
            var bodies = new[] { nearCrate.GetComponent<Rigidbody>(), farCrate.GetComponent<Rigidbody>() };

            int sleepTicks = NetworkTime.SecondsToTicks(2.0);
            int[] asleepAt = { -1, -1 };
            for (int t = 0; t < sleepTicks; t++)
            {
                Tick(1);
                for (int i = 0; i < 2; i++)
                {
                    if (bodies[i].IsSleeping()) { if (asleepAt[i] < 0) asleepAt[i] = t; }
                    else asleepAt[i] = -1;
                }
            }
            var settled = new[] { crates[0].FramePosition, crates[1].FramePosition };
            double[] worst = { 0, 0 };
            int holdTicks = NetworkTime.SecondsToTicks(5.0);
            for (int t = 0; t < holdTicks; t++)
            {
                Tick(1);
                for (int i = 0; i < 2; i++) worst[i] = Math.Max(worst[i], Distance(settled[i], crates[i].FramePosition));
            }
            var nearCluster = Frame.ClusterOf(nearCrate);
            var farCluster = Frame.ClusterOf(farCrate);
            double nearOff = Distance(nearCrate.FramePosition, nearCluster.Origin), farOff = Distance(farCrate.FramePosition, farCluster.Origin);
            TestContext.WriteLine($"clusters {Frame.Clusters.Count}; near crate {nearOff:0.0} m from its cluster's origin {nearCluster.Origin}, far crate {farOff:0.0} m from {farCluster.Origin}; " +
                                  $"asleep at tick near {asleepAt[0]} far {asleepAt[1]}; moved over 5 s: near {worst[0] * 1000:0.0000} mm, far {worst[1] * 1000:0.0000} mm");
            Assert.AreNotSame(nearCluster, farCluster, "each side is a cluster of its own");
            // Each in its cluster's claim near Unity's origin (docs/frame-clusters.md D12): two one-cell claims side by side.
            Assert.That(nearOff, Is.LessThan(4 * Reach), "the near crate is simulated near Unity's origin");
            Assert.That(farOff, Is.LessThan(4 * Reach), "the far crate is simulated near Unity's origin");
            Assert.That(asleepAt[0], Is.GreaterThanOrEqualTo(0), "the near crate sleeps within 2 s");
            Assert.That(asleepAt[1], Is.GreaterThanOrEqualTo(0), "the far crate sleeps within 2 s");
            Assert.That(worst[0], Is.LessThan(Tolerance), "the near crate holds to 0.1 mm");
            Assert.That(worst[1], Is.LessThan(Tolerance), "the far crate holds to 0.1 mm");
        }

        // ------------------------------------------------------------------------------------ 2: a lone body

        [Test]
        public void ALoneBodyFarFromACrowdHasAClusterOfItsOwn()
        {
            var town = AddGroundChunk(8210, new Vector3(0f, 204_800f, 0f));
            var pole = AddGroundChunk(8211, new Vector3(139_000f, 204_800f, 0f));
            var crowd = new List<NetworkIdentity>();
            for (int i = 0; i < 60; i++) crowd.Add(CrateOnGround(town, -14f + 4f * (i % 8), -14f + 4f * (i / 8)));
            var lone = CrateOnGround(pole, 0f, 0f);
            Tick(2 * PhysicsFrames.ClusterPassTicks);
            var crowdCluster = Frame.ClusterOf(crowd[0]);
            var loneCluster = Frame.ClusterOf(lone);
            TestContext.WriteLine($"clusters {Frame.Clusters.Count}: the crowd's origin {crowdCluster.Origin}, the lone body's {loneCluster.Origin}");
            Assert.AreNotSame(crowdCluster, loneCluster, "the lone body is in a cluster of its own");
            foreach (var e in crowd) Assert.AreSame(crowdCluster, Frame.ClusterOf(e), $"{e} is in the crowd's cluster");
            Assert.AreEqual(2, Frame.Clusters.Count, "two clusters");
            Assert.That(Distance(lone.FramePosition, loneCluster.Origin), Is.LessThan(4 * Reach), "the lone body is simulated near Unity's origin, in its claim (D12)");
            Assert.AreEqual(loneCluster.Scene, lone.gameObject.scene, "in its cluster's scene");
            if (Shared) Assert.AreEqual(crowdCluster.Scene, loneCluster.Scene, "which is the crowd's: the frame's one scene (D20)");
            else Assert.AreNotEqual(crowdCluster.Scene, loneCluster.Scene, "which is not the crowd's");
        }

        // ------------------------------------------------------------------------------------ 3: merge and split

        [Test]
        public void ABodyFlownFromOneGroupToAnotherMergesAndSplitsWithoutAJolt()
        {
            // Two groups 12 km apart near the frame's centre (so the wire's float frame-local values are fine-grained),
            // each a chunk with ground and five sleeping crates.
            const float span = 12_288f;
            var a = AddGroundChunk(8220, new Vector3(1_024f, 0f, 0f));
            var b = AddGroundChunk(8221, new Vector3(1_024f + span, 0f, 0f));
            var sleepers = new List<NetworkIdentity>();
            for (int i = 0; i < 5; i++) sleepers.Add(CrateOnGround(a, -10f + 5f * i, 0f));
            for (int i = 0; i < 5; i++) sleepers.Add(CrateOnGround(b, -10f + 5f * i, 0f));
            Tick(NetworkTime.SecondsToTicks(2.0));
            foreach (var s in sleepers) Assume.That(s.GetComponent<Rigidbody>().IsSleeping(), Is.True, $"{s} settled");
            var groupA = Frame.ClusterOf(sleepers[0]);
            var groupB = Frame.ClusterOf(sleepers[5]);
            Assume.That(groupA, Is.Not.SameAs(groupB), "two clusters before the flight");
            var rest = new Double3[sleepers.Count];
            for (int i = 0; i < sleepers.Count; i++) rest[i] = sleepers[i].FramePosition;

            // The mover: directly in the planet's frame, beside group A and outside both chunks' boxes, flying along x.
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
            var velocity = new Vector3(400f, 0f, 0f);
            var spin = new Vector3(0f, 1f, 0f);
            body.linearVelocity = velocity;
            body.angularVelocity = spin;
            var probe = mover.GetComponent<ShiftProbe>();
            float dt = NetworkTime.TickInterval;

            var cluster = Frame.ClusterOf(mover);
            Assert.AreSame(groupA, cluster, "the mover starts in group A's cluster");
            var lastFrame = mover.FramePosition;
            var lastWire = mover.LocalPosition;
            int changes = 0, merges = 0, splits = 0;
            double worstStep = 0, worstWire = 0, worstShift = 0, worstSleeper = 0, mergeGap = double.MaxValue;
            bool woke = false;
            uint changedAt = 0;
            bool reentryChecked = true;
            int flight = NetworkTime.SecondsToTicks((span + 8_000.0) / velocity.x);
            for (int t = 0; t < flight; t++)
            {
                var simBefore = mover.transform.position;
                probe.Deltas.Clear();
                Tick(1);
                if (!reentryChecked)
                {
                    if (Shared) Assert.IsFalse(PhysicsFrames.IsReentry(mover), $"tick {_tick - 1}: no re-entry after an in-scene change at {changedAt} (D20)");
                    else Assert.IsTrue(PhysicsFrames.IsReentry(mover), $"tick {_tick - 1}: IsReentry on the tick after the change at {changedAt}");
                    reentryChecked = true;
                }
                var now = Frame.ClusterOf(mover);
                var framePos = mover.FramePosition;
                var wire = mover.LocalPosition;
                // Frame-local motion is v dt every tick, through every cluster change.
                worstStep = Math.Max(worstStep, Distance(framePos, lastFrame + velocity * dt));
                worstWire = Math.Max(worstWire, (wire - (lastWire + velocity * dt)).magnitude);
                // Whatever moved the mover in simulation space other than its own motion was reported as a shift.
                var reported = Vector3.zero;
                foreach (var d in probe.Deltas) reported += d;
                worstShift = Math.Max(worstShift, (mover.transform.position - (simBefore + velocity * dt) - reported).magnitude);
                Assert.That((body.linearVelocity - velocity).magnitude, Is.LessThan(1e-4f), $"tick {_tick - 1}: the linear velocity is unchanged");
                Assert.That((body.angularVelocity - spin).magnitude, Is.LessThan(1e-4f), $"tick {_tick - 1}: the angular velocity is unchanged");
                if (now != cluster)
                {
                    changes++;
                    Assert.That(probe.Deltas.Count, Is.GreaterThan(0), "a cluster change is heard as an origin shift");
                    if (Shared) Assert.That(probe.SceneChanges, Is.EqualTo(0), "never as a change of physics scene in a shared scene (D20)");
                    else Assert.That(probe.SceneChanges, Is.EqualTo(changes), "and as a change of physics scene");
                    Assert.AreSame(now, probe.CurrentAtShift, "with the new cluster current");
                    Assert.AreEqual(now.Scene, mover.gameObject.scene, "the mover is in its new cluster's scene");
                    if (now == groupB || (Frame.ClusterOf(sleepers[5]) == now))
                    {
                        merges++;
                        double gap = double.MaxValue;
                        for (int i = 5; i < 10; i++) gap = Math.Min(gap, Distance(framePos, sleepers[i].FramePosition));
                        mergeGap = Math.Min(mergeGap, gap);
                    }
                    else splits++;
                    changedAt = _tick - 1;
                    reentryChecked = false;
                    cluster = now;
                }
                lastFrame = framePos;
                lastWire = wire;
                for (int i = 0; i < sleepers.Count; i++)
                {
                    if (!sleepers[i].GetComponent<Rigidbody>().IsSleeping()) woke = true;
                    worstSleeper = Math.Max(worstSleeper, Distance(rest[i], sleepers[i].FramePosition));
                }
            }
            TestContext.WriteLine($"{changes} cluster changes ({merges} into group B's cluster, {splits} others); the merge came {mergeGap:0} m from group B's nearest member (reach {Reach} m); " +
                                  $"worst frame-local step error {worstStep * 1000:0.000} mm, wire {worstWire * 1000:0.000} mm, unreported simulation-space jump {worstShift * 1000:0.000} mm; " +
                                  $"sleepers moved at most {worstSleeper * 1000:0.0000} mm, woke: {woke}; clusters at the end {Frame.Clusters.Count}");
            Assert.That(merges, Is.GreaterThanOrEqualTo(1), "the mover joined group B's cluster");
            Assert.That(mergeGap, Is.GreaterThan(Reach), "while it was still more than one cell from group B");
            Assert.That(splits, Is.GreaterThanOrEqualTo(2), "it left group A's cluster, and group B's again");
            Assert.AreNotSame(Frame.ClusterOf(sleepers[5]), Frame.ClusterOf(mover), "far past group B it is in a cluster of its own again");
            Assert.That(worstStep, Is.LessThan(1e-3), "its frame-local position is continuous to 1 mm");
            Assert.That(worstWire, Is.LessThan(4e-3), "and so is its wire value, to two float spacings at 20 km from the frame's centre");
            Assert.That(worstShift, Is.LessThan(1e-3), "every jump in simulation space was reported by OnOriginShifted");
            Assert.IsFalse(woke, "no sleeping body woke");
            Assert.That(worstSleeper, Is.LessThan(Tolerance), "no sleeping body moved");
        }

        // ------------------------------------------------------------------------------------ 4: a small frame

        [Test]
        public void ASmallFrameNeverHasASecondClusterAndIsBitForBitAsBefore()
        {
            var space = _mesh.AddStaticContainer("pass-space", new Vector3(0f, -10_000f, 0f), new Vector3(20_000f, 20_000f, 20_000f));
            _mesh.SetOwner(space, W1);
            var ship = W1.SpawnServerDriven(_shipPrefab, space, new Vector3(30f, 0f, 0f), Quaternion.identity);
            var frame = ship.Carried.Frame;
            for (int i = 0; i < 3; i++) ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, ship.Carried, new Vector3(-2f + 2f * i, 0.51f, 0f));
            Tick(NetworkTime.SecondsToTicks(2.0));
            var root = frame.Root;
            var scene = frame.Scene;
            var poses = new List<(Transform, Vector3, Quaternion)>();
            for (int i = 0; i < root.childCount; i++) poses.Add((root.GetChild(i), root.GetChild(i).localPosition, root.GetChild(i).localRotation));
            for (int t = 0; t < 600; t++)
            {
                Tick(1);
                Assert.AreEqual(1, frame.Clusters.Count, $"tick {t}: one cluster");
            }
            Assert.AreSame(root, frame.Root, "the same root");
            Assert.AreEqual(scene, frame.Scene, "the same scene");
            Assert.IsTrue(root.localPosition.Equals(Vector3.zero) && root.localRotation.Equals(Quaternion.identity), "the root at the identity");
            Assert.AreEqual(Double3.Zero, frame.Clusters[0].Origin, "the origin at zero");
            foreach (var (t, p, r) in poses)
                Assert.IsTrue(t.localPosition.Equals(p) && t.localRotation.Equals(r), $"{t.name} is bit for bit where it was");
        }

        // ------------------------------------------------------------------------------------ 5: chunks between passes

        [Test]
        public void AChunkMadeBetweenPassesJoinsTheClusterBesideItOrStartsItsOwn()
        {
            PhysicsFrames.ClusterPassTicks = 1_000_000; // no pass runs: what is seen is the placement alone
            var first = AddChunk(8230, new Vector3(0f, 204_800f, 0f));
            Tick(2);
            Assert.AreEqual(1, Frame.Clusters.Count);
            var home = Frame.ClusterOf(first);
            var far = AddChunk(8231, new Vector3(100_000f, 204_800f, 0f));
            var farCluster = Frame.ClusterOf(far);
            Assert.AreNotSame(home, farCluster, "a chunk far from every cluster starts its own");
            Assert.AreEqual(2, Frame.Clusters.Count);
            Assert.That(far.transform.localPosition.magnitude, Is.LessThan(4f * Reach), "near Unity's origin, in a claim beside the first cluster's (D12)");
            Assert.AreEqual(farCluster.Scene, far.gameObject.scene, "in its own scene");
            var beside = AddChunk(8232, new Vector3(ChunkWidth, 204_800f, 0f));
            Assert.AreSame(home, Frame.ClusterOf(beside), "a chunk beside an existing cluster's chunk joins it");
            Assert.That(Distance(Frame.LocalOf(far.transform), new Double3(100_000.0, 204_800.0, 0.0)), Is.LessThan(Tolerance), "LocalOf reads the far chunk's centre");
            Assert.AreEqual(new Double3(100_000.0, 204_800.0, 0.0), ContainerRegistry.PlacementOf(far).Center, "and its placement is written back exactly");
        }

        // ------------------------------------------------------------------------------------ the pass's cost

        [Test]
        public void ThePassOverFiveThousandMembersIsCheap()
        {
            // 200 places scattered over a 205 km planet, 25 chunk-sized members around each (a 5 x 5 patch, 256 m apart):
            // the planet of 200 players the design costs (docs/frame-clusters.md §6).
            var frame = Frame;
            var random = new System.Random(505);
            var made = new List<GameObject>();
            var places = new List<Double3>();
            try
            {
                for (int p = 0; p < 200; p++)
                {
                    double u = random.NextDouble() * 2.0 - 1.0, phi = random.NextDouble() * 2.0 * Math.PI, r = Math.Sqrt(1.0 - u * u);
                    var centre = new Double3(204_800.0 * r * Math.Cos(phi), 204_800.0 * u, 204_800.0 * r * Math.Sin(phi));
                    for (int i = 0; i < 25; i++)
                    {
                        var go = new GameObject("member");
                        made.Add(go);
                        var at = centre + new Double3(256.0 * (i % 5 - 2), 0.0, 256.0 * (i / 5 - 2));
                        places.Add(at);
                        frame.Attach(go.transform, at);
                    }
                }
                var watch = System.Diagnostics.Stopwatch.StartNew();
                PhysicsFrames.PassOver(frame);
                double first = watch.Elapsed.TotalMilliseconds;
                PhysicsFrames.PassOver(frame); // settles: the first pass moved members, this one finds nothing to move

                // Unchanged: no member changed cell, none came or went.
                int skipped = frame.PassesSkipped;
                const int passes = 50;
                watch.Restart();
                for (int i = 0; i < passes; i++) PhysicsFrames.PassOver(frame);
                double unchanged = watch.Elapsed.TotalMilliseconds / passes;
                Assert.AreEqual(skipped + passes, frame.PassesSkipped, "an unchanged pass skips the regrouping");
                long before = GC.GetAllocatedBytesForCurrentThread();
                PhysicsFrames.PassOver(frame);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.That(() => PhysicsFrames.PassOver(frame), UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not), "an unchanged pass allocates nothing");

                // The step every tick between passes, on its own.
                const int steps = 200;
                watch.Restart();
                for (int i = 0; i < steps; i++) PhysicsFrames.OriginStep(frame);
                double step = watch.Elapsed.TotalMilliseconds / steps;
                Assert.That(() => PhysicsFrames.OriginStep(frame), UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not), "the origin step allocates nothing");

                // The claim check every tick (NEB-512): each member as an entity standing directly in the frame, none of
                // which left its claim, so each costs its full look-up.
                var entities = new List<NetworkIdentity>(made.Count);
                foreach (var go in made)
                {
                    var id = go.AddComponent<NetworkIdentity>();
                    id.Container = _planet.Carried;
                    entities.Add(id);
                }
                long kept = PhysicsFrames.KeptInClaims;
                PhysicsFrames.KeepInClaims(entities);
                watch.Restart();
                for (int i = 0; i < steps; i++) PhysicsFrames.KeepInClaims(entities);
                double claims = watch.Elapsed.TotalMilliseconds / steps;
                // The floor under it: only reading every entity's transform.position.
                var sink = Vector3.zero;
                watch.Restart();
                for (int i = 0; i < steps; i++)
                    for (int k = 0; k < entities.Count; k++) sink += entities[k].transform.position;
                double positions = watch.Elapsed.TotalMilliseconds / steps;
                Assert.That(() => PhysicsFrames.KeepInClaims(entities), UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not), "the claim check allocates nothing");
                Assert.AreEqual(kept, PhysicsFrames.KeptInClaims, "nothing left its claim, so nothing moved");
                foreach (var id in entities) id.Container = null;

                // 1 % of the members (50) step into the next cell along x and back, a pass after each move.
                const int rounds = 10;
                double changed = 0.0;
                for (int round = 0; round < rounds; round++)
                {
                    double dx = round % 2 == 0 ? Reach : 0.0;
                    for (int i = 0; i < 50; i++)
                    {
                        int m = i * 100;
                        frame.Attach(made[m].transform, places[m] + new Double3(dx, 0.0, 0.0));
                    }
                    watch.Restart();
                    PhysicsFrames.PassOver(frame);
                    changed += watch.Elapsed.TotalMilliseconds;
                }
                changed /= rounds;

                int members = 0;
                foreach (var c in frame.Clusters) members += c.Members.Count;
                TestContext.WriteLine($"{members} members in {frame.Clusters.Count} clusters: the first pass {first:0.00} ms; unchanged {unchanged:0.000} ms a pass, " +
                                      $"{allocated} bytes allocated; 1 % changed cell {changed:0.000} ms a pass; the origin step {step:0.000} ms a tick; the claim check over {entities.Count} entities {claims:0.000} ms a tick, 0 bytes (reading their transform.position alone {positions:0.000} ms, summed to {sink.magnitude:0})");
                Assert.AreEqual(5000, members, "every member is in a cluster");
                Assert.That(frame.Clusters.Count, Is.InRange(150, 200), "about one cluster per place (a few places overlap)");
                Assert.AreEqual(0L, allocated, "an unchanged pass allocates nothing");
                Assert.That(unchanged, Is.LessThan(5.0), "an unchanged pass over 5,000 members is a digest of their cells (generous bound)");
                Assert.That(step, Is.LessThan(5.0), "the origin step every tick is a bounds check per cluster (generous bound)");
                Assert.That(claims, Is.LessThan(5.0), "the claim check every tick is a look-up per entity (generous bound)");
                Assert.That(changed, Is.LessThan(40.0), "a pass that regroups 5,000 members (generous bound)");
            }
            finally
            {
                foreach (var go in made) if (go != null) Object.DestroyImmediate(go);
            }
        }

        // ------------------------------------------------------------------------------------ the origin: the bulk (D43)

        /// <summary>
        /// A cluster's origin follows the bulk of what it simulates (<c>docs/frame-clusters.md</c> D43): the median on each
        /// axis, so a crowd at one end keeps it and a lone crate at the other stands its distance away. Before D43 the
        /// origin was the centre of the box, 3 km from the crowd, and a member leaving the crowd moved everyone.
        /// </summary>
        [Test]
        public void AClustersOriginFollowsTheBulkOfWhatItSimulates()
        {
            // One cluster 6 km long: a crowd of twenty at one end, a lone crate at the other, bare ground between.
            var crowdChunk = AddGroundChunk(8260, new Vector3(3000f, 204_800f, 0f));
            AddGroundChunk(8261, new Vector3(0f, 204_800f, 0f));
            var loneChunk = AddGroundChunk(8262, new Vector3(-3000f, 204_800f, 0f));
            var crowd = new List<NetworkIdentity>();
            for (int i = 0; i < 20; i++) crowd.Add(CrateOnGround(crowdChunk, -10f + 5f * (i % 5), -10f + 5f * (i / 5)));
            var lone = CrateOnGround(loneChunk, 0f, 0f);
            Tick(2 * PhysicsFrames.ClusterPassTicks);
            var cluster = Frame.ClusterOf(lone);
            Assert.AreSame(cluster, Frame.ClusterOf(crowd[0]), "one cluster: its cells touch end to end");
            double mean = 0.0;
            foreach (var e in crowd) mean += e.FramePosition.X;
            mean = (mean + lone.FramePosition.X) / (crowd.Count + 1);
            TestContext.WriteLine($"origin {cluster.Origin}; the entities' mean x {mean:0} m, their bounds' centre x about 0 m, the crowd at x 3,000 m");
            Assert.That(mean, Is.GreaterThan(2500.0), "the mean is by the crowd");
            Assert.That(Math.Abs(cluster.Origin.X - 3000.0), Is.LessThanOrEqualTo(PhysicsFrames.OriginShiftStep), "the origin is by the crowd, the bulk of what the cluster simulates");
            Assert.That(lone.transform.position.magnitude, Is.LessThan(PhysicsFrames.OriginShiftThreshold + 6000.0 + 1.0), "the lone crate stands its distance from the crowd away, and no farther");
        }

        // ------------------------------------------------------------------------------------ history rewind in a frame of clusters

        /// <summary>A target crate with no gravity or damping, put directly in the planet's frame at <paramref name="at"/>.</summary>
        private NetworkIdentity Target(Double3 at, bool kinematic)
        {
            var target = W1.SpawnServerDriven(_moverPrefab, _planet.Carried, Vector3.zero, Quaternion.identity);
            var body = target.GetComponent<Rigidbody>();
            body.useGravity = false;
            body.linearDamping = 0f;
            body.angularDamping = 0f;
            body.isKinematic = kinematic;
            W1.Act(() => target.PlaceInFrame(_planet.Carried, at, Quaternion.identity));
            return target;
        }

        /// <summary>Rewind the shooter's scene to <paramref name="tick"/> as a lag-compensated query would; read the target's frame-local place then, and whether the other body moved.</summary>
        private void RewindFor(NetworkIdentity shooter, uint tick, NetworkIdentity target, NetworkIdentity other, out Double3 targetThen, out FrameCluster targetClusterThen, out bool otherMoved, out int posed)
        {
            var otherAt = other.transform.position;
            var otherTurn = other.transform.rotation;
            Double3 then = default;
            FrameCluster cluster = null;
            bool moved = false;
            int n = 0;
            W1.Act(() =>
            {
                using (PhysicsFrames.Enter(shooter))
                using (var rewind = HistoryRewind.Begin(W1.Instance, shooter.InstanceId, tick, null, shooter, _planet.Carried))
                {
                    n = rewind.Posed;
                    then = Frame.LocalOf(target.transform);
                    cluster = Frame.ClusterOf(target);
                    moved = other.transform.position != otherAt || other.transform.rotation != otherTurn;
                }
            });
            targetThen = then;
            targetClusterThen = cluster;
            otherMoved = moved || other.transform.position != otherAt;
            posed = n;
        }

        [Test]
        public void ARewindInOneClusterPosesTheTargetThereAndLeavesTheOtherClusterAlone()
        {
            StateHistory.WindowTicks = 64;
            var town = AddGroundChunk(8270, new Vector3(0f, 204_800f, 0f));
            var away = AddGroundChunk(8271, new Vector3(100_000f, 204_800f, 0f));
            var shooter = CrateOnGround(town, -20f, 0f);
            var unrelated = CrateOnGround(away, 0f, 0f);
            var start = new Double3(10.0, 204_810.0, 30.0);
            var target = Target(start, kinematic: true);
            var truth = new Dictionary<uint, Double3>();
            for (int i = 0; i < 24; i++)
            {
                var p = start + new Double3(1.5 * i, 0.0, -0.5 * i);
                W1.Act(() => target.PlaceInFrame(_planet.Carried, p, Quaternion.identity));
                uint t = _tick;
                Tick(1);
                truth[t] = target.FramePosition;
            }
            var shooterCluster = Frame.ClusterOf(shooter);
            Assert.AreSame(shooterCluster, Frame.ClusterOf(target), "the shooter and the target share a cluster");
            Assert.AreNotSame(shooterCluster, Frame.ClusterOf(unrelated), "the unrelated body 100 km away is in another");
            uint at = _tick - 12;
            RewindFor(shooter, at, target, unrelated, out var then, out var thenCluster, out bool otherMoved, out int posed);
            double error = Distance(then, truth[at]);
            TestContext.WriteLine($"rewound to tick {at}: target {error * 1000:0.000} mm from where it was, {posed} posed, the other cluster's body moved: {otherMoved}");
            Assert.AreSame(shooterCluster, thenCluster, "posed in the shooter's cluster");
            Assert.That(error, Is.LessThan(1e-3), "at its frame-local place at that tick, to the millimetre");
            Assert.IsFalse(otherMoved, "nothing in the other cluster is touched");
            Assert.That(Distance(target.FramePosition, truth[_tick - 1]), Is.LessThan(1e-3), "and put back afterwards");
        }

        [Test]
        public void ARewindToBeforeTheTargetMergedIntoTheShootersClusterPosesItWhereItWas()
        {
            StateHistory.WindowTicks = 64;
            var town = AddGroundChunk(8280, new Vector3(0f, 204_800f, 0f));
            var away = AddGroundChunk(8281, new Vector3(100_000f, 204_800f, 0f));
            var shooter = CrateOnGround(town, -20f, 0f);
            var unrelated = CrateOnGround(away, 0f, 0f);
            // 6.2 km out, two empty cells from the town: a cluster of its own; flying at the town at 400 m/s.
            var target = Target(new Double3(6200.0, 204_810.0, 0.0), kinematic: false);
            target.GetComponent<Rigidbody>().linearVelocity = new Vector3(-400f, 0f, 0f);
            var shooterCluster = Frame.ClusterOf(shooter);
            Assert.AreNotSame(shooterCluster, Frame.ClusterOf(target), "the target starts in a cluster of its own");
            var truth = new Dictionary<uint, Double3>();
            uint mergedAt = 0;
            for (int i = 0; i < 600 && mergedAt == 0; i++)
            {
                uint t = _tick;
                Tick(1);
                truth[t] = target.FramePosition;
                if (Frame.ClusterOf(target) == shooterCluster) mergedAt = t;
            }
            Assert.AreNotEqual(0u, mergedAt, "the target's cluster merged into the shooter's");
            target.GetComponent<Rigidbody>().linearVelocity = Vector3.zero;
            Tick(2);
            uint at = mergedAt - 10;
            RewindFor(shooter, at, target, unrelated, out var then, out var thenCluster, out bool otherMoved, out int posed);
            double error = Distance(then, truth[at]);
            TestContext.WriteLine($"merged at tick {mergedAt}, {truth[mergedAt].X:0} m out; rewound to tick {at}: target {error * 1000:0.000} mm from where it was then ({truth[at].X:0} m out), {posed} posed");
            Assert.AreSame(shooterCluster, thenCluster, "posed in the shooter's cluster, where it is now");
            Assert.That(error, Is.LessThan(2e-3), "at its frame-local place at that tick, recorded in its old cluster");
            Assert.IsFalse(otherMoved, "nothing in the other cluster is touched");
        }

        // ------------------------------------------------------------------------------------ worker interest in a frame of clusters

        private static readonly System.Reflection.MethodInfo WorkerToAbsolute = typeof(NebulaWorker).GetMethod("ToAbsolute",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            new[] { typeof(NetworkIdentity), typeof(double).MakeByRefType(), typeof(double).MakeByRefType(), typeof(double).MakeByRefType(), typeof(ulong).MakeByRefType() }, null);

        /// <summary>The worker's interest record of <paramref name="e"/> (frame-local, in double) and its far-tier position (absolute in its scope).</summary>
        private void InterestOf(NetworkIdentity e, out Double3 record, out Double3 far)
        {
            Double3 r = default, f = default;
            W1.Act(() =>
            {
                var args = new object[] { e, 0.0, 0.0, 0.0, 0UL };
                WorkerToAbsolute.Invoke(W1.Instance, args);
                r = new Double3((double)args[1], (double)args[2], (double)args[3]);
                var entry = NebulaWorker.FarEntryOf(e);
                f = new Double3(entry.X, entry.Y, entry.Z);
            });
            record = r;
            far = f;
        }

        [Test]
        public void WorkerInterestIsRightInBothClustersAndAcrossAnOriginShift()
        {
            var town = AddGroundChunk(8290, new Vector3(0f, 204_800f, 0f));
            var away = AddGroundChunk(8291, new Vector3(100_000f, 204_800f, -20_000f));
            var a = CrateOnGround(town, 3f, 4f);
            var b = CrateOnGround(away, -5f, 2f);
            Tick(2 * PhysicsFrames.ClusterPassTicks);
            Assert.AreNotSame(Frame.ClusterOf(a), Frame.ClusterOf(b), "two clusters");
            // The planet stands unturned at the scope's origin: a frame-local point's absolute place is the planet's plus it, in double.
            var planetAbsolute = ContainerRegistry.ToAbsolutePrecise(_planet.transform.position, _planet.InstanceId);
            double worstRecord = 0.0, worstFar = 0.0;
            void Check(string when)
            {
                foreach (var e in new[] { a, b })
                {
                    var truth = e.FramePosition; // composed in double from the chunk's exact place and the crate's in it
                    InterestOf(e, out var record, out var far);
                    double er = Distance(record, truth), ef = Distance(far, planetAbsolute + truth);
                    worstRecord = Math.Max(worstRecord, er);
                    worstFar = Math.Max(worstFar, ef);
                    TestContext.WriteLine($"{when}, {e.name} in cluster {Frame.IndexOfCluster(Frame.ClusterOf(e))}: record {er * 1000:0.000} mm off, far tier {ef * 1000:0.000} mm off");
                    Assert.That(er, Is.LessThan(1e-3), $"{when}: the worker's interest record is the frame-local place");
                    Assert.That(ef, Is.LessThan(2e-2), $"{when}: the far tier's position is the absolute place (good to the float step of the scope's space at 100 km)");
                }
            }
            Check("settled");
            var bCluster = Frame.ClusterOf(b);
            W1.Act(() => PhysicsFrames.ShiftOrigin(bCluster, bCluster.Origin + new Double3(4096.0, 0.0, -3072.0)));
            Check("after the far cluster's origin shifted 5 km");
            var aCluster = Frame.ClusterOf(a);
            W1.Act(() => PhysicsFrames.ShiftOrigin(aCluster, aCluster.Origin + new Double3(-2048.0, 1024.0, 0.0)));
            Check("after the near cluster's origin shifted too");
        }

        // ------------------------------------------------------------------------------------ 6: a carrier changes cluster

        [Test]
        public void ACarrierThatChangesClusterKeepsItsFrameMotion()
        {
            var town = AddGroundChunk(8240, new Vector3(0f, 0f, 0f));
            for (int i = 0; i < 5; i++) CrateOnGround(town, -10f + 5f * i, 0f);
            var ship = W1.SpawnServerDriven(_shipPrefab, _planet.Carried, Vector3.zero, Quaternion.identity);
            var start = new Double3(-12_288.0, 100.0, 0.0);
            W1.Act(() => ship.PlaceInFrame(_planet.Carried, start, Quaternion.identity));
            const double speed = 300.0;
            float dt = NetworkTime.TickInterval;
            var shipFrame = ship.Carried.Frame;
            var cluster = Frame.ClusterOf(ship);
            Assert.AreNotSame(Frame.ClusterOf(town), cluster, "the ship starts in a cluster of its own");
            int changes = 0;
            double worst = 0;
            int ticks = NetworkTime.SecondsToTicks(12_288.0 / speed);
            for (int t = 0; t < ticks; t++)
            {
                var at = new Double3(start.X + speed * dt * (t + 1), start.Y, start.Z);
                W1.Act(() => ship.PlaceInFrame(_planet.Carried, at, Quaternion.identity));
                Tick(1);
                var now = Frame.ClusterOf(ship);
                if (now != cluster) { changes++; cluster = now; }
                if (t < 3) continue;
                var v = shipFrame.State.Velocity;
                worst = Math.Max(worst, Math.Abs(v.magnitude - speed));
            }
            TestContext.WriteLine($"{changes} cluster changes; the ship's frame velocity was at most {worst:0.0000} m/s off its {speed} m/s");
            Assert.That(changes, Is.GreaterThanOrEqualTo(1), "the ship joined the town's cluster");
            Assert.AreSame(Frame.ClusterOf(town), Frame.ClusterOf(ship), "and is in it at the end");
            // A spike would be a shift read as motion (km/s); what is left is the float step where the ship's claim sits (D12).
            Assert.That(worst, Is.LessThan(0.05), "its frame's velocity never spiked");
        }
    }
}
