using System;
using UnityEngine;

namespace Nebula
{
    // The game-facing helpers of frame clusters (docs/frame-clusters.md M3): name the cluster code outside an entity's
    // callback works near (Near), and measure between two things wherever they are (Offset, Distance).
    public static partial class PhysicsFrames
    {
        /// <summary>
        /// Work near <paramref name="thing"/> from code that runs outside its callbacks (a manager on
        /// <see cref="NebulaWorker"/>'s tick, a spawner): until the returned scope is disposed, every frame-wide member
        /// (<see cref="PhysicsFrame.Root"/>, <see cref="PhysicsFrame.Scene"/>, <see cref="PhysicsFrame.PhysicsScene"/>,
        /// <see cref="PhysicsFrame.Origin"/>) and every conversion answers for the cluster <paramref name="thing"/> is
        /// simulated in, exactly as inside that entity's own callback (<c>docs/frame-clusters.md</c> D7). Use it in a
        /// <c>using</c> statement or declaration; scopes nest, and disposing one puts back the cluster that was current
        /// before it. Allocates nothing.
        /// <para>
        /// For something in no physics frame, or on a client (which keeps one cluster per frame), the scope does nothing.
        /// </para>
        /// </summary>
        /// <param name="thing">An entity, or any component on something in a frame (a member, a child of one, an object put in with <see cref="PhysicsFrame.Attach(Transform, Double3)"/>).</param>
        public static NearScope Near(Component thing)
        {
            if (RendersFrames || thing == null) return default;
            var cluster = ClusterNamedBy(thing);
            var scopeCluster = ScopeClusters.ClusterOf(thing);
            if (cluster == null && scopeCluster == null) return default;
            var scope = Enter(cluster ?? Current);
            if (scopeCluster != null) ScopeClusters.Current = scopeCluster;
            return scope;
        }

        /// <summary>
        /// Work near the frame-local point <paramref name="frameLocal"/> of <paramref name="frame"/> (see
        /// <see cref="Near(Component)"/>): the current cluster becomes the one that owns that point, by the rule
        /// <see cref="PhysicsFrame.LocalToSimulation(Double3)"/> follows outside a callback. On a worker, for a point near
        /// no cluster a place is reserved (an empty cluster, released after a few passes if nothing comes), so whatever is
        /// put there inside the scope stands at the point. Does nothing on a client or for a null frame.
        /// </summary>
        /// <param name="frame">The physics frame.</param>
        /// <param name="frameLocal">A point in the frame's own coordinates.</param>
        public static NearScope Near(PhysicsFrame frame, Double3 frameLocal)
        {
            if (RendersFrames || frame == null) return default;
            var cluster = OwningCluster(frame, frameLocal);
            return cluster != null ? Enter(cluster) : default;
        }

        /// <summary>
        /// The vector from <paramref name="from"/> to <paramref name="to"/>, taken in double between their frame positions
        /// and returned in <paramref name="from"/>'s simulation space: <c>from.transform.position + Offset(from, to)</c> is
        /// where <paramref name="to"/> is from <paramref name="from"/>'s point of view, and the vector's direction and
        /// length are right at any separation, whichever clusters the two are in (<c>docs/frame-clusters.md</c> D8). The
        /// two may be in different frames of one scope (a crew member in a ship on a planet and something on the ground):
        /// each frame's pose is its carrier's as this process has it. Use it wherever game code would subtract two
        /// <c>transform.position</c>s. Allocates nothing.
        /// </summary>
        /// <param name="from">What the vector starts at: an entity or any component on something.</param>
        /// <param name="to">What it ends at.</param>
        public static Vector3 Offset(Component from, Component to)
        {
            if (from == null || to == null) return Vector3.zero;
            return InSimulationSpace(from, OffsetLocal(from, to, out var fromSpace), fromSpace);
        }

        /// <summary>
        /// <see cref="Offset(Component, Component)"/> to a point of a frame given in the frame's own coordinates (a
        /// waypoint, a spawn point, a <see cref="PhysicsFrame.LocalOf(Transform)"/> remembered earlier).
        /// </summary>
        /// <param name="from">What the vector starts at.</param>
        /// <param name="frame">The frame the point is given in.</param>
        /// <param name="frameLocal">The point, in <paramref name="frame"/>'s own coordinates.</param>
        public static Vector3 Offset(Component from, PhysicsFrame frame, Double3 frameLocal)
        {
            if (from == null) return Vector3.zero;
            var toSpace = frame != null ? frame.Owner : null;
            return InSimulationSpace(from, OffsetLocal(from, toSpace, frameLocal, out var fromSpace), fromSpace);
        }

        /// <summary>
        /// The distance between <paramref name="a"/> and <paramref name="b"/>, in metres, taken in double between their
        /// frame positions (see <see cref="Offset(Component, Component)"/>): right at any separation and across clusters
        /// and frames. Allocates nothing.
        /// </summary>
        /// <param name="a">One thing: an entity or any component on something.</param>
        /// <param name="b">The other.</param>
        public static double Distance(Component a, Component b)
        {
            if (a == null || b == null) return 0.0;
            return Length(OffsetLocal(a, b, out _));
        }

