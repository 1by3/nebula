namespace Nebula.Analyzers.Tests;

/// <summary>Stand-ins for the Unity and Nebula types the analyzer resolves by metadata name. Signatures mirror the real ones.</summary>
internal static class Stubs
{
    public const string Unity = @"
namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public static Vector3 operator +(Vector3 a, Vector3 b) => a;
        public static Vector3 operator -(Vector3 a, Vector3 b) => a;
        public static float Distance(Vector3 a, Vector3 b) => 0;
        public static float SqrMagnitude(Vector3 a) => 0;
        public float magnitude => 0;
    }
    public struct Vector3Int { public int x, y, z; }
    public struct RaycastHit { }
    public struct Ray { }
    public static class Mathf { public const float Infinity = float.PositiveInfinity; }
    public struct PhysicsScene
    {
        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance = Mathf.Infinity, int layerMask = -5) => false;
        public bool Raycast(Vector3 origin, Vector3 direction, out RaycastHit hitInfo, float maxDistance = Mathf.Infinity, int layerMask = -5) { hitInfo = default; return false; }
        public bool SphereCast(Vector3 origin, float radius, Vector3 direction, out RaycastHit hitInfo, float maxDistance = Mathf.Infinity, int layerMask = -5) { hitInfo = default; return false; }
        public int OverlapSphere(Vector3 position, float radius, Collider[] results, int layerMask) => 0;
    }
    public static class Physics
    {
        public static bool Raycast(Vector3 origin, Vector3 direction, float maxDistance = Mathf.Infinity) => false;
        public static bool Raycast(Ray ray, out RaycastHit hitInfo, float maxDistance = Mathf.Infinity) { hitInfo = default; return false; }
        public static RaycastHit[] RaycastAll(Ray ray, float maxDistance = Mathf.Infinity) => null;
        public static bool BoxCast(Vector3 center, Vector3 halfExtents, Vector3 direction) => false;
        public static bool CapsuleCast(Vector3 point1, Vector3 point2, float radius, Vector3 direction, float maxDistance = Mathf.Infinity) => false;
        public static bool Linecast(Vector3 start, Vector3 end) => false;
    }
    public class Collider : Component { }
    public class Object
    {
        public static Object Instantiate(Object original) => original;
        public static Object Instantiate(Object original, Transform parent) => original;
        public static Object Instantiate(Object original, Transform parent, bool worldPositionStays) => original;
        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation, Transform parent) => original;
        public static T Instantiate<T>(T original, Transform parent) where T : Object => original;
    }
    public struct Quaternion { }
    public class Component : Object { public Transform transform => null; }
    public class Behaviour : Component { }
    public class MonoBehaviour : Behaviour { }
    public class Transform : Component
    {
        public Vector3 position { get; set; }
        public Transform parent { get; set; }
        public void SetParent(Transform parent) { }
        public void SetParent(Transform parent, bool worldPositionStays) { }
    }
    public class Rigidbody : Component { public Vector3 position { get; set; } }
}";

    public const string Nebula = @"
namespace Nebula
{
    using UnityEngine;
    public struct Scene { }
    public sealed class FrameCluster { }
    public sealed class PhysicsFrame
    {
        public Transform Root { get; }
        public Scene Scene { get; }
        public PhysicsScene PhysicsScene { get; }
        public Vector3 Origin { get; }
        public Vector3 LocalToSimulation(Vector3 local) => local;
        public PhysicsScene PhysicsSceneAt(Vector3 position) => default;
        public FrameCluster ClusterOf(Component c) => null;
        public float ClaimExit(Vector3 origin, Vector3 direction) => 0;
    }
    public struct NearScope : System.IDisposable { public void Dispose() { } }
    public static class PhysicsFrames
    {
        public static NearScope Near(Component c) => default;
        public static NearScope Near(PhysicsFrame f, Vector3 local) => default;
    }
    public class NetworkBehaviour : MonoBehaviour
    {
        public virtual void OnPhysicsSceneChanged() { }
    }
}
namespace Nebula.World
{
    using UnityEngine;
    public sealed class ScopeFrame
    {
        public Vector3Int Cell { get; }
        public Vector3 OriginOffset { get; }
        public Vector3 CellSize { get; }
        public void OriginOffsetPrecise(out double x, out double y, out double z) { x = y = z = 0; }
    }
    public static class ScopeFrames { public static ScopeFrame Of(ulong instanceId) => null; }
}";
}
