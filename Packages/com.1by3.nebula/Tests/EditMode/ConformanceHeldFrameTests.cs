using System;
using System.Collections.Generic;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 91 (<c>docs/frame-clusters.md</c> D31, NEB-519): a client holds the frame its render anchor stands
    /// in at its simulation pose and poses the rest of the world about it.
    /// <list type="bullet">
    /// <item>(a) A planet turning under the player turns the sky: over a simulated day the sun's direction and a second
    /// planet's direction in the held frame match double-precision truth to float noise, the ambient probe turns with
    /// the sun, and nothing in the held frame is written.</item>
    /// <item>(b) Walking from the planet into a parked ship, the ship flying off into space, and the pawn stepping out:
    /// the held frame changes (planet, then ship, then the client folds) with no visible jump near the camera.</item>
    /// <item>(c) The held frame's origin moves by the client's own rule (1,024 m, 512 m steps) without a tear, and the
    /// prediction sees no correction.</item>
    /// <item>(d) A second camera far from the lead one sees a consistent scene, to a float's spacing at its distance.</item>
    /// <item>(e) <see cref="PhysicsFrame.Shifted"/> and <see cref="NetworkBehaviour.OnOriginShifted"/> keep their D29 meaning.</item>
    /// </list>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker); the client half switches the process to a rendering client, as
    /// scenario 49 does.
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceHeldFrameTests
    {
        private const string Scope = "system/held-frame";
        private const float Cell = 32768f;
        private const float Dt = 1f / 60f;

        /// <summary>A chunk of the planet's ground 204.8 km from its centre, tilted as a sphere's are.</summary>
        private static readonly Vector3 GroundLocal = new Vector3(0f, 117480f, 167760f);
        private static readonly Quaternion GroundRotation = Quaternion.Euler(-55f, 0f, 0f);
        private static readonly Vector3 Axis = new Vector3(0.2f, 1f, 0.1f).normalized;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private RuntimeGrid _grid;
        private Container _home;
        private Vector3 _homeAt;
        private ushort _planetPrefab, _shipPrefab, _thingPrefab;
        private NetworkIdentity _planet;
        private SphericalHarmonicsL2 _probe;
        private readonly List<GameObject> _objects = new List<GameObject>();

        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame PlanetFrame => _planet.Carried.Frame;

        [SetUp]
        public void SetUp()
        {
            PhysicsFrames.ForgetFollowHold();
            ClientScene.ResetForNewSession();
            ClientScene.TestDeltaTime = Dt;
            _probe = RenderSettings.ambientProbe;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * Cell;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _grid = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_grid, NebulaRoles.Worker, true, null);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "planet";
            box.Size = Vector3.one * 500_000f;
            box.OwnPhysicsFrame = true;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);

            var ship = new GameObject("ship-prefab");
            ship.AddComponent<NetworkIdentity>();
            var shipBox = ship.AddComponent<Container>();
            shipBox.ContainerId = "ship";
            shipBox.Size = new Vector3(10f, 6f, 20f);
            shipBox.Center = new Vector3(0f, 3f, 0f);
            shipBox.OwnPhysicsFrame = true;
            ship.AddComponent<NetworkTransform>();
            _shipPrefab = _mesh.RegisterPrefab(ship);

            var thing = new GameObject("thing-prefab");
            thing.AddComponent<NetworkIdentity>();
            thing.AddComponent<ShiftCounter>();
            _thingPrefab = _mesh.RegisterPrefab(thing);

            _home = Chunk(Vector3Int.zero);
            _homeAt = _home.transform.position;
            _planet = W1.SpawnServerDriven(_planetPrefab, _home, _homeAt, Quaternion.identity);
            Assume.That(PlanetFrame, Is.Not.Null, "the planet has its frame");
            Assume.That(_planet.transform.parent, Is.SameAs(_home.transform), "the planet hangs under its chunk, as a replica does");
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.EndSimulation();
            PhysicsFrames.ForgetFollowHold();
            PhysicsFrames.RenderAnchor = null;
            PhysicsFrames.ContentAnchor = null;
            PhysicsFrames.EndDrawing();
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            // Back to the scope's space and folded before the process stops being a client.
            ClientScene.ForceFolded = true;
            PhysicsFrames.PoseForRender();
            ClientScene.ResetForNewSession();
            RenderSettings.ambientProbe = _probe;
            SceneRenderOrigin.ResetForNewSession();
            NebulaRuntime.IsClient = false;
            NebulaRuntime.IsServer = true;
            _mesh.Dispose();
            NebulaChunks.ResetForNewSession();
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.RuntimeBoundsInFrame = null;
            ContainerRegistry.Rebuild();
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
        }

        /// <summary>Counts the scope shifts an entity hears of.</summary>
        private sealed class ShiftCounter : NetworkBehaviour
        {
            public int Count;
            public Vector3 Last;
            public override void OnOriginShifted(Vector3 delta) { Count++; Last = delta; }
        }

        // ------------------------------------------------------------------------------------ helpers

        private Container Chunk(Vector3Int coord)
        {
            var container = ContainerRegistry.RegisterRuntime(_grid.IdOf(coord), _grid.BoundsOf(coord), new InstanceContainerInfo
            {
                InstanceId = _grid.InstanceId,
                ScopeKey = _grid.ScopeKey,
                PartId = ChunkKeys.PartId(coord),
            });
            ContainerRegistry.ApplyLease(container.ContainerId, W1.Id, W1.Index, 1);
            return container;
        }

        private NetworkIdentity SpawnInFrame(ushort prefab, Container box, Vector3 local, Quaternion rotation)
        {
            NetworkIdentity e = null;
            W1.Act(() =>
            {
                e = NetworkPrefabs.Instantiate(prefab, Vector3.zero, Quaternion.identity, box.ContentRoot);
                e.transform.SetLocalPositionAndRotation(local, rotation);
                W1.Instance.SpawnServerDriven(e, box);
            });
            Assume.That(e.Container, Is.SameAs(box));
            if (e.transform.parent == box.ContentRoot) e.transform.SetLocalPositionAndRotation(local, rotation);
            return e;
        }

        private Transform InFrame(PhysicsFrame frame, string name, Vector3 local, Quaternion rotation)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            frame.Attach(go.transform, Double3.From(local), rotation);
            return go.transform;
        }

        private Transform Child(Transform parent, string name, Vector3 local)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = local;
            return go.transform;
        }

        /// <summary>The planet at its scope-space pose, written as the client's interpolation writes it: under its chunk.</summary>
        private void PlacePlanet(Double3 center, Quaternion turn) =>
            _planet.transform.SetLocalPositionAndRotation((center - Double3.From(_homeAt)).ToVector3(), turn);

        private static Quaternion Turn(double degrees) => Quaternion.AngleAxis((float)(23.4 + degrees), Axis);

        /// <summary>The planet's centre in the scope's space that puts the ground point at the scope's origin at turn 0.</summary>
        private static Double3 CentreFor(Quaternion turn, Double3 groundLocal) => Double3.Zero - PhysicsFrames.Rotate(turn, groundLocal);

        private static double Length(Double3 v) => Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

        private static double AngleBetween(Double3 a, Double3 b)
        {
            var cx = a.Y * b.Z - a.Z * b.Y;
            var cy = a.Z * b.X - a.X * b.Z;
            var cz = a.X * b.Y - a.Y * b.X;
            var dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            return Math.Atan2(Math.Sqrt(cx * cx + cy * cy + cz * cz), dot);
        }

        private static void AsClient()
        {
            NebulaRuntime.IsServer = false;
            NebulaRuntime.IsClient = true;
            Assume.That(PhysicsFrames.RendersFrames);
        }

        /// <summary><paramref name="t"/>'s position as the camera sees it, in its own axes, in double.</summary>
        private static Double3 SeenFrom(Transform camera, Transform t)
        {
            var d = Double3.From(t.position) - Double3.From(camera.position);
            return PhysicsFrames.Rotate(Quaternion.Inverse(camera.rotation), d);
        }

        // ------------------------------------------------------------------------------------ (a) a turning planet

        /// <summary>
        /// A planet turning through a whole day under a player standing on it, 205 km from its centre: the client holds the
        /// planet's frame (its pivot and root at the identity every frame, nothing under it written), and the sun (a
        /// <see cref="ScopeAnchored"/> light) and a second planet are posed about it. Their directions in the held frame
        /// match the double-precision truth (the scope-space direction turned by the inverse of the planet's turn) to a
        /// float's noise, and the ambient probe, lit from the sun in the scope's space, is turned with it.
        /// </summary>
        [Test]
        public void ATurningPlanetTurnsTheSkyNotTheGround()
        {
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal + new Vector3(3.2f, 1f, -2.2f), GroundRotation);
            var rock = InFrame(PlanetFrame, "rock", GroundLocal + new Vector3(12f, 0.5f, 7f), GroundRotation);
            var far = W1.SpawnServerDriven(_planetPrefab, _home, _homeAt + new Vector3(4.1e6f, 1.3e6f, -7.7e6f), Quaternion.identity);
            var farCentre = Double3.From(far.transform.position);
            var sunDirection = new Double3(0.8, 0.3, -0.52);
            sunDirection = new Double3(sunDirection.X / Length(sunDirection), sunDirection.Y / Length(sunDirection), sunDirection.Z / Length(sunDirection));
            var sun = new GameObject("sun");
            _objects.Add(sun);
            sun.AddComponent<Light>().type = LightType.Directional;
            sun.transform.rotation = Quaternion.LookRotation(sunDirection.ToVector3());
            var anchored = sun.AddComponent<ScopeAnchored>();
            var probe = new SphericalHarmonicsL2();
            probe.AddAmbientLight(new Color(0.05f, 0.05f, 0.08f));
            probe.AddDirectionalLight(sunDirection.ToVector3(), Color.white, 1f);
            RenderSettings.ambientProbe = probe;

            AsClient();
            PhysicsFrames.RenderAnchor = pawn.transform;
            var ground = Double3.From(GroundLocal);
            var centre = CentreFor(Turn(0), ground);
            PlacePlanet(centre, Turn(0));
            PhysicsFrames.PoseForRender();
            Assert.IsTrue(ClientScene.Holding, $"the client holds a frame ({ClientScene.Reason})");
            Assert.AreSame(PlanetFrame, ClientScene.HeldFrame, "the planet's");
            var pawnLocal = pawn.transform.localPosition;
            var rockLocal = rock.localPosition;
            var origin = PlanetFrame.Cluster.Origin;

            const int Steps = 360;
            double worstSun = 0, worstFar = 0, worstProbe = 0;
            var probeDirections = new[] { Vector3.up, Vector3.right, Vector3.forward, new Vector3(-0.6f, 0.2f, 0.77f).normalized };
            var shown = new Color[probeDirections.Length];
            var expected = new Color[probeDirections.Length];
            for (int i = 1; i <= Steps; i++)
            {
                var turn = Turn(i * 360.0 / Steps);
                PlacePlanet(centre, turn);
                PhysicsFrames.PoseForRender();
                Assert.AreSame(PlanetFrame, ClientScene.HeldFrame, $"step {i}: still held");
                Assert.AreEqual(Vector3.zero, PlanetFrame.Pivot.position, "the pivot stays at the identity");
                Assert.AreEqual(Quaternion.identity, PlanetFrame.Pivot.rotation);
                Assert.AreEqual(pawnLocal, pawn.transform.localPosition, "nothing under the root is written");
                Assert.AreEqual(rockLocal, rock.localPosition);

                var unturn = Quaternion.Inverse(turn);
                // The sun: its scope-space direction, seen from the planet's own axes.
                var sunTruth = PhysicsFrames.Rotate(unturn, sunDirection);
                worstSun = Math.Max(worstSun, AngleBetween(sunTruth, Double3.From(sun.transform.forward)));
                // The far planet, seen from the ground point.
                var fromGround = farCentre - (centre + PhysicsFrames.Rotate(turn, ground));
                var farTruth = PhysicsFrames.Rotate(unturn, fromGround);
                var farShown = Double3.From(far.transform.position) - PlanetFrame.LocalToRenderPrecise(ground);
                worstFar = Math.Max(worstFar, AngleBetween(farTruth, farShown));
                // The ambient probe lights the scene as the sun does now.
                var truthProbe = new SphericalHarmonicsL2();
                truthProbe.AddAmbientLight(new Color(0.05f, 0.05f, 0.08f));
                truthProbe.AddDirectionalLight(sunTruth.ToVector3(), Color.white, 1f);
                RenderSettings.ambientProbe.Evaluate(probeDirections, shown);
                truthProbe.Evaluate(probeDirections, expected);
                for (int d = 0; d < shown.Length; d++)
                    worstProbe = Math.Max(worstProbe, Math.Abs(shown[d].r - expected[d].r) + Math.Abs(shown[d].g - expected[d].g) + Math.Abs(shown[d].b - expected[d].b));
            }
            TestContext.WriteLine($"[held] a day in {Steps} steps: sun off by {worstSun:E2} rad, far planet by {worstFar:E2} rad, probe by {worstProbe:E2}; " +
                $"origin {origin}, {ClientScene.HeldPoses} held poses, {ClientScene.FoldedPoses} folded");
            Assert.That(worstSun, Is.LessThan(2e-6), "the sun's direction is the truth to float noise");
            Assert.That(worstFar, Is.LessThan(2e-6), "so is the far planet's");
            // The probe is posed in steps of AmbientProbeStepDegrees (0.05 deg): a sun turned by up to that much.
            Assert.That(worstProbe, Is.LessThan(0.01), "the ambient probe turns with the sun");
            Assert.That(AngleBetween(sunDirection, Double3.From(anchored.ScopeRotation * Vector3.forward)), Is.LessThan(1e-6), "the sun's scope-space pose is unchanged");
        }

        /// <summary>The ambient probe's turn is the probe lit from the turned light, whatever the turn (least-squares fit, D31).</summary>
        [Test]
        public void TheAmbientProbeTurnsExactly()
        {
            var light = new Vector3(0.3f, 0.8f, -0.52f).normalized;
            var probe = new SphericalHarmonicsL2();
            probe.AddAmbientLight(new Color(0.1f, 0.2f, 0.3f));
            probe.AddDirectionalLight(light, new Color(1f, 0.9f, 0.7f), 1.5f);
            var turn = Quaternion.Euler(37f, -121f, 14f);
            var turned = ClientScene.Rotate(probe, turn);
            var truth = new SphericalHarmonicsL2();
            truth.AddAmbientLight(new Color(0.1f, 0.2f, 0.3f));
            truth.AddDirectionalLight(turn * light, new Color(1f, 0.9f, 0.7f), 1.5f);
            for (int rgb = 0; rgb < 3; rgb++)
                for (int k = 0; k < 9; k++)
                    Assert.AreEqual(truth[rgb, k], turned[rgb, k], 1e-4f, $"channel {rgb}, coefficient {k}");
            var back = ClientScene.Rotate(turned, Quaternion.Inverse(turn));
            for (int rgb = 0; rgb < 3; rgb++)
                for (int k = 0; k < 9; k++)
                    Assert.AreEqual(probe[rgb, k], back[rgb, k], 1e-4f, "and back");
        }

        // ------------------------------------------------------------------------------------ (b) changing the held frame

        /// <summary>
        /// The pawn walks from a turning planet's ground into a parked ship; the ship lifts off and flies out of the
        /// planet's frame into space; the pawn steps out of the ship. The client holds the planet, then the ship (the
        /// planet's frame no longer holds the anchor's chain), then folds (the anchor is in open space). Near the camera
        /// (a rig on the pawn) nothing jumps at any of the changes: what stands still in the ship stays put against the
        /// camera to well under a millimetre, and the planet's rock moves on smoothly as the ship flies from it.
        /// </summary>
        [Test]
        public void ThePlanetThenTheShipThenOpenSpaceWithNoJump()
        {
            var ground = Double3.From(GroundLocal);
            // Content enough that the planet outweighs the ship while it is parked.
            for (int i = 0; i < 24; i++) InFrame(PlanetFrame, "ground-" + i, GroundLocal + new Vector3(i * 9f, 0f, -i * 7f), GroundRotation);
            var rock = InFrame(PlanetFrame, "rock", GroundLocal + GroundRotation * new Vector3(6f, 0.5f, 4f), GroundRotation);
            var ship = SpawnInFrame(_shipPrefab, _planet.Carried, GroundLocal + GroundRotation * new Vector3(0f, 0.5f, 15f), GroundRotation);
            var shipFrame = ship.Carried.Frame;
            Assume.That(shipFrame, Is.Not.Null);
            var crate = InFrame(shipFrame, "crate", new Vector3(1f, 0.5f, 2f), Quaternion.identity);
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal + GroundRotation * new Vector3(0f, 1f, 13f), GroundRotation);
            var camera = Child(pawn.transform, "camera", new Vector3(0f, 1.7f, -3f));

            AsClient();
            PhysicsFrames.RenderAnchor = camera;
            var centre = CentreFor(Turn(0), ground);
            const double DegreesPerFrame = 0.002;
            PlacePlanet(centre, Turn(0));
            PhysicsFrames.PoseForRender();
            Assert.AreSame(PlanetFrame, ClientScene.HeldFrame, "the planet is held");

            // Half a metre a frame along the planet's own y (away from the ground here): the ship's pose is written in the
            // planet's container, 205 km from its centre, where a float holds a multiple of 1/64 m exactly and a turned step
            // would round differently every frame (a game writes what stands near the ground in its chunk).
            var lift = Vector3.up * 0.5f;
            var shipLocal = PlanetFrame.LocalOf(ship.transform);
            var lastPawn = SeenFrom(camera, pawn.transform);
            var lastCrate = SeenFrom(camera, crate);
            var lastRock = SeenFrom(camera, rock);
            Double3 lastRockStep = default;
            double worstStill = 0, worstRock = 0;
            int worstStillAt = 0, worstRockAt = 0;
            double stepOut = double.NaN, worstRockTurned = 0;
            int worstRockTurnedAt = 0, worstRockTruthAt = 0;
            double worstRockTruth = 0;
            string stepOutWhere = "";
            var held = new List<string>();
            string lastName = null;
            for (int i = 1; i <= 240; i++)
            {
                var turn = Turn(i * DegreesPerFrame);
                PlacePlanet(centre, turn);
                if (i == 60)
                {
                    // Into the ship: on a client the world pose is kept and the pawn hangs under the ship's frame root.
                    pawn.SetContainer(ship.Carried);
                    Assume.That(PhysicsFrames.IsUnder(pawn.transform, shipFrame.Cluster.Root));
                }
                if (i > 60 && i <= 120)
                {
                    shipLocal += Double3.From(lift);
                    ship.SetLocalPose(_planet.Carried, shipLocal.ToVector3(), GroundRotation);
                }
                // Out of the planet's frame into the scope's space, as a replica's container change does it.
                if (i == 121) ship.SetContainer(_home);
                if (i >= 121)
                {
                    // Flying on as it did, now written in the scope's space (as the wire carries it).
                    shipLocal += Double3.From(lift);
                    var shipScope = centre + PhysicsFrames.Rotate(turn, shipLocal);
                    ship.SetLocalPose(_home, (shipScope - Double3.From(_homeAt)).ToVector3(), turn * GroundRotation);
                }
                Double3 pawnInScope = default;
                if (i == 180)
                {
                    // Out of the ship into open space: the world pose is kept, in the scene the last pass posed (the ship's).
                    pawn.SetContainer(_home);
                    pawnInScope = ClientScene.SceneToScope(Double3.From(pawn.transform.position));
                }
                PhysicsFrames.PoseForRender();
                if (i == 180)
                {
                    // Folded, the scene is the scope's space: the pawn stands where it stepped out.
                    stepOut = Length(Double3.From(pawn.transform.position) - pawnInScope);
                    stepOutWhere = $"pawn under '{(pawn.transform.parent != null ? pawn.transform.parent.name : "-")}', {Length(pawnInScope):0} m from the scope's origin";
                }
                var name = ClientScene.HeldFrame == PlanetFrame ? "planet" : ClientScene.HeldFrame == shipFrame ? "ship" : "folded:" + ClientScene.Reason;
                if (name != lastName) held.Add(name + "@" + i);
                lastName = name;

                var seenPawn = SeenFrom(camera, pawn.transform);
                var seenCrate = SeenFrom(camera, crate);
                var seenRock = SeenFrom(camera, rock);
                if (i >= 60 && i < 180)
                {
                    // Pawn and crate stand still in the ship until the pawn steps out, and so against the camera on the pawn.
                    double still = Math.Max(Length(seenPawn - lastPawn), Length(seenCrate - lastCrate));
                    if (still > worstStill) { worstStill = still; worstStillAt = i; }
                }
                var rockStep = seenRock - lastRock;
                // The rock moves on smoothly: no jump from one frame to the next. While the planet is held it is drawn
                // without the planet's turn; once it is not, through the planet's float rotation, whose grain at the rock's
                // 205 km from the planet's centre is centimetres a frame (as before D31: the wire's rotation is a float).
                // At 180 the pawn leaves the ship, which the planet's turn carries at about 7 m a frame, for open space: the
                // rock's step changes there, by that motion.
                double rockJump = Length(rockStep - lastRockStep);
                if (i > 62 && i <= 120 && rockJump > worstRock) { worstRock = rockJump; worstRockAt = i; }
                if (i > 120 && i != 180 && i != 181 && rockJump > worstRockTurned) { worstRockTurned = rockJump; worstRockTurnedAt = i; }
                // Wherever the rock is drawn, it is where the frames' poses in the scope's space, composed in double from
                // the same float inputs, put it against the camera: holding one frame or another adds nothing to the grain.
                var rockScope = PlanetFrame.LocalToScopePrecise(PlanetFrame.PointOf(rock, Vector3.zero));
                Double3 cameraScope;
                Quaternion cameraRotation;
                if (PhysicsFrames.IsUnder(camera, shipFrame.Cluster.Root))
                {
                    cameraScope = shipFrame.LocalToScopePrecise(shipFrame.PointOf(camera, Vector3.zero));
                    cameraRotation = shipFrame._scopeRotation * PhysicsFrames.RotationIn(camera, shipFrame.Cluster.Root);
                }
                else if (PhysicsFrames.IsUnder(camera, PlanetFrame.Cluster.Root))
                {
                    cameraScope = PlanetFrame.LocalToScopePrecise(PlanetFrame.PointOf(camera, Vector3.zero));
                    cameraRotation = PlanetFrame._scopeRotation * PhysicsFrames.RotationIn(camera, PlanetFrame.Cluster.Root);
                }
                else ClientScene.ScopePoseOf(camera, out cameraScope, out cameraRotation);
                var rockTruth = PhysicsFrames.Rotate(Quaternion.Inverse(cameraRotation), rockScope - cameraScope);
                double rockOff = Length(seenRock - rockTruth);
                if (rockOff > worstRockTruth) { worstRockTruth = rockOff; worstRockTruthAt = i; }
                lastRockStep = rockStep;
                lastPawn = seenPawn;
                lastCrate = seenCrate;
                lastRock = seenRock;
            }
            TestContext.WriteLine($"[held] path {string.Join(", ", held)}; still things moved at most {worstStill * 1000:0.000} mm a frame (at {worstStillAt}), the rock's step changed by at most {worstRock * 1000:0.000} mm while the planet was held (at {worstRockAt}), " +
                $"{worstRockTurned * 1000:0.000} mm drawn through its turn (at {worstRockTurnedAt}), off its double truth by at most {worstRockTruth * 1000:0.000} mm (at {worstRockTruthAt}); stepping out the pawn moved {stepOut * 1000:0.000} mm in the scope's space ({stepOutWhere})");
            Assert.AreEqual(new[] { "planet@1", "ship@121", "folded:OpenSpace@180" }, held.ToArray(), "the held frame changes as the anchor's chain does");
            Assert.That(worstStill, Is.LessThan(1e-3), "nothing near the camera jumps");
            Assert.That(worstRock, Is.LessThan(1e-3), "the rock moves on without a jump while the planet is held");
            // Once the planet is not held its rock is drawn through the planet's float rotation, whose grain at 205 km is
            // centimetres a frame (worstRockTurned, logged); against the double truth of the same inputs it is exact.
            Assert.That(worstRockTruth, Is.LessThan(1e-3), "the rock is where the frames' double poses put it, held or not, at every change");
            // A client crossing keeps the world pose through Unity's float parenting about the new box, here about a
            // kilometre off: a float's grain at that distance, as before D31.
            Assert.That(stepOut, Is.LessThan(2e-6 * 972 + 1e-4), "the pawn steps out where it stood, as the client folds");
        }

        // ------------------------------------------------------------------------------------ (c) the held frame's origin

        /// <summary>
        /// A predicted pawn walks 1.5 km across the ground of a held planet at 150 m/s. The client moves the held frame's
        /// origin by its own rule (past 1,024 m, to the 512 m grid), with the frame at its simulation pose throughout: the
        /// prediction step reads the same frame-local pose before and after (no correction), the ground near the camera
        /// moves on without a tear, and the origin moves once per kilometre, never back.
        /// </summary>
        [Test]
        public void AHeldFrameMovesItsOriginWithoutATear()
        {
            var ground = Double3.From(GroundLocal);
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var camera = Child(pawn.transform, "camera", new Vector3(0f, 1.7f, -3f));
            AsClient();
            PhysicsFrames.RenderAnchor = camera;
            var centre = CentreFor(Turn(0), ground);
            PlacePlanet(centre, Turn(0));
            PhysicsFrames.PoseForRender();
            Assume.That(ClientScene.HeldFrame, Is.SameAs(PlanetFrame));
            var frame = PlanetFrame;
            int shifted = 0;
            Vector3 lastShift = default;
            frame.Shifted += d => { shifted++; lastShift = d; };
            long movesBefore = PhysicsFrames.ClientOriginMoves;
            var start = frame.PointOf(pawn.transform, Vector3.zero);
            var walk = Double3.From(GroundRotation * new Vector3(2.5f, 0f, 0f));
            // Rocks along the way, a metre to the side of the pawn's path.
            var rocks = new List<Transform>();
            for (int k = 0; k <= 30; k++) rocks.Add(InFrame(frame, "rock-" + k, (ground + PhysicsFrames.Rotate(GroundRotation, new Double3(k * 50.0, 0.0, 1.0))).ToVector3(), GroundRotation));
            var lastSeen = new Double3[rocks.Count];
            var lastStep = new Double3[rocks.Count];
            double worstTear = 0, worstCorrection = 0;
            const int Steps = 600;
            for (int i = 1; i <= Steps; i++)
            {
                // FixedUpdate: the predicted step, in the frame's simulation pose (the held frame is already there).
                PhysicsFrames.BeginSimulation(_planet.Carried, pawn.transform);
                var before = frame.PointOf(pawn.transform, Vector3.zero);
                worstCorrection = Math.Max(worstCorrection, Length(before - (start + new Double3(walk.X * (i - 1), walk.Y * (i - 1), walk.Z * (i - 1)))));
                frame.Attach(pawn.transform, before + walk, GroundRotation);
                PhysicsFrames.EndSimulation(true);
                PhysicsFrames.PoseForRender();
                Assert.AreSame(frame, ClientScene.HeldFrame, $"step {i}: held ({ClientScene.Reason})");
                for (int k = 0; k < rocks.Count; k++)
                {
                    var seen = SeenFrom(camera, rocks[k]);
                    var step = seen - lastSeen[k];
                    if (i > 2) worstTear = Math.Max(worstTear, Length(step - lastStep[k]));
                    lastStep[k] = step;
                    lastSeen[k] = seen;
                }
            }
            long moves = PhysicsFrames.ClientOriginMoves - movesBefore;
            TestContext.WriteLine($"[held] walked {Steps * 2.5:0} m: origin moved {moves} time(s), Shifted raised {shifted} time(s) (last {lastShift}), origin now {frame.Origin}; " +
                $"tear {worstTear * 1000:0.000} mm, correction {worstCorrection * 1000:0.000} mm");
            Assert.That(moves, Is.InRange(1, 2), "the origin moved once per kilometre or so, by the client's rule");
            Assert.AreEqual(moves, shifted, "each move raised Shifted once (D29)");
            for (int axis = 0; axis < 3; axis++)
            {
                float r = Mathf.Abs(lastShift[axis]) % 512f;
                Assert.That(Mathf.Min(r, 512f - r), Is.LessThan(1e-2f), "snapped to 512 m");
            }
            Assert.That(worstTear, Is.LessThan(1e-3), "nothing near the camera tears at a move");
            Assert.That(worstCorrection, Is.LessThan(1e-4), "the prediction reads the pose it left: no correction");
        }

        // ------------------------------------------------------------------------------------ (d) two cameras

        /// <summary>
        /// A second camera (a security camera on a mast 30 km across the planet, and one on a ship's hull in space 3 km
        /// away) sees the same consistent scene as the lead camera on the pawn: what it sees nearby is where double-precision
        /// truth puts it, to a float's spacing at the camera's distance from the scene's origin (the limit: the lead camera
        /// alone is kept near Unity's origin).
        /// </summary>
        [Test]
        public void ASecondCameraSeesTheSameScene()
        {
            var ground = Double3.From(GroundLocal);
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var lead = Child(pawn.transform, "lead-camera", new Vector3(0f, 1.7f, -3f));
            var mastLocal = ground + PhysicsFrames.Rotate(GroundRotation, new Double3(30000.0, 12.0, 0.0));
            var mast = InFrame(PlanetFrame, "mast-camera", mastLocal.ToVector3(), GroundRotation);
            var postLocal = mastLocal + PhysicsFrames.Rotate(GroundRotation, new Double3(4.0, -11.0, 9.0));
            var post = InFrame(PlanetFrame, "post", postLocal.ToVector3(), GroundRotation);
            var ship = W1.SpawnServerDriven(_shipPrefab, _home, _homeAt + new Vector3(1800f, 2400f, -400f), Quaternion.Euler(10f, 20f, 30f));
            var hull = Child(ship.transform, "hull-camera", new Vector3(0f, 6f, 10f));
            var beacon = W1.SpawnServerDriven(_thingPrefab, _home, _homeAt + new Vector3(1806f, 2401f, -392f), Quaternion.identity);
            AsClient();
            PhysicsFrames.RenderAnchor = lead;
            var centre = CentreFor(Turn(0), ground);
            double worstMast = 0, worstHull = 0;
            for (int i = 0; i < 120; i++)
            {
                var turn = Turn(i * 0.01);
                PlacePlanet(centre, turn);
                PhysicsFrames.PoseForRender();
                Assume.That(ClientScene.HeldFrame, Is.SameAs(PlanetFrame));
                // The mast camera: the post's offset in the planet's own axes, seen in the camera's axes.
                var truth = PhysicsFrames.Rotate(Quaternion.Inverse(GroundRotation), postLocal - mastLocal);
                worstMast = Math.Max(worstMast, Length(SeenFrom(mast, post) - truth));
                // The hull camera, in the scope's space: the beacon's offset seen in the camera's axes.
                ClientScene.ScopePoseOf(hull, out var hullScope, out var hullRotation);
                ClientScene.ScopePoseOf(beacon.transform, out var beaconScope, out _);
                var hullTruth = PhysicsFrames.Rotate(Quaternion.Inverse(hullRotation), beaconScope - hullScope);
                worstHull = Math.Max(worstHull, Length(SeenFrom(hull, beacon.transform) - hullTruth));
            }
            double mastDistance = Length(Double3.From(mast.position));
            double hullDistance = Length(Double3.From(hull.position));
            TestContext.WriteLine($"[held] second cameras: the mast {mastDistance:0} m from the scene's origin sees {worstMast * 1000:0.000} mm off, " +
                $"the hull {hullDistance:0} m away {worstHull * 1000:0.000} mm off");
            // A float's spacing at the camera's distance, a few times over for the sums Unity composes: its distance in the
            // scene, or in the frame from the lead camera, whichever is larger (the scene distance follows where the worker's
            // claim layout put the mast's cluster, D42, while the rounding was the same, 1.118 mm, at 3,893 m and at 932 m).
            double mastScale = Math.Max(mastDistance, Length(mastLocal - ground));
            Assert.That(worstMast, Is.LessThan(4e-7 * mastScale + 1e-4), "the mast camera sees the post where it is, to a float at its distance");
            Assert.That(worstHull, Is.LessThan(4e-7 * hullDistance + 1e-4), "so does the hull camera");
        }

        // ------------------------------------------------------------------------------------ (e) shift events

        /// <summary>
        /// While a frame is held, a scope's origin shift still tells an entity in the scope's space by how much its scope
        /// coordinates moved (<see cref="NetworkBehaviour.OnOriginShifted"/>), and nothing in the scene moves: the entity,
        /// the scope's runtime boxes and a <see cref="ScopeAnchored"/> object keep their scene poses, their scope-space
        /// poses moved by the delta. The held frame's own origin is untouched and raises no <see cref="PhysicsFrame.Shifted"/>.
        /// </summary>
        [Test]
        public void AScopeShiftKeepsItsMeaningAndMovesNothingInTheScene()
        {
            var ground = Double3.From(GroundLocal);
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var drone = W1.SpawnServerDriven(_thingPrefab, _home, _homeAt + new Vector3(120f, 40f, -60f), Quaternion.Euler(0f, 30f, 0f));
            var counter = drone.GetComponent<ShiftCounter>();
            var dome = new GameObject("sky-dome");
            _objects.Add(dome);
            dome.transform.SetPositionAndRotation(new Vector3(5f, 6f, 7f), Quaternion.Euler(0f, 0f, 20f));
            dome.AddComponent<MeshRenderer>();
            var anchored = dome.AddComponent<ScopeAnchored>();
            AsClient();
            PhysicsFrames.RenderAnchor = pawn.transform;
            var turn = Turn(17.0);
            PlacePlanet(CentreFor(turn, ground), turn);
            PhysicsFrames.PoseForRender();
            Assume.That(ClientScene.HeldFrame, Is.SameAs(PlanetFrame));
            int frameShifts = 0;
            PlanetFrame.Shifted += _ => frameShifts++;
            var droneScene = drone.transform.position;
            var domeScene = dome.transform.position;
            var homeScene = _home.transform.position;
            var pawnScene = pawn.transform.position;
            var sceneOrigin = ClientScene.SceneOriginInScope;
            var planetLocal = _planet.transform.localPosition;
            var planetLocalRotation = _planet.transform.localRotation;
            ClientScene.ScopePoseOf(_home.transform, out var homeScope, out _);
            ClientScene.ScopePoseOf(_planet.transform, out var planetScope, out _);
            ClientScene.ScopePoseOf(drone.transform, out var droneScope, out _);
            var domeScope = anchored.ScopePosition;
            var origin = PlanetFrame.Cluster.Origin;

            _grid.ShiftOrigin(new Vector3Int(2, 0, -1));
            PhysicsFrames.PoseForRender();

            var delta = counter.Last;
            Assert.AreEqual(1, counter.Count, "the entity heard of the shift once");
            Assert.That(delta.magnitude, Is.GreaterThan(Cell), "by the scope's delta");
            ClientScene.ScopePoseOf(drone.transform, out var droneScopeAfter, out _);
            Assert.That(Length(droneScopeAfter - (droneScope + delta)), Is.LessThan(1e-3), "its scope-space pose moved by the delta");
            // The drone and its chunk stand about 200 km from the scene's origin (the held ground), where a float's step is
            // 16 mm: their scene poses are written again from double after the shift and may round to the next float.
            float droneMoved = Vector3.Distance(droneScene, drone.transform.position);
            float homeMoved = Vector3.Distance(homeScene, _home.transform.position);
            TestContext.WriteLine($"[held] scope shift {delta}: the drone {droneScene.magnitude:0} m from the scene's origin moved {droneMoved * 1000:0.000} mm in the scene, " +
                $"its chunk {homeMoved * 1000:0.000} mm, the pawn {Vector3.Distance(pawnScene, pawn.transform.position) * 1000:0.000} mm; " +
                $"the scene's origin in the scope moved by the delta to {Length(ClientScene.SceneOriginInScope - sceneOrigin - Double3.From(delta)) * 1000:0.000} mm");
            ClientScene.ScopePoseOf(_home.transform, out var homeScopeAfter, out _);
            ClientScene.ScopePoseOf(_planet.transform, out var planetScopeAfter, out _);
            TestContext.WriteLine($"[held] shift detail: planet under '{(_planet.transform.parent != null ? _planet.transform.parent.name : "-")}', its local pose moved " +
                $"{Vector3.Distance(planetLocal, _planet.transform.localPosition) * 1000:0.000} mm, turned {Quaternion.Angle(planetLocalRotation, _planet.transform.localRotation):E2} deg; " +
                $"chunk's scope pose off the delta by {Length(homeScopeAfter - homeScope - Double3.From(delta)) * 1000:0.000} mm, the planet's {Length(planetScopeAfter - planetScope - Double3.From(delta)) * 1000:0.000} mm");
            Assert.That(droneMoved, Is.LessThan(2.5e-7f * droneScene.magnitude + 1e-4f), "its scene pose did not move, to a float at its distance");
            Assert.That(homeMoved, Is.LessThan(2.5e-7f * homeScene.magnitude + 1e-4f), "nor did its chunk's");
            Assert.AreEqual(pawnScene, pawn.transform.position, "and nothing in the held frame was written");
            Assert.That(Length(anchored.ScopePosition - (domeScope + delta)), Is.LessThan(1e-3), "the anchored dome moved with the scope");
            Assert.That(Vector3.Distance(domeScene, dome.transform.position), Is.LessThan(1e-3f), "and stayed put in the scene");
            Assert.AreEqual(origin, PlanetFrame.Cluster.Origin, "the held frame's origin is its own");
            Assert.AreEqual(0, frameShifts, "and raised nothing");
            Assert.AreEqual(Vector3.zero, PlanetFrame.Pivot.position, "the held frame is still at the identity");
        }

        /// <summary>
        /// The client folds, and says why, wherever a frame cannot be held: no anchor; an anchor in open space; and an
        /// anchor moving through the frame faster than its origin rule allows. Each path is counted.
        /// </summary>
        [Test]
        public void TheClientFoldsWhereNoFrameCanBeHeld()
        {
            var ground = Double3.From(GroundLocal);
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var outside = W1.SpawnServerDriven(_thingPrefab, _home, _homeAt + new Vector3(10f, 0f, 0f), Quaternion.identity);
            AsClient();
            var turn = Turn(0);
            PlacePlanet(CentreFor(turn, ground), turn);
            PhysicsFrames.PoseForRender();
            Assert.AreEqual(ClientScene.FoldReason.NoAnchor, ClientScene.Reason);
            PhysicsFrames.RenderAnchor = outside.transform;
            PhysicsFrames.PoseForRender();
            Assert.AreEqual(ClientScene.FoldReason.OpenSpace, ClientScene.Reason);
            PhysicsFrames.RenderAnchor = pawn.transform;
            PhysicsFrames.PoseForRender();
            Assert.IsTrue(ClientScene.Holding);
            // 600 m/s through the frame: its origin would move every 1.7 s.
            for (int i = 0; i < 60; i++)
            {
                PlanetFrame.Attach(pawn.transform, PlanetFrame.PointOf(pawn.transform, Vector3.zero) + Double3.From(GroundRotation * new Vector3(10f, 0f, 0f)), GroundRotation);
                PhysicsFrames.PoseForRender();
            }
            Assert.AreEqual(ClientScene.FoldReason.FastMotion, ClientScene.Reason, "too fast to hold");
            for (int i = 0; i < 60; i++) PhysicsFrames.PoseForRender();
            Assert.IsTrue(ClientScene.Holding, "held again once it slows down");
            Assert.That(ClientScene.FoldedPosesFor(ClientScene.FoldReason.NoAnchor), Is.EqualTo(1));
            Assert.That(ClientScene.FoldedPosesFor(ClientScene.FoldReason.OpenSpace), Is.EqualTo(1));
            Assert.That(ClientScene.FoldedPosesFor(ClientScene.FoldReason.FastMotion), Is.GreaterThan(0));
            Assert.That(ClientScene.HeldPoses, Is.GreaterThan(0));
            Assert.AreEqual(ClientScene.HeldPoses + ClientScene.FoldedPoses, 3 + 120, "every pose counted on one path");
        }

        /// <summary>A drawn object at the top of the scope's scene that nothing poses is warned about once, by name; a marked one is not.</summary>
        [Test]
        public void AnUnmarkedDrawnRootIsWarnedAboutOnce()
        {
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var stray = new GameObject("stray-sky");
            _objects.Add(stray);
            stray.AddComponent<MeshRenderer>();
            var marked = new GameObject("marked-sky");
            _objects.Add(marked);
            marked.AddComponent<MeshRenderer>();
            marked.AddComponent<ScopeAnchored>();
            AsClient();
            PhysicsFrames.RenderAnchor = pawn.transform;
            PlacePlanet(CentreFor(Turn(0), Double3.From(GroundLocal)), Turn(0));
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("'stray-sky' is drawn in the scope's scene"));
            PhysicsFrames.PoseForRender();
            int warned = ClientScene.WarnedCount;
            ClientScene.WarnUnposed(new List<PhysicsFrame> { PlanetFrame }, pawn.transform, now: true);
            ClientScene.WarnUnposed(new List<PhysicsFrame> { PlanetFrame }, pawn.transform, now: true);
            // The test runner's own scene may hold other drawn roots (a default light): they are warned about too.
            Assert.IsTrue(ClientScene.WarnedAbout(stray), "the unmarked one is warned about");
            Assert.IsFalse(ClientScene.WarnedAbout(marked), "the marked one is not");
            Assert.AreEqual(warned, ClientScene.WarnedCount, "once: scanning again warns about nothing new");
        }

        /// <summary>
        /// A drawn root the game poses in the scene itself is not warned about, marked with a <see cref="PosedInScene"/>
        /// component or with <see cref="ClientScene.MarkPosedInScene"/>, and Nebula writes nothing to it; an unmarked one
        /// still is, and its warning names both markers.
        /// </summary>
        [Test]
        public void ARootTheGamePosesInTheSceneIsNotWarnedAbout()
        {
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, GroundLocal, GroundRotation);
            var stray = new GameObject("stray-fx");
            _objects.Add(stray);
            stray.AddComponent<MeshRenderer>();
            var byComponent = new GameObject("far-ground");
            _objects.Add(byComponent);
            byComponent.AddComponent<MeshRenderer>();
            byComponent.AddComponent<PosedInScene>();
            var byCall = new GameObject("fx-pool");
            _objects.Add(byCall);
            byCall.AddComponent<MeshRenderer>();
            ClientScene.MarkPosedInScene(byCall);
            try
            {
                var placed = new Vector3(12.5f, -3f, 40f);
                byComponent.transform.SetPositionAndRotation(placed, Quaternion.Euler(0f, 30f, 0f));
                byCall.transform.position = placed;
                AsClient();
                PhysicsFrames.RenderAnchor = pawn.transform;
                PlacePlanet(CentreFor(Turn(0), Double3.From(GroundLocal)), Turn(0));
                UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(
                    "'stray-fx' is drawn in the scope's scene.*ScopeAnchored.*PosedInScene.*ClientScene\\.MarkPosedInScene"));
                PhysicsFrames.PoseForRender();
                ClientScene.WarnUnposed(new List<PhysicsFrame> { PlanetFrame }, pawn.transform, now: true);
                PhysicsFrames.PoseForRender();
                Assert.IsTrue(ClientScene.Holding, "the client holds the planet's frame");
                Assert.IsTrue(ClientScene.WarnedAbout(stray), "the unmarked one is still warned about");
                Assert.IsFalse(ClientScene.WarnedAbout(byComponent), "the one with PosedInScene is not");
                Assert.IsFalse(ClientScene.WarnedAbout(byCall), "the one marked by the call is not");
                Assert.IsTrue(ClientScene.IsPosedInScene(byComponent) && ClientScene.IsPosedInScene(byCall));
                Assert.IsFalse(ClientScene.IsPosedInScene(stray));
                Assert.AreEqual(placed, byComponent.transform.position, "Nebula writes nothing to a root posed by the game");
                Assert.AreEqual(placed, byCall.transform.position, "nor to one marked by the call");
            }
            finally
            {
                ClientScene.UnmarkPosedInScene(byCall);
            }
            Assert.IsFalse(ClientScene.IsPosedInScene(byCall), "unmarked");
        }

        // ------------------------------------------------------------------------------------ (f) a ship held in open space

        /// <summary>
        /// Move the scope's chunks out of the registry's tree to the top of a scene of their own, as
        /// <see cref="InstanceScenes"/> does for a scope with its own physics scene. Outside play mode a runtime scene cannot
        /// be created, so a preview scene stands in for it: what matters is that each chunk is a scene root.
        /// </summary>
        private UnityEngine.SceneManagement.Scene IntoInstanceScene(params Container[] chunks)
        {
            var scene = EditorSceneManager.NewPreviewScene();
            foreach (var c in chunks)
            {
                c.transform.SetParent(null, true);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(c.gameObject, scene);
                Assume.That(c.transform.parent, Is.Null, "a root of the scope's scene, as the game has it");
            }
            return scene;
        }

        /// <summary>Back under the registry's tree, and the stand-in scene closed, so tear-down finds what it made.</summary>
        private static void OutOfInstanceScene(UnityEngine.SceneManagement.Scene scene, params Container[] chunks)
        {
            foreach (var c in chunks) if (c != null) c.transform.SetParent(ContainerRegistry.RuntimeRoot, true);
            EditorSceneManager.ClosePreviewScene(scene);
        }

        /// <summary>
        /// (f) A passenger standing aboard a ship in open space: the client holds the ship's frame, and the scope's chunks,
        /// roots of the scope's own scene as a game with instance scenes has them, are posed about it with everything under
        /// them. The ship's own body (under its chunk), a beacon floating beside it in the same chunk and the next chunk are
        /// drawn where double-precision truth puts them about the held frame while the ship flies and turns; nothing is left
        /// at its scope pose (the fault seen in a game: the hull drawn 1.2 km away, the passenger in open sky).
        /// </summary>
        [Test]
        public void AShipHeldInOpenSpacePosesTheScopesChunksAboutIt()
        {
            var shipLocal = new Vector3(1500f, 800f, -2200f);
            var ship = W1.SpawnServerDriven(_shipPrefab, _home, _homeAt + shipLocal, Quaternion.Euler(0f, 33f, 0f));
            var shipFrame = ship.Carried.Frame;
            Assume.That(shipFrame, Is.Not.Null);
            Assume.That(ship.transform.parent, Is.SameAs(_home.transform), "the ship hangs under its chunk, in open space");
            var hull = Child(ship.transform, "hull", new Vector3(0f, 3f, -8f));
            var pawn = SpawnInFrame(_thingPrefab, ship.Carried, new Vector3(0f, 0.5f, 2f), Quaternion.identity);
            var eye = Child(pawn.transform, "eye", new Vector3(0f, 1.7f, 0f));
            var beaconLocal = shipLocal + new Vector3(30f, 4f, -45f);
            var beacon = W1.SpawnServerDriven(_thingPrefab, _home, _homeAt + beaconLocal, Quaternion.identity);
            var next = Chunk(new Vector3Int(1, 0, 0));
            var nextScope = Double3.From(next.transform.position);
            var homeScope = Double3.From(_homeAt);
            var scene = IntoInstanceScene(_home, next);
            try
            {
                AsClient();
                PhysicsFrames.RenderAnchor = eye;
                double worstHull = 0, worstBeacon = 0, worstNext = 0, farthestHull = 0;
                for (int i = 0; i < 90; i++)
                {
                    // The ship flies and turns, written as the client's interpolation writes a replica: under its chunk.
                    var local = Double3.From(shipLocal) + new Double3(i * 2.5, 0.0, i * -1.5);
                    var turn = Quaternion.Euler(i * 0.2f, 33f + i * 0.5f, 0f);
                    ship.transform.SetLocalPositionAndRotation(local.ToVector3(), turn);
                    PhysicsFrames.PoseForRender();
                    Assert.AreSame(shipFrame, ClientScene.HeldFrame, $"frame {i}: the client holds the ship's frame ({ClientScene.Reason})");
                    var shipScope = homeScope + local;
                    var hullScope = shipScope + PhysicsFrames.Rotate(turn, new Double3(0.0, 3.0, -8.0));
                    worstHull = Math.Max(worstHull, Length(Double3.From(hull.position) - ClientScene.ScopeToScene(hullScope)));
                    worstBeacon = Math.Max(worstBeacon, Length(Double3.From(beacon.transform.position) - ClientScene.ScopeToScene(homeScope + Double3.From(beaconLocal))));
                    worstNext = Math.Max(worstNext, Length(Double3.From(next.transform.position) - ClientScene.ScopeToScene(nextScope)));
                    farthestHull = Math.Max(farthestHull, Length(Double3.From(hull.position) - Double3.From(eye.position)));
                }
                TestContext.WriteLine($"[held] ship in open space: hull {worstHull * 1000:0.000} mm, beacon {worstBeacon * 1000:0.000} mm, next chunk " +
                    $"{worstNext * 1000:0.000} mm from truth; the hull at most {farthestHull:0.00} m from the eye");
                Assert.That(farthestHull, Is.LessThan(15.0), "the ship's own body is drawn around the passenger");
                Assert.That(worstHull, Is.LessThan(1e-3), "the hull where it is, about the held frame");
                Assert.That(worstBeacon, Is.LessThan(1e-3), "a replica in the same chunk, too");
                Assert.That(worstNext, Is.LessThan(5e-3), "and the next chunk, 32 km off, to a float there");
            }
            finally
            {
                PhysicsFrames.RenderAnchor = null;
                ClientScene.ForceFolded = true;
                PhysicsFrames.PoseForRender();
                OutOfInstanceScene(scene, _home, next);
            }
        }

        /// <summary>
        /// What holding a ship in open space costs each frame: 27 posed roots (two chunks at the top of the scope's scene and
        /// 25 <see cref="ScopeAnchored"/> roots standing in for more; Nebula writes each the same way), each with a town's
        /// deep hierarchy as <see cref="FrameDrawCostTests"/> builds it (six buildings of ten parts of ten pieces, 667
        /// transforms, a renderer on every fourth piece). The pose's time and the roots written each frame, with the ship
        /// still, flying straight and turning; what the written roots then cost Unity to sync and draw is the dirtied
        /// transform count (<see cref="FrameDrawCostTests"/> prices it). Measures only; output tagged <c>[held-ship-cost]</c>.
        /// </summary>
        [Test]
        [Category("Measure")]
        [Explicit("A measure: run on its own")]
        public void AShipHeldInOpenSpaceCostsPerFrame()
        {
            var shipLocal = new Vector3(1500f, 800f, -2200f);
            var ship = W1.SpawnServerDriven(_shipPrefab, _home, _homeAt + shipLocal, Quaternion.Euler(0f, 33f, 0f));
            var pawn = SpawnInFrame(_thingPrefab, ship.Carried, new Vector3(0f, 0.5f, 2f), Quaternion.identity);
            var eye = Child(pawn.transform, "eye", new Vector3(0f, 1.7f, 0f));
            var chunks = new List<Container> { _home, Chunk(new Vector3Int(1, 0, 0)) };
            var random = new System.Random(519);
            int transforms = 0;
            // 25 ScopeAnchored roots stand in for the other chunks: Nebula writes a posed root the same way whatever it is.
            var roots = new List<Transform>();
            foreach (var c in chunks) roots.Add(c.transform);
            for (int i = 0; i < 25; i++)
            {
                var sky = new GameObject("far-" + i);
                _objects.Add(sky);
                sky.transform.position = new Vector3((i % 5 - 2) * 32768f, 0f, (i / 5 - 2) * 32768f + 65536f);
                sky.AddComponent<ScopeAnchored>();
                roots.Add(sky.transform);
            }
            foreach (var root in roots)
            {
                int piece = 0;
                for (int b = 0; b < 6; b++)
                {
                    // Built apart and hung under the root whole, as a prefab instance arrives.
                    var building = new GameObject("building").transform;
                    _objects.Add(building.gameObject);
                    transforms++;
                    for (int p = 0; p < 10; p++)
                    {
                        var part = new GameObject("part").transform;
                        part.SetParent(building, false);
                        part.localPosition = new Vector3((float)random.NextDouble() * 8f - 4f, p * 0.6f, (float)random.NextDouble() * 8f - 4f);
                        transforms++;
                        for (int l = 0; l < 10; l++, piece++)
                        {
                            var leaf = new GameObject("piece");
                            leaf.transform.SetParent(part, false);
                            leaf.transform.localPosition = new Vector3((float)random.NextDouble() * 2f - 1f, (float)random.NextDouble(), (float)random.NextDouble() * 2f - 1f);
                            transforms++;
                            if (piece % 4 == 0) leaf.AddComponent<MeshRenderer>();
                        }
                    }
                    building.SetParent(root, false);
                    building.localPosition = new Vector3((float)random.NextDouble() * 4000f - 2000f, 0f, (float)random.NextDouble() * 4000f - 2000f);
                }
            }
            var scene = IntoInstanceScene(chunks.ToArray());
            try
            {
                AsClient();
                PhysicsFrames.RenderAnchor = eye;
                var modes = new[] { ("still", false, false), ("flying straight", true, false), ("turning", false, true), ("flying and turning", true, true) };
                int f = 0;
                foreach (var (name, flying, turning) in modes)
                {
                    var times = new List<double>();
                    int written = 0, frames = 0;
                    for (int i = 0; i < 100; i++, f++)
                    {
                        var local = Double3.From(shipLocal) + (flying ? new Double3(f * 2.5, 0.0, f * -1.5) : Double3.Zero);
                        var turn = Quaternion.Euler(0f, 33f + (turning ? f * 0.5f : 0f), 0f);
                        if (i == 0 || flying || turning) ship.transform.SetLocalPositionAndRotation(local.ToVector3(), turn);
                        foreach (var r in roots) r.hasChanged = false;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        PhysicsFrames.PoseForRender();
                        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                        Assume.That(ClientScene.HeldFrame, Is.SameAs(ship.Carried.Frame));
                        if (i < 10) continue;
                        times.Add((t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        foreach (var r in roots) if (r.hasChanged) written++;
                        frames++;
                    }
                    times.Sort();
                    TestContext.WriteLine($"[held-ship-cost] {name}: pose {times[times.Count / 2]:0.000} ms median, {times[(int)(times.Count * 0.95)]:0.000} ms p95; " +
                        $"{(double)written / frames:0.0} of {roots.Count} roots written a frame (2 chunks, 25 ScopeAnchored), {transforms + roots.Count} transforms under them");
                }
            }
            finally
            {
                PhysicsFrames.RenderAnchor = null;
                ClientScene.ForceFolded = true;
                PhysicsFrames.PoseForRender();
                OutOfInstanceScene(scene, chunks.ToArray());
            }
        }
    }
}
