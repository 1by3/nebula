using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// Marks a top-level object that lives in its scope's own space rather than in any physics frame (a sun light, a sky
    /// dome, a star field, a far planet's impostor), so that a client posing its scene about a held frame
    /// (<see cref="ClientScene"/>, <c>docs/frame-clusters.md</c> D31) poses it with the scope: once a frame, at its
    /// scope-space pose seen from the held frame. A planet turning under the player then turns the sun across the sky.
    /// <para>
    /// When it is enabled, the object's transform is taken as its pose in the scope's own space (as it was authored, or
    /// placed by the game in scope coordinates). From then on, move it with <see cref="SetScopePose"/>; a write to its
    /// transform is taken as a pose in the scene as it stands, and kept in the scope's space from there. Disabled, it goes
    /// back to its scope-space pose and is no longer posed. On a worker, and while the client folds, its transform is its
    /// scope-space pose.
    /// </para>
    /// <para>
    /// Read <see cref="ScopePosition"/> and <see cref="ScopeRotation"/> for its pose in the scope's own space (a sun's
    /// direction against the stars); its transform is where it is drawn in the scene.
    /// </para>
    /// </summary>
    [DisallowMultipleComponent]
    [ExecuteAlways]
    [AddComponentMenu("Nebula/Scope Anchored")]
    public sealed class ScopeAnchored : MonoBehaviour
    {
        private void OnEnable() => ClientScene.Anchor(this);

        private void OnDisable() => ClientScene.Unanchor(this);

        /// <summary>Its position in the scope's own space, in double.</summary>
        public Double3 ScopePosition
        {
            get { ClientScene.AnchoredPose(this, out var p, out _); return p; }
        }

        /// <summary>Its rotation in the scope's own space.</summary>
        public Quaternion ScopeRotation
        {
            get { ClientScene.AnchoredPose(this, out _, out var r); return r; }
        }

        /// <summary>Put it at a pose in the scope's own space; it is drawn there, seen from the held frame, at once.</summary>
        /// <param name="position">The position in the scope's own space.</param>
        /// <param name="rotation">The rotation in the scope's own space.</param>
        public void SetScopePose(Double3 position, Quaternion rotation) => ClientScene.SetAnchoredPose(this, position, rotation);
    }
}