        /// <summary><see cref="Distance(Component, Component)"/> to a point of a frame given in the frame's own coordinates.</summary>
        /// <param name="a">The thing measured from.</param>
        /// <param name="frame">The frame the point is given in.</param>
        /// <param name="frameLocal">The point, in <paramref name="frame"/>'s own coordinates.</param>
        public static double Distance(Component a, PhysicsFrame frame, Double3 frameLocal)
        {
            if (a == null) return 0.0;
            return Length(OffsetLocal(a, frame != null ? frame.Owner : null, frameLocal, out _));
        }

        // ---- internals

        /// <summary>The vector from <paramref name="from"/> to a point of <paramref name="toSpace"/>, in <paramref name="from"/>'s space's own coordinates.</summary>
        private static Double3 OffsetLocal(Component from, Container toSpace, Double3 target, out Container fromSpace)
        {
            fromSpace = SpaceOf(from);
            PoseInSpace(from.transform, fromSpace, out var start, out _, out _);
            return ConvertLocal(target, toSpace, fromSpace) - start;
        }

        /// <summary>
        /// <see cref="OffsetLocal(Component, Container, Double3, out Container)"/> to a thing: where both stand directly in
        /// their scope's space, each position is taken about the scope's primary cluster first, so two things in two scope
        /// clusters measure their true offset (<c>docs/frame-clusters.md</c> D26).
        /// </summary>
        private static Double3 OffsetLocal(Component from, Component to, out Container fromSpace)
        {
            var toSpace = SpaceOf(to);
            PoseInSpace(to.transform, toSpace, out var target, out _, out _);
            fromSpace = SpaceOf(from);
            if (fromSpace == null)
            {
                // From scope space: the target up into scope space (about its own cluster's origin), then both about the
                // scope's primary cluster's.
                if (toSpace != null) target = ConvertLocal(target, toSpace, null);
                PoseInSpace(from.transform, null, out var start, out _, out _);
                return target + ScopeClusters.ToPrimary(to.transform) - (start + ScopeClusters.ToPrimary(from.transform));
            }
            return OffsetLocal(from, toSpace, target, out fromSpace);
        }

        /// <summary>A vector in <paramref name="space"/>'s own coordinates as one in the simulation (or drawn) space <paramref name="from"/> stands in.</summary>
        private static Vector3 InSimulationSpace(Component from, Double3 local, Container space)
        {
            var frame = space != null ? space.Frame : null;
            if (frame == null) return local.ToVector3();
            var cluster = frame.ClusterUnder(from.transform) ?? frame.Cluster;
            var root = cluster.Root;
            if (root == null) return local.ToVector3();
            var scale = root.lossyScale;
            if (scale != Vector3.one) local = new Double3(local.X * scale.x, local.Y * scale.y, local.Z * scale.z);
            return root.rotation == Quaternion.identity ? local.ToVector3() : Rotate(root.rotation, local).ToVector3();
        }

        private static double Length(Double3 v) => Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

        /// <summary>
        /// The space (a framed container, or null for the scope's own) <paramref name="c"/> stands in: its entity's, else
        /// its container's, else the frame whose cluster root it hangs under.
        /// </summary>
        internal static Container SpaceOf(Component c)
        {
            var id = c as NetworkIdentity;
            if (id == null) id = c.GetComponentInParent<NetworkIdentity>();
            if (id != null && id.Container != null) return id.Space;
            var box = c as Container;
            if (box == null) box = c.GetComponentInParent<Container>();
            if (box != null) return box.Space;
            var t = c.transform;
            for (int i = 0; i < Frames.Count; i++)
                if (Frames[i].Owner != null && Frames[i].ClusterUnder(t) != null) return Frames[i].Owner;
            return null;
        }

        /// <summary>The cluster <paramref name="thing"/> is simulated in, in the frame it stands in, or null in no frame.</summary>
        internal static FrameCluster ClusterNamedBy(Component thing)
        {
            var space = SpaceOf(thing);
            var frame = space != null ? space.Frame : null;
            if (frame == null) return null;
            var clusters = frame.Clusters;
            if (clusters.Count == 1) return clusters[0];
            return frame.ClusterOf(thing) ?? frame.Primary;
        }

        /// <summary>The cluster that owns a frame-local point with no current cluster: <see cref="PhysicsFrame.LocalToSimulation(Double3)"/>'s rule.</summary>
        private static FrameCluster OwningCluster(PhysicsFrame frame, Double3 local)
        {
            var clusters = frame.Clusters;
            bool claims = ClaimsFor(frame) && InSimulationPose(frame.Owner);
            if (!claims) return clusters.Count == 1 ? clusters[0] : frame.ClusterAt(local) ?? frame.Primary;
            return ClusterForPlace(frame, local);
        }
    }
}
