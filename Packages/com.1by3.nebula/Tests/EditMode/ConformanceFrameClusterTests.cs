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
    /// Conformance scenario 81 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> M1, NEB-504): on a
    /// worker a frame's members carry its floating origin and its root stays at the identity (D1), so what stands in a
    /// chunk 200 km from a planet's centre is posed in Unity with numbers a few hundred metres long. With the root at minus
    /// the origin and the chunk at its frame-local 200 km, Unity composed a leaf's pose through the 200 km and it stepped
    /// by 15.6 mm (<c>docs/frame-clusters.md</c> §0 and §9).
    /// <para>
    /// Measured here: an entity standing in a hosted chunk whose centre is about 200 km from the frame's, stepped across
    /// 50 mm in 0.5 mm steps by setting its simulation-space position, reads back its <c>transform.localPosition</c>, its
    /// <see cref="NetworkIdentity.LocalPosition"/> (the wire value) and its <see cref="NetworkIdentity.FramePosition"/>
    /// within 0.1 mm of the exact value; an origin shift of several kilometres leaves its wire value, its frame
    /// position and the root's identity pose alone, and puts an attached object back at its exact frame-local point; and
    /// a small frame whose origin stays zero (a ship's) has its root and its children's local positions exactly what
    /// they were before clusters.
    /// </para>
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker, as scenario 45): the frame is a carrier's, its chunk a leased
    /// runtime child, its entity spawned by the worker; the scenes are preview scenes.
    /// </para>
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceFrameClusterTests
    {
        /// <summary>A planet of 205 km radius with headroom: the frame's box is 500 km on a side.</summary>
        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        /// <summary>The chunk's centre in the planet's own coordinates: about 200 km out.</summary>
        private static readonly Vector3 ChunkCenter = new Vector3(200_064f, 0f, 1_536f);
        /// <summary>Where a worker's origin rule (<see cref="PhysicsFrames.OriginShiftStep"/>) puts the origin for what stands in the chunk.</summary>
        private static readonly Double3 OriginNearChunk = new Double3(199_680.0, 0.0, 1_024.0);
        private const double Tolerance = 1e-4; // 0.1 mm

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private ushort _planetPrefab, _shipPrefab, _thingPrefab;
        private NetworkIdentity _planet;
        private readonly List<GameObject> _made = new List<GameObject>();
        private ConformanceMesh.Worker W1 => _mesh[0];

        [SetUp]
        public void SetUp()
        {
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * 1000f;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _scope = ContainerRegistry.RegisterRuntime(910, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            Assert.IsNotNull(_scope);
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "cluster-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);

            // A ship: a small framed carrier with a floor of its own, copied into its frame (D12).
            var ship = new GameObject("ship-prefab");
            ship.AddComponent<NetworkIdentity>();
            var hull = ship.AddComponent<Container>();
            hull.ContainerId = "cluster-ship";
            hull.Size = new Vector3(20f, 10f, 40f);
            hull.Center = Vector3.zero;
            hull.OwnPhysicsFrame = true;
            ship.AddComponent<NetworkTransform>();
            var floor = new GameObject("floor");
            floor.transform.SetParent(ship.transform, false);
            floor.transform.localPosition = new Vector3(0.25f, -1.5f, 2.125f);
            floor.AddComponent<BoxCollider>().size = new Vector3(18f, 0.2f, 38f);
            _shipPrefab = _mesh.RegisterPrefab(ship);

            var thing = new GameObject("thing-prefab");
            thing.AddComponent<NetworkIdentity>();
            _thingPrefab = _mesh.RegisterPrefab(thing);

            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _made) if (go != null) Object.DestroyImmediate(go);
            _made.Clear();
            _mesh.Dispose();
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
        }

        private PhysicsFrame Frame => _planet.Carried.Frame;

        private Container AddChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            return chunk;
        }

        private NetworkIdentity SpawnInChunk(Container chunk, Vector3 local)
        {
            NetworkIdentity e = null;
            W1.Act(() =>
            {
                e = NetworkPrefabs.Instantiate(_thingPrefab, Vector3.zero, Quaternion.identity, chunk.ContentRoot);
                e.transform.localPosition = local;
                W1.Instance.SpawnServerDriven(e, chunk);
            });
            return e;
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>A chunk 200 km out with the frame's origin near it, as a worker's origin rule leaves it, and an entity standing in it.</summary>
        private (Container chunk, NetworkIdentity entity) StandInTheFarChunk()
        {
            var chunk = AddChunk(8100, ChunkCenter);
            W1.Act(() => PhysicsFrames.ShiftOrigin(Frame, OriginNearChunk));
            var entity = SpawnInChunk(chunk, new Vector3(3.25f, 1f, -2f));
            Assert.AreEqual(chunk, entity.Container, "it stands in the chunk");
            return (chunk, entity);
        }

        // ------------------------------------------------------------------------------------ D1: members carry the origin

        [Test]
        public void AnEntityInAChunk200KmOutStepsWithinATenthOfAMillimetre()
        {
            var (chunk, entity) = StandInTheFarChunk();
            var chunkSim = Double3.From(ChunkCenter) - OriginNearChunk; // where the chunk is in simulation space, exactly
            double worstTransform = 0, worstWire = 0, worstFrame = 0;
            W1.Act(() =>
            {
                for (int i = 0; i <= 100; i++)
                {
                    // 50 mm in 0.5 mm steps, along a diagonal, set in simulation space.
                    var target = chunkSim + new Double3(3.25 + 0.0005 * i, 1.0 + 0.0002 * i, -2.0 - 0.0003 * i);
                    var set = target.ToVector3();
                    entity.transform.position = set;
                    var truthInChunk = Double3.From(set) - chunkSim;
                    var truthInFrame = OriginNearChunk + set;
                    worstTransform = Math.Max(worstTransform, Distance(truthInChunk, entity.transform.localPosition));
                    worstWire = Math.Max(worstWire, Distance(truthInChunk, entity.LocalPosition));
                    worstFrame = Math.Max(worstFrame, Distance(truthInFrame, entity.FramePosition));
                }
            });
            TestContext.WriteLine($"chunk {ChunkCenter} about origin {OriginNearChunk}: worst error over 101 steps of 0.5 mm: " +
                                  $"transform.localPosition {worstTransform * 1000:0.0000} mm, LocalPosition {worstWire * 1000:0.0000} mm, FramePosition {worstFrame * 1000:0.0000} mm");
            Assert.Less(worstTransform, Tolerance, "transform.localPosition within 0.1 mm");
            Assert.Less(worstWire, Tolerance, "the wire value within 0.1 mm");
            Assert.Less(worstFrame, Tolerance, "the frame position within 0.1 mm");
            Assert.That(chunk.transform.localPosition.magnitude, Is.LessThan(1_000f), "the chunk carries the origin: a few hundred metres from it, not 200 km");
        }

        [Test]
        public void AnOriginShiftMovesTheMembersAndLeavesTheRootAndTheWireAlone()
        {
            // One cluster for the chunk and the beacon 4 km from it (docs/frame-clusters.md D3): this scenario is about
            // an origin shift, not about clusters.
            Frame.ClusterReach = 16_384f;
            var (chunk, entity) = StandInTheFarChunk();
            var frame = Frame;
            Assert.AreEqual(1, frame.Clusters.Count, "one cluster");
            var cluster = frame.Clusters[0];
            Assert.AreSame(frame, cluster.Frame);
            Assert.AreSame(frame.Root, cluster.Root);
            Assert.AreEqual(frame.Scene, cluster.Scene);

            var shifted = OriginNearChunk + new Double3(4_096.0, 0.0, -3_072.0);
            // Something of the game's own put into the frame at a frame-local point (a beacon on the ground).
            var beacon = new GameObject("beacon");
            _made.Add(beacon);
            // Near where the origin is about to go, so its local position after the shift is a few hundred metres long
            // and a float holds it to well under 0.1 mm.
            var beaconAt = new Double3(203_876.123456, 3.0, -2_060.345678);
            W1.Act(() => frame.Attach(beacon.transform, beaconAt));
            Assert.AreSame(frame.Root, beacon.transform.parent, "attached under the root");
            Assert.AreEqual(frame.Root.gameObject.scene, beacon.scene, "in the frame's scene");

            Vector3 wireBefore = default;
            Double3 frameBefore = default;
            W1.Act(() =>
            {
                wireBefore = entity.LocalPosition;
                frameBefore = entity.FramePosition;
            });

            Vector3 heard = default;
            frame.Shifted += d => heard = d;
            W1.Act(() => PhysicsFrames.ShiftOrigin(frame, shifted));

            Assert.AreEqual(shifted, cluster.Origin, "the cluster's origin, in double");
            Assert.AreEqual(shifted.ToVector3(), frame.Origin, "the frame's origin, narrowed");
            Assert.AreEqual((OriginNearChunk - shifted).ToVector3(), heard, "Shifted reports the delta it always did");
            Assert.IsTrue(frame.Root.localPosition.Equals(Vector3.zero) && frame.Root.localRotation.Equals(Quaternion.identity), "the root stays at the identity");
            Assert.IsTrue(frame.Root.position.Equals(Vector3.zero), "and at Unity's origin");
            Assert.IsTrue(chunk.transform.localPosition.Equals((Double3.From(ChunkCenter) - shifted).ToVector3()), "the chunk posed again from its exact centre");
            Assert.That(Distance(Double3.From(ChunkCenter), frame.LocalOf(chunk.transform)), Is.LessThan(Tolerance), "LocalOf reads the chunk's centre");
            Assert.AreEqual(Double3.From(ChunkCenter), ContainerRegistry.PlacementOf(chunk).Center, "its placement is written back exactly");
            W1.Act(() =>
            {
                Assert.That(Vector3.Distance(wireBefore, entity.LocalPosition), Is.LessThan((float)Tolerance), "the wire value is unchanged");
                Assert.That(Distance(frameBefore, entity.FramePosition), Is.LessThan(Tolerance), "the frame position is unchanged");
            });
            Assert.That(Distance(beaconAt, frame.LocalOf(beacon.transform)), Is.LessThan(Tolerance), "the beacon reads its frame-local point");
            Assert.IsTrue(beacon.transform.localPosition.Equals((beaconAt - shifted).ToVector3()), "and was posed again from it");
            Assert.That(Vector3.Distance(frame.LocalToSimulation(beaconAt), beacon.transform.position), Is.LessThan((float)Tolerance), "LocalToSimulation(Double3) puts the point where the beacon is");
            Assert.That(Distance(beaconAt, frame.SimulationToLocalPrecise(beacon.transform.position)), Is.LessThan(Tolerance), "and SimulationToLocalPrecise takes it back");
            Assert.That(Vector3.Distance(frame.SimulationToLocal(beacon.transform.position), beaconAt.ToVector3()), Is.LessThan(0.02f), "the float forms keep their meaning, rounded at 200 km");
        }

        // ------------------------------------------------------------------------------------ a small frame is unchanged

        [Test]
        public void ASmallFrameWithItsOriginAtZeroIsExactlyAsBefore()
        {
            var ship = W1.SpawnServerDriven(_shipPrefab, _scope, _scope.transform.position + new Vector3(10f, 0f, -5f), Quaternion.identity);
            var frame = ship.Carried.Frame;
            Assert.IsNotNull(frame);
            Assert.AreEqual(Double3.Zero, frame.Clusters[0].Origin);
            var rider = W1.SpawnServerDriven(_thingPrefab, ship.Carried, Vector3.zero, Quaternion.identity);
            var local = new Vector3(1.5f, 0.25f, -3.125f);
            W1.Act(() => rider.SetLocalPose(ship.Carried, local, Quaternion.identity));
            Assert.AreSame(frame.Root, rider.transform.parent, "the rider hangs directly under the ship's root");

            Assert.IsTrue(frame.Root.localPosition.Equals(Vector3.zero) && frame.Root.position.Equals(Vector3.zero), "the root at the identity");
            Assert.IsTrue(rider.transform.localPosition.Equals(local), "the rider's localPosition is its frame-local position, bit for bit");
            Assert.AreEqual(Double3.From(local), frame.LocalOf(rider.transform), "LocalOf reads it exactly");
            W1.Act(() =>
            {
                Assert.IsTrue(rider.LocalPosition.Equals(local), "and so is its wire value");
                Assert.AreEqual(Double3.From(local), rider.FramePosition);
            });
            bool floorCopied = false;
            for (int i = 0; i < frame.Root.childCount; i++)
            {
                var child = frame.Root.GetChild(i);
                if (child.GetComponent<BoxCollider>() == null) continue;
                floorCopied = true;
                Assert.IsTrue(child.localPosition.Equals(new Vector3(0.25f, -1.5f, 2.125f)), "the floor's copy at its pose in the ship, bit for bit");
            }
            Assert.IsTrue(floorCopied, "the ship's floor is copied into its frame");
            Assert.IsTrue(frame.LocalToSimulation(local).Equals(local), "simulation space is frame-local space");
        }
    }
}
