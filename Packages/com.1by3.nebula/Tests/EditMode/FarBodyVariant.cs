using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Nebula.Tests
{
    /// <summary>
    /// The far-body variant of a fixture (NEB-506, <c>docs/frame-clusters.md</c> §5): before anything else is put in it,
    /// every physics frame a worker makes gets an unrelated dynamic body 100 km from its origin. Where the frame can have
    /// clusters, the body and the fixture's own content are simulated in different physics scenes, and every per-frame
    /// reader Nebula has (portals, the hosted grid, frame bodies, worker interest) must still answer for the content's.
    /// </summary>
    internal sealed class FarBodyVariant : IDisposable
    {
        /// <summary>Where the body stands, in the frame's own coordinates.</summary>
        public static readonly Double3 At = new Double3(100_000.0, 0.0, 0.0);

        private readonly List<(PhysicsFrame frame, Rigidbody body)> _placed = new List<(PhysicsFrame, Rigidbody)>();

        /// <summary>Start watching for frames (a no-op unless <paramref name="on"/>).</summary>
        public FarBodyVariant(bool on)
        {
            if (on) PhysicsFrames.Created += OnCreated;
            Enabled = on;
        }

        /// <summary>Whether this is the far-body variant.</summary>
        public bool Enabled { get; }

        private void OnCreated(PhysicsFrame frame)
        {
            if (PhysicsFrames.RendersFrames || frame.Root == null) return;
            var go = new GameObject("far body (NEB-506 variant)");
            go.AddComponent<BoxCollider>();
            var body = go.AddComponent<Rigidbody>();
            body.useGravity = false;
            frame.Attach(go.transform, At);
            body.linearVelocity = new Vector3(0f, 0f, 3f);
            _placed.Add((frame, body));
        }

        /// <summary>Stop watching; say where the bodies ended up; destroy what is left of them.</summary>
        public void Dispose()
        {
            if (!Enabled) return;
            PhysicsFrames.Created -= OnCreated;
            foreach (var (frame, body) in _placed)
            {
                if (body == null) continue;
                var own = frame.ClusterOf(body);
                TestContext.WriteLine($"far body in {frame}: {frame.Clusters.Count} clusters, its own {(own != null ? frame.IndexOfCluster(own) : -1)}");
                UnityEngine.Object.DestroyImmediate(body.gameObject);
            }
            _placed.Clear();
        }
    }
}
