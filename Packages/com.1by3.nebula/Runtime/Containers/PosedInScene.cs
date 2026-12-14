using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// Marks a top-level object that the game poses in the scene itself, through Nebula's own conversions
    /// (<see cref="ContainerRegistry.ToFrame(Double3, ulong)"/>, <see cref="ContainerRegistry.ToAbsolutePrecise(Vector3, ulong)"/>,
    /// <see cref="ClientScene.ScopeToScene(Double3)"/> and the others, which answer in the scene a client lays out about its
    /// held frame), every frame or at the moment it plays: far ground placed each <c>LateUpdate</c>, pooled effects emitted at
    /// points read off entities' transforms, telegraphs drawn from entities' scene positions.
    /// <para>
    /// It does nothing to the object. Nebula neither writes its transform nor warns that nothing poses it with the scope
    /// (<see cref="ClientScene"/>, <c>docs/frame-clusters.md</c> D31). This is unlike <see cref="ScopeAnchored"/>, which
    /// takes the transform as a pose in the scope's own space and writes it each frame, about the held frame: use that one for
    /// what is authored in the scope's space (a sun, a sky, a far planet placed in scope coordinates) and this one for what the
    /// game already places in the scene. <see cref="ClientScene.MarkPosedInScene"/> marks an object the same way without a
    /// component.
    /// </para>
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("Nebula/Posed In Scene")]
    public sealed class PosedInScene : MonoBehaviour
    {
    }
}
