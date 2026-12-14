using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Nebula.World;
using NUnit.Framework;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 94 (b) (<c>docs/frame-clusters.md</c> D35, NEB-524): a game that owns a scope's origin moves it in
    /// <see cref="NebulaClient.StateApplied"/>, after the frame's state is applied and before Nebula poses anything for
    /// drawing, so a far placement (a ship dropping out of a warp 51,000 km away) is drawn about the final origin on its
    /// first frame. Tier B: a real <see cref="NebulaClient"/> frame loop on a client-switched process, with a recording
    /// transport; the ship's spawn is handed to the client the frame it arrives, as <c>Poll</c> would.
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceClientStateAppliedTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string Scope = "space/state-applied";
        private const float Cell = 2048f;
        private const double Millimetre = 1e-3;
        /// <summary>Where the ship drops out: 51,000 km from the scope's origin, off every float step.</summary>
        private static readonly Double3 DropOut = new Double3(51_257_730.37, -303_872.61, 10_817_536.43);

        private readonly List<Object> _objects = new List<Object>();
        private WorldDefinition _definition;
        private NebulaConfig _config, _wasConfig;
        private bool _wasClient, _wasServer;
        private NebulaClient _client;
        private IDictionary _entities;
        private RuntimeGrid _space;
        private NetworkIdentity _ship;
        private Double3 _shipTruth;
        private int _shifts;

        [SetUp]
        public void SetUp()
        {
            _wasClient = NebulaRuntime.IsClient;
            _wasServer = NebulaRuntime.IsServer;
            _wasConfig = NebulaRuntime.Config;
            NebulaRuntime.IsClient = true;
            NebulaRuntime.IsServer = false;
            _config = ScriptableObject.CreateInstance<NebulaConfig>();
            NebulaRuntime.Config = _config;
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = new Vector3(128f, 400f, 128f);
            NebulaWorld.LoadRuntime(_definition);
            ContainerRegistry.Rebuild();
            _space = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_space, NebulaRoles.Client, false, null);
            var prefab = new GameObject("ship-prefab");
            _objects.Add(prefab);
            prefab.AddComponent<NetworkIdentity>();
            prefab.SetActive(false);
            NetworkPrefabs.Register(new List<GameObject> { prefab });
            var go = new GameObject("client");
            _objects.Add(go);
            _client = go.AddComponent<NebulaClient>();
            typeof(NebulaClient).GetProperty("Config").SetValue(_client, _config);
            typeof(NebulaClient).GetProperty("ConnectionState").SetValue(_client, NebulaClient.State.InGame);
            typeof(NebulaClient).GetProperty("ClientId").SetValue(_client, 42UL);
            typeof(NebulaClient).GetField("_transport", Private).SetValue(_client, new ConformanceMesh.RecordingTransport());
            typeof(NebulaClient).GetField("_gatewayPeer", Private).SetValue(_client, 1);
            _entities = (IDictionary)typeof(NebulaClient).GetField("_entities", Private).GetValue(_client);
            _ship = null;
            _shifts = 0;
        }

        [TearDown]
        public void TearDown()
        {
            typeof(NebulaClient).GetField("_transport", Private).SetValue(_client, null);
            foreach (var e in _entities.Values) if (e is NetworkIdentity id && id != null) Object.DestroyImmediate(id.gameObject);
            foreach (var o in _objects) if (o != null) Object.DestroyImmediate(o);
            _objects.Clear();
            NebulaChunks.ResetForNewSession();
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.RuntimeBoundsInFrame = null;
            ContainerRegistry.Rebuild();
            NetworkPrefabs.Register(new List<GameObject>());
            ScopeFrames.Remove(Scope);
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
            Object.DestroyImmediate(_config);
            NebulaRuntime.Config = _wasConfig;
            NebulaRuntime.IsClient = _wasClient;
            NebulaRuntime.IsServer = _wasServer;
        }

        private static double Distance(Double3 a, Double3 b) =>
            Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

        private Vector3Int CoordOf(Double3 a) => new Vector3Int((int)Math.Floor(a.X / Cell), (int)Math.Floor(a.Y / Cell), (int)Math.Floor(a.Z / Cell));

        /// <summary>The game's origin rule, as a large-world game writes it: keep the scope's origin at the cell its ship is in.</summary>
        private void KeepOrigin()
        {
            if (_ship == null) return;
            var at = CoordOf(ContainerRegistry.ToAbsolutePrecise(Double3.From(_ship.transform.position), _space.InstanceId));
            if (at == _space.Frame.PrimaryCell) return;
            _space.ShiftOrigin(at);
            _shifts++;
        }

        /// <summary>The ship's chunk row and its spawn reach the client together, as they do the frame it drops out.</summary>
        private void ShipArrives()
        {
            var coord = CoordOf(DropOut);
            var info = new InstanceContainerInfo { InstanceId = _space.InstanceId, ScopeKey = Scope, PartId = _space.PartIdOf(coord) };
            var chunk = ContainerRegistry.RegisterRuntime(_space.IdOf(coord), _space.PlacementOf(coord), info);
            Assert.IsNotNull(chunk, "the chunk registers from its row");
            var centre = new Double3((coord.x + 0.5) * Cell, (coord.y + 0.5) * Cell, (coord.z + 0.5) * Cell);
            var local = new Vector3((float)(DropOut.X - centre.X), (float)(DropOut.Y - centre.Y), (float)(DropOut.Z - centre.Z));
            _shipTruth = centre + Double3.From(local);
            typeof(NebulaClient).GetMethod("OnEntitySpawn", Private).Invoke(_client, new object[]
            {
                new EntitySpawnMsg
                {
                    NetId = 7, PrefabId = 0, Epoch = 1, Container = ContainerRef.Runtime(_space.IdOf(coord)), LocalPosition = local,
                    LocalRotation = Quaternion.identity, LocalScale = Vector3.one, Vars = Array.Empty<byte>(), State = Array.Empty<byte>(), ViewSeq = 1,
                },
            });
            _ship = (NetworkIdentity)_entities[7UL];
        }

        private void ClientFrame() => typeof(NebulaClient).GetMethod("Update", Private).Invoke(_client, null);

        /// <summary>
        /// Run frames with the ship arriving on the fifth; the game's rule runs in <see cref="NebulaClient.StateApplied"/> or,
        /// as before the hook, in its own <c>Update</c> ahead of the client's. Returns each drawn frame's error from truth
        /// once the ship is here, and how far from the scene's origin it was drawn.
        /// </summary>
        private (List<double> errors, List<double> drawnAt) Fly(bool inHook)
        {
            if (inHook) _client.StateApplied += KeepOrigin;
            var errors = new List<double>();
            var drawnAt = new List<double>();
            try
            {
                for (int frame = 0; frame < 12; frame++)
                {
                    if (!inHook) KeepOrigin(); // a game's Update ordered before NebulaClient's, as Holoverse's SpaceOrigin (-900)
                    if (frame == 4) ShipArrives();
                    ClientFrame();
                    if (_ship == null) continue;
                    var drawn = _ship.transform.position; // scene-space: what the frame draws
                    errors.Add(Distance(ContainerRegistry.ToAbsolutePrecise(Double3.From(drawn), _space.InstanceId), _shipTruth));
                    drawnAt.Add(drawn.magnitude);
                }
            }
            finally { if (inHook) _client.StateApplied -= KeepOrigin; }
            return (errors, drawnAt);
        }

        [Test]
        public void AGameThatMovesTheOriginInStateAppliedDrawsAFarPlacementWithinAMillimetreFromItsFirstFrame()
        {
            var (errors, drawnAt) = Fly(inHook: true);
            Debug.Log($"[state-applied] in the hook: {errors.Count} frames, first {errors[0] * 1000:0.000} mm drawn {drawnAt[0]:0.0} m from the scene's origin, worst {Max(errors) * 1000:0.000} mm, shifts {_shifts}");
            Assert.AreEqual(1, _shifts, "the origin moved once, the frame the ship arrived");
            for (int i = 0; i < errors.Count; i++)
            {
                Assert.That(errors[i], Is.LessThan(Millimetre), $"frame {i} after the drop-out drawn within a millimetre of where the ship is");
                Assert.That(drawnAt[i], Is.LessThan(2.0 * Cell), $"frame {i} drawn near the scene's origin");
            }
        }

        [Test]
        public void AGameThatMovesTheOriginBeforeTheClientsUpdateDrawsTheFirstFrameAboutTheOldOrigin()
        {
            var (errors, drawnAt) = Fly(inHook: false);
            Debug.Log($"[state-applied] before the client's Update: first frame {errors[0] * 1000:0.000} mm off, drawn {drawnAt[0]:0} m from the scene's origin; second {errors[1] * 1000:0.000} mm, drawn {drawnAt[1]:0.0} m");
            // The fault the hook removes, pinned so the contrast stays visible: the first frame is drawn 5×10^7 m out, in float.
            Assert.That(drawnAt[0], Is.GreaterThan(1e7), "the first frame is drawn about the old origin");
            Assert.That(errors[0], Is.GreaterThan(Millimetre), "where a float is metres apart");
            Assert.That(errors[1], Is.LessThan(Millimetre), "the next frame, after the game's rule ran, is right again");
        }

        private static double Max(List<double> values)
        {
            double m = 0;
            foreach (var v in values) m = Math.Max(m, v);
            return m;
        }
    }
}
