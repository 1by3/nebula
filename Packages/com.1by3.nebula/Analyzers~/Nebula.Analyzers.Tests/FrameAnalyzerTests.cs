using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;

namespace Nebula.Analyzers.Tests;

public class FrameAnalyzerTests
{
    private static readonly MetadataReference[] CoreRefs =
    {
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
        MetadataReference.CreateFromFile(typeof(List<>).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Collections.Generic.Dictionary<,>).Assembly.Location),
    };

    /// <summary>Compiles <paramref name="source"/> (its first line is line 1) against the stubs and returns "ID@line" for each diagnostic.</summary>
    private static string[] Run(string source, string assembly = "Game", bool withNebula = true, params string[] enable)
    {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(Stubs.Unity) };
        if (withNebula) trees.Add(CSharpSyntaxTree.ParseText(Stubs.Nebula));
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithSpecificDiagnosticOptions(enable.ToDictionary(id => id, _ => ReportDiagnostic.Info));
        var compilation = CSharpCompilation.Create(assembly, trees, CoreRefs, options);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.That(errors, Is.Empty, string.Join("\n", errors));
        var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new FrameAnalyzer()));
        var result = withAnalyzers.GetAnalyzerDiagnosticsAsync().Result;
        return result.Where(d => d.Location.SourceTree == trees[0])
            .OrderBy(d => d.Location.SourceSpan.Start)
            .Select(d => d.Id + "@" + (d.Location.GetLineSpan().StartLinePosition.Line + 1)).ToArray();
    }

    private const string Head = "using UnityEngine; using Nebula; using System.Collections.Generic;\n";

    // ---- NEB0001 ----

    [Test] public void Stored_instance_field_is_reported() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { PhysicsScene s; }"), Is.EqualTo(new[] { "NEB0001@2" }));

    [Test] public void Stored_static_field_and_auto_property_are_reported() =>
        Assert.That(Run(Head + "class A {\n static PhysicsScene s;\n public PhysicsScene P { get; set; }\n}"), Is.EqualTo(new[] { "NEB0001@3", "NEB0001@4" }));

    [Test] public void Stored_collections_of_scenes_are_reported() =>
        Assert.That(Run(Head + "class A {\n PhysicsScene[] a;\n List<PhysicsScene> l;\n Dictionary<int, PhysicsScene> d;\n}"),
            Is.EqualTo(new[] { "NEB0001@3", "NEB0001@4", "NEB0001@5" }));

    [Test] public void Type_overriding_OnPhysicsSceneChanged_may_store_a_scene() =>
        Assert.That(Run(Head + "class A : NetworkBehaviour { PhysicsScene s; public override void OnPhysicsSceneChanged() { } }"), Is.Empty);

    [Test] public void Locals_parameters_and_computed_properties_are_fine() =>
        Assert.That(Run(Head + "class A {\n void M(PhysicsScene p) { PhysicsScene l = p; }\n PhysicsScene P => default;\n}"), Is.Empty);

    // ---- NEB0002 ----

    [Test] public void SetParent_under_frame_root_is_reported() =>
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f, Transform t) {\n t.SetParent(f.Root);\n t.SetParent(f.Root, false);\n } }"),
            Is.EqualTo(new[] { "NEB0002@3", "NEB0002@4" }));

    [Test] public void Parent_assignment_under_frame_root_is_reported() =>
        Assert.That(Run(Head + "class A { PhysicsFrame Frame; void M(Transform t) {\n t.parent = Frame.Root;\n } }"), Is.EqualTo(new[] { "NEB0002@3" }));

    [Test] public void Instantiate_under_frame_root_is_reported() =>
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f, Transform t) {\n Object.Instantiate(t, f.Root);\n Object.Instantiate(t, new Vector3(), new Quaternion(), f.Root);\n } }"),
            Is.EqualTo(new[] { "NEB0002@3", "NEB0002@4" }));

    [Test] public void Parenting_under_other_transforms_is_fine() =>
        Assert.That(Run(Head + "class A { void M(Transform t, Transform p) {\n t.SetParent(p);\n t.parent = p;\n Object.Instantiate(t, p);\n } }"), Is.Empty);

    [Test] public void Frame_root_through_a_local_is_not_followed_by_NEB0002() =>
        // The local read is still a NEB0004 matter, but the SetParent argument is not a Root read.
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f, Transform t) {\n var r = f.Root;\n t.SetParent(r);\n } }"), Is.EqualTo(new[] { "NEB0004@3" }));

    // ---- NEB0003 ----

    [Test] public void Origin_arithmetic_is_reported() =>
        Assert.That(Run(Head + "class A : NetworkBehaviour { void M(PhysicsFrame f, Vector3 p) {\n var a = p - f.Origin;\n var b = f.Origin + p;\n p += f.Origin;\n p -= f.Origin;\n } }"),
            Is.EqualTo(new[] { "NEB0003@3", "NEB0003@4", "NEB0003@5", "NEB0003@6" }));

    [Test] public void Plain_vector_arithmetic_is_fine() =>
        Assert.That(Run(Head + "class A : NetworkBehaviour { void M(Vector3 a, Vector3 b) {\n var c = a - b;\n c += a;\n } }"), Is.Empty);

    [Test] public void Origin_passed_on_is_not_arithmetic() =>
        Assert.That(Run(Head + "class A : NetworkBehaviour { void M(PhysicsFrame f) {\n var o = f.Origin;\n } }"), Is.Empty);

    // ---- NEB0004 ----

    [Test] public void Frame_member_read_in_a_plain_class_is_reported() =>
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f) {\n var a = f.Root;\n var b = f.Scene;\n var c = f.PhysicsScene;\n var d = f.Origin;\n } }"),
            Is.EqualTo(new[] { "NEB0004@3", "NEB0004@4", "NEB0004@5", "NEB0004@6" }));

    [Test] public void Frame_member_read_in_a_MonoBehaviour_is_reported() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { PhysicsFrame f; void Update() {\n var a = f.PhysicsScene;\n } }"), Is.EqualTo(new[] { "NEB0004@3" }));

    [Test] public void Frame_member_read_in_a_NetworkBehaviour_is_fine() =>
        Assert.That(Run(Head + "class A : NetworkBehaviour { PhysicsFrame f; void M() {\n var a = f.PhysicsScene;\n var b = f.Root;\n } }"), Is.Empty);

    [Test] public void Frame_member_read_inside_using_Near_is_fine() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { void M(PhysicsFrame f, Component e) {\n using (PhysicsFrames.Near(e)) {\n  var a = f.PhysicsScene;\n }\n } }"), Is.Empty);

    [Test] public void Frame_member_read_after_using_declaration_Near_is_fine() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { void M(PhysicsFrame f, Component e) {\n using var _ = PhysicsFrames.Near(e);\n var a = f.PhysicsScene;\n } }"), Is.Empty);

    [Test] public void Frame_member_read_before_the_using_declaration_is_reported() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { void M(PhysicsFrame f, Component e) {\n var a = f.PhysicsScene;\n using var _ = PhysicsFrames.Near(e);\n } }"), Is.EqualTo(new[] { "NEB0004@3" }));

    [Test] public void Frame_member_read_after_a_closed_using_block_is_reported() =>
        Assert.That(Run(Head + "class A : MonoBehaviour { void M(PhysicsFrame f, Component e) {\n using (PhysicsFrames.Near(e)) { }\n var a = f.PhysicsScene;\n } }"), Is.EqualTo(new[] { "NEB0004@4" }));

    [Test] public void NEB0004_is_not_doubled_with_NEB0002_or_NEB0003() =>
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f, Transform t, Vector3 p) {\n t.SetParent(f.Root);\n t.parent = f.Root;\n Object.Instantiate(t, f.Root);\n var a = p - f.Origin;\n p += f.Origin;\n } }"),
            Is.EqualTo(new[] { "NEB0002@3", "NEB0002@4", "NEB0002@5", "NEB0003@6", "NEB0003@7" }));

    // ---- NEB0005 ----

    [Test] public void NEB0005_is_silent_by_default() =>
        Assert.That(Run(Head + "class A { void M(Transform a, Transform b) {\n var d = a.position - b.position;\n } }"), Is.Empty);

    [Test] public void NEB0005_reports_subtraction_and_Distance_when_enabled() =>
        Assert.That(Run(Head + "class A { void M(Transform a, Rigidbody b) {\n var d = a.position - b.position;\n var e = Vector3.Distance(a.position, b.position);\n var f = Vector3.SqrMagnitude(a.position - b.position);\n } }", "Game", true, "NEB0005"),
            Is.EqualTo(new[] { "NEB0005@3", "NEB0005@4", "NEB0005@5" }));

    [Test] public void NEB0005_ignores_the_same_object_and_other_arithmetic() =>
        Assert.That(Run(Head + "class A { void M(Transform a, Transform b, Vector3 v) {\n var d = a.position - a.position;\n var e = a.position - v;\n var f = a.position + b.position;\n var g = Vector3.Distance(a.position, a.position);\n } }", "Game", true, "NEB0005"), Is.Empty);

    // ---- NEB0006 ----

    [Test] public void Casts_with_no_max_distance_are_reported() =>
        Assert.That(Run(Head + "class A { void M(PhysicsScene s, Vector3 o, Vector3 d, Ray r) {\n s.Raycast(o, d);\n s.Raycast(o, d, out var h);\n Physics.Raycast(o, d);\n Physics.RaycastAll(r);\n Physics.BoxCast(o, o, d);\n } }"),
            Is.EqualTo(new[] { "NEB0006@3", "NEB0006@4", "NEB0006@5", "NEB0006@6", "NEB0006@7" }));

    [Test] public void Casts_bounded_by_infinity_are_reported() =>
        Assert.That(Run(Head + "class A { void M(PhysicsScene s, Vector3 o, Vector3 d) {\n s.Raycast(o, d, Mathf.Infinity);\n s.SphereCast(o, 1f, d, out var h, float.PositiveInfinity);\n Physics.CapsuleCast(o, o, 1f, d, float.MaxValue);\n Physics.Raycast(o, d, maxDistance: Mathf.Infinity);\n } }"),
            Is.EqualTo(new[] { "NEB0006@3", "NEB0006@4", "NEB0006@5", "NEB0006@6" }));

    [Test] public void Bounded_and_clamped_casts_and_other_queries_are_fine() =>
        Assert.That(Run(Head + "class A { void M(PhysicsFrame f, PhysicsScene s, Vector3 o, Vector3 d, float reach, Collider[] buffer) {\n s.Raycast(o, d, 100f);\n s.Raycast(o, d, out var h, reach);\n s.Raycast(o, d, f.ClaimExit(o, d));\n Physics.CapsuleCast(o, o, 1f, d, 5f);\n s.OverlapSphere(o, 2f, buffer, -1);\n Physics.Linecast(o, d);\n } }"),
            Is.Empty);

    [Test] public void NEB0006_is_not_reported_in_a_Nebula_assembly() =>
        Assert.That(Run(Head + "class A { void M(PhysicsScene s, Vector3 o, Vector3 d) { s.Raycast(o, d); } }", "Nebula.Runtime"), Is.Empty);

    // ---- NEB0007 ----

    private const string ScopeHead = "using UnityEngine; using Nebula; using Nebula.World;\n";

    [Test] public void Scope_origin_reads_in_a_plain_class_are_reported() =>
        Assert.That(Run(ScopeHead + "class A { void M(ulong id) {\n var f = ScopeFrames.Of(id);\n var a = f.Cell;\n var b = f.OriginOffset;\n f.OriginOffsetPrecise(out var x, out var y, out var z);\n var s = f.CellSize;\n } }"),
            Is.EqualTo(new[] { "NEB0007@4", "NEB0007@5", "NEB0007@6" }));

    [Test] public void Scope_origin_read_in_a_MonoBehaviour_is_reported() =>
        Assert.That(Run(ScopeHead + "class A : MonoBehaviour { ScopeFrame f; void Update() {\n var a = f.OriginOffset;\n } }"), Is.EqualTo(new[] { "NEB0007@3" }));

    [Test] public void Scope_origin_read_in_a_NetworkBehaviour_is_fine() =>
        Assert.That(Run(ScopeHead + "class A : NetworkBehaviour { ScopeFrame f; void M() {\n var a = f.Cell;\n f.OriginOffsetPrecise(out var x, out var y, out var z);\n } }"), Is.Empty);

    [Test] public void Scope_origin_read_inside_Near_is_fine() =>
        Assert.That(Run(ScopeHead + "class A : MonoBehaviour { void M(ScopeFrame f, Component e) {\n using (PhysicsFrames.Near(e)) {\n  var a = f.Cell;\n }\n using var _ = PhysicsFrames.Near(e);\n var b = f.OriginOffset;\n } }"), Is.Empty);

    [Test] public void Scope_origin_read_after_a_closed_Near_is_reported() =>
        Assert.That(Run(ScopeHead + "class A : MonoBehaviour { void M(ScopeFrame f, Component e) {\n using (PhysicsFrames.Near(e)) { }\n f.OriginOffsetPrecise(out var x, out var y, out var z);\n } }"), Is.EqualTo(new[] { "NEB0007@4" }));

    [Test] public void NEB0007_is_not_reported_in_a_Nebula_assembly() =>
        Assert.That(Run(ScopeHead + "class A { void M(ScopeFrame f) { var a = f.Cell; } }", "Nebula.World"), Is.Empty);

    // ---- switches ----

    private const string Bad = "class A { PhysicsScene s; void M(PhysicsFrame f, Transform t, Vector3 p) { t.SetParent(f.Root); var a = p - f.Origin; var b = f.Scene; } }";

    [Test] public void Bad_code_reports_in_a_game_assembly() =>
        Assert.That(Run(Head + Bad), Is.Not.Empty);

    [Test] public void Nothing_is_reported_in_a_Nebula_assembly() =>
        Assert.That(Run(Head + Bad, "Nebula.Runtime", true, "NEB0005"), Is.Empty);

    [Test] public void Nothing_is_reported_without_PhysicsFrame() =>
        Assert.That(Run("using UnityEngine; class A { PhysicsScene s; void M(Transform a, Transform b) { var d = a.position - b.position; } }", "Game", false, "NEB0005"), Is.Empty);
}
