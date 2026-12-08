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
    public struct PhysicsScene { }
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
}";
}
