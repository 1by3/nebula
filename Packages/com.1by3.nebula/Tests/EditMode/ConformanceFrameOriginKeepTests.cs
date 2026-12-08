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
    /// Conformance scenario 89 (<c>docs/frame-clusters.md</c>, "Where a cluster's origin sits", NEB-515): what the game's third verification round
    /// found about where a cluster's origin sits. A claim refit does not move the origin of a cluster whose members did
    /// not move; with one cluster, loaded containers with nothing simulated in them do not pull the origin; an empty first
    /// cluster takes over another, so a frame back to one group is back to one cluster with no claims.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>). Both scene modes.
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameOriginKeepTests
    {
        private readonly ClusterScenes _mode;

        public ConformanceFrameOriginKeepTests(ClusterScenes mode) { _mode = mode; }

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ConformanceMesh.Worker W1 => _mesh[0];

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
            _scope = ContainerRegistry.RegisterRuntime(960, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "origin-keep-planet";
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

        private Container Chunk(ulong runtimeId, Vector3 center, bool ground = true)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            if (ground)
            {
                var slab = new GameObject("ground");
                slab.transform.SetParent(chunk.transform, false);
                slab.transform.localPosition = new Vector3(0f, -0.5f, 0f);
                slab.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            }
            return chunk;
        }

        private static void Release(Container chunk)
        {
            ContainerRegistry.UnregisterRuntime(chunk.RuntimeId);
            if (chunk != null) Object.DestroyImmediate(chunk.gameObject);
        }

        private NetworkIdentity Crate(Container chunk) => ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, chunk, new Vector3(0.3f, 0.5f, 0.2f));

        private void Tick(int ticks)
        {
            for (int i = 0; i < ticks; i++) W1.Tick(_tick++);
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        // ------------------------------------------------------------------------------------ 1: a claim refit

        [Test]
        public void AClaimRefitDoesNotMoveTheOriginOfAClusterWhoseMembersDidNotMove()
        {
            float r = Reach;
            var home = Chunk(8900, new Vector3(0f, Top, 0f));
            var east = Chunk(8901, new Vector3(r, Top, 0f), ground: false);
            var far = Chunk(8902, new Vector3(100_000f, Top, 0f));
            var standing = Crate(home);
            Crate(far);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.EqualTo(2), "a town and a far place: two clusters, claims on");
            var cluster = Frame.ClusterOf(standing);
            var origin = cluster.Origin;
            var sim = standing.transform.position;
            var claimLo = cluster.ClaimLo;
            var claimSize = cluster.ClaimSize;
            long shifts = 0;
            // The town's cells change on the side away from the standing crate: one gone east, one come west.
            Release(east);
            var west = Chunk(8903, new Vector3(-r, Top, 0f), ground: false);
            double worst = 0.0;
            for (int i = 0; i < PhysicsFrames.ClusterPassTicks * 6; i++)
            {
                Tick(1);
                if (!cluster.Origin.Equals(origin)) shifts++;
                worst = Math.Max(worst, (standing.transform.position - sim).magnitude);
            }
            TestContext.WriteLine($"claim {claimLo}+{claimSize} -> {cluster.ClaimLo}+{cluster.ClaimSize}; origin shifts {shifts}; the standing crate moved {worst * 1000:0.000} mm in simulation space, {sim.magnitude:0} m from Unity's origin");
            Assert.AreSame(cluster, Frame.ClusterOf(standing));
            Assert.IsTrue(cluster.HasClaim, "it still has a claim that holds its cells");
            Assert.AreEqual(0, shifts, "the refit kept the cluster's origin");
            Assert.That(worst, Is.LessThan(1e-3), "and the standing crate where it stood in simulation space");
            Assert.That(west.transform.position.magnitude, Is.LessThan(4f * r), "the new member about the same origin");
        }

        // ------------------------------------------------------------------------------------ 2: one cluster, nothing simulated

        [Test]
        public void WithOneClusterLoadedContainersWithNothingSimulatedDoNotPullTheOrigin()
        {
            float r = Reach;
            var home = Chunk(8910, new Vector3(0f, Top, 0f));
            var standing = Crate(home);
            // A line of loaded chunks running 6 reaches east, touching: one cluster with the town.
            for (int i = 1; i <= 6; i++) Chunk(8910 + (ulong)i, new Vector3(i * r, Top, 0f), ground: false);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.EqualTo(1));
            var cluster = Frame.Clusters[0];
            Assert.That(standing.transform.position.magnitude, Is.LessThan(PhysicsFrames.OriginShiftStep * 1.5f),
                "the origin follows what is simulated (the crate), not the loaded chunks' bounds");
            // The crate goes: nothing is simulated in the cluster; the origin stays where it was.
            var origin = cluster.Origin;
            W1.Act(() => W1.Instance.Despawn(standing));
            Tick(PhysicsFrames.ClusterPassTicks * 4);
            Assert.AreEqual(origin, cluster.Origin, "with nothing simulated, loaded containers alone do not move the origin");
            // Something simulated again, at the east end: the origin follows it.
            var east = Crate(ContainerRegistry.GetRuntime(8916));
            Tick(PhysicsFrames.ClusterPassTicks * 2);
            Assert.That(east.transform.position.magnitude, Is.LessThan(PhysicsFrames.OriginShiftStep * 1.5f), "and follows what is simulated when there is something");
        }

        // ------------------------------------------------------------------------------------ 3: an empty first cluster

        [Test]
        public void AnEmptyFirstClusterIsReplacedAndTheFrameIsBackToOneClusterWithNoClaims()
        {
            var home = Chunk(8920, new Vector3(0f, Top, 0f));
            var far = Chunk(8921, new Vector3(100_000f, Top, 0f));
            var leaving = Crate(home);
            var staying = Crate(far);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.EqualTo(2));
            Assume.That(Frame.ClusterOf(leaving), Is.SameAs(Frame.Clusters[0]), "the town is the frame's first cluster");
            Tick(NetworkTime.SecondsToTicks(1.0));
            var before = staying.FramePosition;
            var body = staying.GetComponent<Rigidbody>();
            // Everything leaves the first cluster.
            W1.Act(() => W1.Instance.Despawn(leaving));
            Release(home);
            double jump = 0.0;
            for (int i = 0; i < PhysicsFrames.ClusterPassTicks * 3; i++)
            {
                Tick(1);
                jump = Math.Max(jump, Distance(staying.FramePosition, before));
            }
            TestContext.WriteLine($"clusters {Frame.Clusters.Count}, claim unit {Frame.ClaimUnit}, frame position moved {jump * 1000:0.000} mm, {staying.transform.position.magnitude:0} m from Unity's origin, asleep {body.IsSleeping()}");
            Assert.AreEqual(1, Frame.Clusters.Count, "back to one cluster");
            Assert.AreEqual(0.0, Frame.ClaimUnit, "with no claims");
            Assert.AreSame(Frame.Clusters[0], Frame.ClusterOf(staying), "the far place is in the frame's first cluster now");
            Assert.That(jump, Is.LessThan(1e-3), "nothing simulated moved in the frame");
            // One cluster again, so its origin follows what it simulates (D19): an origin shift, announced as ever.
            Assert.That(staying.transform.position.magnitude, Is.LessThan(PhysicsFrames.OriginShiftStep * 1.5f), "and, one cluster again, near Unity's origin");
            Assert.AreEqual(staying.gameObject.scene, Frame.Clusters[0].Scene);
        }
    }
}
