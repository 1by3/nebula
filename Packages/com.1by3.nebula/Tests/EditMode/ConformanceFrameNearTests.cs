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
    /// Conformance scenario 84 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> M3 and 8d, NEB-507):
    /// the game-facing helpers of frame clusters on a worker. <see cref="PhysicsFrames.Offset(Component, Component)"/> and
    /// <see cref="PhysicsFrames.Distance(Component, Component)"/> between things in two clusters 100 km apart, in one
    /// cluster, to a frame point and to something outside the frame; <see cref="PhysicsFrames.Near(Component)"/> from
    /// outside a callback, nested and disposed twice; <see cref="PhysicsFrames.Near(PhysicsFrame, Double3)"/> for a point
    /// near no cluster; and the ambiguity warning of a frame-wide member read with several clusters and none current.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>).
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameNearTests
    {
        /// <summary>Where the frame's clusters simulate: the fixture runs in both (NEB-513, D20).</summary>
        private readonly ClusterScenes _mode;

        public ConformanceFrameNearTests(ClusterScenes mode) { _mode = mode; }

        private bool Shared => _mode == ClusterScenes.Shared;

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;
        private const string AmbiguityText = "none is current here";

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private float _walkInterval;
        private readonly List<GameObject> _loose = new List<GameObject>();
        private ConformanceMesh.Worker W1 => _mesh[0];

        [SetUp]
        public void SetUp()
        {
            _walkInterval = PhysicsFrames.WarnWalkInterval;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.DefaultClusterScenes = _mode;
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _material = new PhysicsMaterial("crate") { staticFriction = 0.6f, dynamicFriction = 0.6f, bounciness = 0f };
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * 1000f;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _scope = ContainerRegistry.RegisterRuntime(940, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "near-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.WarnWalkInterval = _walkInterval;
            PhysicsFrames.ResetWarnings();
            foreach (var go in _loose) if (go != null) Object.DestroyImmediate(go);
            _loose.Clear();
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

        private Container AddGroundChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            var ground = new GameObject("ground");
            ground.transform.SetParent(chunk.transform, false);
            ground.transform.localPosition = new Vector3(0f, -0.5f, 0f);
            ground.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            return chunk;
        }

        private NetworkIdentity Crate(Container chunk, float x, float z)
        {
            var crate = ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, chunk, new Vector3(x, 0.56f, z), Quaternion.identity);
            crate.GetComponent<Rigidbody>().isKinematic = true;
            return crate;
        }

        private void Tick(int ticks)
        {
            for (int i = 0; i < ticks; i++) W1.Tick(_tick++);
        }

        private static double Length(Double3 v) => Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

        private static double Distance(Double3 a, Double3 b) => Length(a - b);

        /// <summary>The angle, in radians, between a float vector and a double one.</summary>
        private static double Angle(Vector3 a, Double3 b)
        {
            double la = Math.Sqrt((double)a.x * a.x + (double)a.y * a.y + (double)a.z * a.z), lb = Length(b);
            double dot = (a.x * b.X + a.y * b.Y + a.z * b.Z) / (la * lb);
            double cx = a.y * b.Z - a.z * b.Y, cy = a.z * b.X - a.x * b.Z, cz = a.x * b.Y - a.y * b.X;
            return Math.Atan2(Math.Sqrt(cx * cx + cy * cy + cz * cz) / (la * lb), dot);
        }

        /// <summary>Two crates 100 km apart in two clusters, and one beside the first.</summary>
        private (NetworkIdentity a, NetworkIdentity beside, NetworkIdentity far) TwoClusters()
        {
            var home = AddGroundChunk(8400, new Vector3(0f, Top, 0f));
            var away = AddGroundChunk(8401, new Vector3(100_000f, Top, 0f));
            var a = Crate(home, 0f, 0f);
            var beside = Crate(home, 30f, 10f);
            var far = Crate(away, 20f, -40f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(2), "two clusters");
            Assume.That(Frame.ClusterOf(a), Is.Not.SameAs(Frame.ClusterOf(far)), "100 km apart is two clusters");
            Assert.IsNull(PhysicsFrames.Current, "outside every callback");
            return (a, beside, far);
        }

        // ------------------------------------------------------------------------------------ 1: Offset and Distance

        [Test]
        public void OffsetAndDistanceAreRightAcrossClustersInOneClusterAndOutsideTheFrame()
        {
            var (a, beside, far) = TwoClusters();

            // Across clusters, 100 km.
            var expected = far.FramePosition - a.FramePosition;
            var offset = PhysicsFrames.Offset(a, far);
            double distance = PhysicsFrames.Distance(a, far);
            double angle = Angle(offset, expected);
            double distanceError = Math.Abs(distance - Length(expected));
            double rawError = Math.Abs((far.transform.position - a.transform.position).magnitude - Length(expected));
            TestContext.WriteLine($"across clusters: distance {distance:0.000} m, {distanceError * 1000:0.0000} mm off; direction {angle:0.0e0} rad off (the raw position difference is {rawError / 1000:0.0} km off)");
            Assert.That(distanceError, Is.LessThan(1e-3), "the distance to 1 mm, in double");
            Assert.That(angle, Is.LessThan(1e-6), "the direction to 1e-6");
            Assert.That(Math.Abs(offset.magnitude - distance), Is.LessThan(0.02), "the offset's length is the distance, to a float's step at 100 km");
            Assert.That(Math.Abs(PhysicsFrames.Distance(far, a) - distance), Is.LessThan(1e-6), "the same both ways");

            // In one cluster: the raw difference, to a float's step there.
            var near = PhysicsFrames.Offset(a, beside);
            var raw = beside.transform.position - a.transform.position;
            float step = 2f * Mathf.Max(StepAt(a.transform.position), StepAt(beside.transform.position));
            TestContext.WriteLine($"in one cluster: Offset {near}, raw difference {raw}, {(near - raw).magnitude * 1000:0.000} mm apart (float step {step * 1000:0.000} mm)");
            Assert.That((near - raw).magnitude, Is.LessThanOrEqualTo(step), "within one cluster the offset is the raw position difference");
            Assert.That((a.transform.position + near - beside.transform.position).magnitude, Is.LessThanOrEqualTo(step), "position + Offset is where the other is");

            // To a frame point, to a child collider, to an attached object.
            var toPoint = PhysicsFrames.Offset(a, Frame, far.FramePosition);
            Assert.That((toPoint - offset).magnitude, Is.LessThan(1e-3f), "to the far crate's frame point as to the crate");
            Assert.That(Math.Abs(PhysicsFrames.Distance(a, Frame, far.FramePosition) - distance), Is.LessThan(1e-6));
            var collider = far.GetComponentInChildren<Collider>();
            Assert.That(Angle(PhysicsFrames.Offset(a.GetComponent<Rigidbody>(), collider), expected), Is.LessThan(1e-6), "any component of either");
            var marker = new GameObject("marker");
            _loose.Add(marker);
            var markerAt = far.FramePosition + new Double3(0.0, 10.0, 0.0);
            Frame.Attach(marker.transform, markerAt);
            Assert.That(Math.Abs(PhysicsFrames.Distance(a, marker.transform) - Distance(markerAt, a.FramePosition)), Is.LessThan(1e-3), "to an object put in with Attach");

            // Outside the frame, in the scope's own space: the planet stands at the scope's origin with no turn.
            var outside = new GameObject("beacon");
            _loose.Add(outside);
            outside.transform.position = new Vector3(0f, 260_000f, 0f);
            var toBeacon = new Double3(0.0, 260_000.0, 0.0) - a.FramePosition;
            double beaconError = Math.Abs(PhysicsFrames.Distance(a, outside.transform) - Length(toBeacon));
            TestContext.WriteLine($"to something outside the frame, {Length(toBeacon) / 1000:0.0} km: {beaconError * 1000:0.000} mm off");
            Assert.That(beaconError, Is.LessThan(0.02), "across frames of one scope, to the precision of the outside thing's float position");
            Assert.That(Angle(PhysicsFrames.Offset(a, outside.transform), toBeacon), Is.LessThan(1e-6));
        }

        private static float StepAt(Vector3 p)
        {
            float m = Mathf.Max(Mathf.Abs(p.x), Mathf.Max(Mathf.Abs(p.y), Mathf.Abs(p.z)));
            return m == 0f ? float.Epsilon : (float)(Math.Pow(2, Math.Floor(Math.Log(m, 2)) - 23));
        }

        [Test]
        public void OffsetAndDistanceAllocateNothing()
        {
            var (a, _, far) = TwoClusters();
            PhysicsFrames.Offset(a, far);
            PhysicsFrames.Distance(a, far);
            // GC.GetAllocatedBytesForCurrentThread reads 0 under Unity's Mono whatever is allocated: Unity's own constraint counts.
            Assert.That(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    PhysicsFrames.Offset(a, far);
                    PhysicsFrames.Distance(a, Frame, far.FramePosition);
                    using (PhysicsFrames.Near(far)) { }
                }
            }, UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not), "no allocation");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) PhysicsFrames.Offset(a, far);
            watch.Stop();
            TestContext.WriteLine($"1,000 times Offset, Distance and Near: 0 bytes; Offset {watch.Elapsed.TotalMilliseconds * 1000.0 / 1000:0.00} µs each");
        }

        // ------------------------------------------------------------------------------------ 2: Near

        [Test]
        public void NearAnEntityMakesTheFrameAnswerForItsClusterAndRestoresOnDispose()
        {
            var (a, _, far) = TwoClusters();
            var primary = Frame.Primary;
            var thing = Frame.ClusterOf(a) == primary ? far : a;
            var other = thing == a ? far : a;
            var cluster = Frame.ClusterOf(thing);
            var otherCluster = Frame.ClusterOf(other);
            Assume.That(cluster, Is.Not.SameAs(primary), "the entity is not in the primary cluster");

            using (PhysicsFrames.Near(thing))
            {
                Assert.AreSame(cluster, PhysicsFrames.Current, "its cluster is current");
                Assert.AreEqual(cluster.PhysicsScene, Frame.PhysicsScene, "PhysicsScene is its cluster's");
                Assert.AreSame(cluster.Root, Frame.Root, "Root is its cluster's");
                Assert.AreEqual(cluster.Scene, Frame.Scene, "Scene is its cluster's");
                Assert.That((Frame.LocalToSimulation(thing.FramePosition) - thing.transform.position).magnitude, Is.LessThan(1e-3f), "LocalToSimulation through its cluster");
                Assert.That(Distance(Frame.SimulationToLocalPrecise(thing.transform.position), thing.FramePosition), Is.LessThan(1e-3), "SimulationToLocal through its cluster");
                using (PhysicsFrames.Near(other.GetComponentInChildren<Collider>()))
                {
                    Assert.AreSame(otherCluster.Root, Frame.Root, "nested: the inner scope's cluster");
                    Assert.AreEqual(otherCluster.PhysicsScene, Frame.PhysicsScene);
                }
                Assert.AreSame(cluster.Root, Frame.Root, "the outer scope's cluster again");
                var twice = PhysicsFrames.Near(other);
                twice.Dispose();
                twice.Dispose();
                Assert.AreSame(cluster, PhysicsFrames.Current, "a second Dispose does nothing");
            }
            Assert.IsNull(PhysicsFrames.Current, "restored on Dispose");

            var loose = new GameObject("in no frame");
            _loose.Add(loose);
            using (PhysicsFrames.Near(loose.transform))
                Assert.IsNull(PhysicsFrames.Current, "Near something in no frame is a scope that does nothing");
            using (PhysicsFrames.Near(thing))
            using (PhysicsFrames.Near(loose.transform))
                Assert.AreSame(cluster, PhysicsFrames.Current, "nor does it clear the current cluster");
        }

        [Test]
        public void NearAPointNearNoClusterReservesAPlaceThatWorks()
        {
            TwoClusters();
            int before = Frame.Clusters.Count;
            var p = new Double3(50_000.0, Top + 30_000.0, 0.0); // 30 km and more from both
            var go = new GameObject("placed near");
            _loose.Add(go);
            using (PhysicsFrames.Near(Frame, p))
            {
                Assert.AreEqual(before + 1, Frame.Clusters.Count, "a place is reserved");
                var reserved = PhysicsFrames.Current;
                Assert.IsNotNull(reserved);
                Assert.AreSame(reserved.Root, Frame.Root, "Root is the reserved cluster's");
                go.transform.SetParent(Frame.Root, false);
                go.transform.position = Frame.LocalToSimulation(p);
            }
            double error = Distance(Frame.LocalOf(go.transform), p);
            TestContext.WriteLine($"put under Near(frame, p).Root at LocalToSimulation(p): {error * 1000:0.000} mm from p");
            Assert.That(error, Is.LessThan(1e-3), "it stands at the point");
            Assert.IsNull(PhysicsFrames.Current);

            using (PhysicsFrames.Near(Frame, Frame.LocalOf(go.transform) + new Double3(3.0, 0.0, 0.0)))
                Assert.AreSame(Frame.ClusterOf(go.transform), PhysicsFrames.Current, "a point beside it names the same cluster");
        }

        // ------------------------------------------------------------------------------------ 3: the ambiguity warning

        [Test]
        public void AFrameWideReadWithSeveralClustersAndNoneCurrentWarnsOncePerCallSite()
        {
            PhysicsFrames.WarnWalkInterval = 0f;
            PhysicsFrames.ResetWarnings();
            var warnings = new List<string>();
            void Listen(string message, string stack, LogType type)
            {
                if (type == LogType.Warning && message.Contains(AmbiguityText)) warnings.Add(message);
            }
            Application.logMessageReceived += Listen;
            try
            {
                // One cluster: nothing to warn about.
                var home = AddGroundChunk(8410, new Vector3(0f, Top, 0f));
                var a = Crate(home, 0f, 0f);
                Tick(NetworkTime.SecondsToTicks(0.5));
                Assume.That(Frame.Clusters.Count, Is.EqualTo(1));
                for (int i = 0; i < 3; i++) { _ = Frame.PhysicsScene; _ = Frame.Root; }
                Assert.AreEqual(0, warnings.Count, "no warning with one cluster");

                var away = AddGroundChunk(8411, new Vector3(100_000f, Top, 0f));
                var far = Crate(away, 0f, 0f);
                Tick(NetworkTime.SecondsToTicks(1.0));
                Assume.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(2));
                warnings.Clear();
                PhysicsFrames.ResetWarnings();

                for (int i = 0; i < 5; i++) // one call site
                {
                    if (Shared) _ = Frame.Root;
                    else _ = Frame.PhysicsScene;
                }
                Assert.AreEqual(1, warnings.Count, "once for a call site read five times");
                StringAssert.Contains("PhysicsSceneAt", warnings[0], "the message names the fix");
                StringAssert.Contains("PhysicsFrames.Near", warnings[0]);
                StringAssert.Contains(nameof(AFrameWideReadWithSeveralClustersAndNoneCurrentWarnsOncePerCallSite), warnings[0], "and the call site");
                _ = Frame.Origin;                                   // a second site
                _ = _planet.Carried.ContentRoot;                    // a third, through the container
                Assert.AreEqual(3, warnings.Count, "once more for each other call site");
                if (Shared)
                {
                    _ = Frame.PhysicsScene;
                    _ = Frame.Scene;
                    Assert.AreEqual(3, warnings.Count, "the frame's one scene is no ambiguous read when its clusters share it (D20)");
                }

                using (PhysicsFrames.Near(far))
                {
                    _ = Frame.Root;
                    _ = Frame.Scene;
                }
                Assert.AreEqual(3, warnings.Count, "not inside Near");
                Frame.PhysicsSceneAt(a.transform.position);
                Frame.SimulationToLocalPrecise(far.transform.position);
                Tick(PhysicsFrames.ClusterPassTicks * 2);
                Assert.AreEqual(3, warnings.Count, "not for reads by position, nor for Nebula's own reads during ticks and passes");
                TestContext.WriteLine(warnings[0]);
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }
        }
    }
}
