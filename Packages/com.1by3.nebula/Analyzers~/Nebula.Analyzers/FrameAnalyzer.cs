using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Nebula.Analyzers
{
    /// <summary>
    /// Warns game code about the patterns that break when a physics frame, or a scope's space, is simulated as several
    /// clusters (docs/frame-clusters.md, D9, D26). Does nothing in a Nebula assembly or when neither Nebula.PhysicsFrame nor
    /// Nebula.World.ScopeFrame is referenced.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class FrameAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "Nebula.Frames";
        private const string HelpLink = "https://nebula.1by3.co/docs/guides/physics-frames";

        private static DiagnosticDescriptor Make(string id, string title, string message, DiagnosticSeverity severity, bool enabled) =>
            new DiagnosticDescriptor(id, title, message, Category, severity, enabled, helpLinkUri: HelpLink);

        public static readonly DiagnosticDescriptor StoredPhysicsScene = Make("NEB0001", "Stored PhysicsScene",
            "A stored PhysicsScene goes stale when Nebula moves the object to another cluster of a frame whose clusters have scenes of their own. Read NetworkIdentity.PhysicsScene or PhysicsFrame.PhysicsSceneAt(position) when you need it, or refresh this in OnPhysicsSceneChanged. A frame whose clusters share one scene (ClusterScenes.Shared) never changes it.",
            DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor ParentedUnderFrameRoot = Make("NEB0002", "Content parented under a frame root",
            "Parenting under a frame's Root is only right for a small frame. Use PhysicsFrame.Attach(transform, frameLocal) or Container.ContentRootAt.",
            DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor FrameOriginArithmetic = Make("NEB0003", "Arithmetic with a frame's Origin",
            "A frame has one origin per cluster, so arithmetic with Origin is wrong for most of the frame. Use frame.LocalToSimulation(frameLocal) or frame.SimulationToLocalPrecise(position).",
            DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor FrameMemberOutsideCallback = Make("NEB0004", "Frame-wide member read outside an entity's callback",
            "Outside an entity's callback this answers for the frame's primary cluster. Use PhysicsSceneAt(position) or ClusterOf(component), or wrap the code in PhysicsFrames.Near(...).",
            DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor PositionsOfTwoObjects = Make("NEB0005", "Positions of two objects compared",
            "Positions of two objects compare correctly only within one cluster. For a direction or an exact distance to something that may be far, use PhysicsFrames.Offset or PhysicsFrames.Distance.",
            DiagnosticSeverity.Info, false);

        public static readonly DiagnosticDescriptor UnboundedCast = Make("NEB0006", "Unbounded physics cast",
            "This cast has no maximum distance, so in a frame whose clusters share one physics scene it can reach another cluster's colliders. Bound it by the query's own length, or clamp it with PhysicsFrame.ClaimExit(origin, direction).",
            DiagnosticSeverity.Warning, true);

        public static readonly DiagnosticDescriptor ScopeOriginOutsideCallback = new DiagnosticDescriptor("NEB0007", "Scope frame origin read outside an entity's callback",
            "On a worker that simulates this scope's space in clusters, ScopeFrame.{0} outside an entity's callback answers for the scope's primary cluster, which may not be where this code works. Convert by position with ContainerRegistry.ToFrame(absolute, instanceId) and ContainerRegistry.ToAbsolutePrecise(position, instanceId), or wrap the code in PhysicsFrames.Near(entity).",
            Category, DiagnosticSeverity.Warning, true, helpLinkUri: "https://nebula.1by3.co/docs/guides/scopes");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            ImmutableArray.Create(StoredPhysicsScene, ParentedUnderFrameRoot, FrameOriginArithmetic, FrameMemberOutsideCallback, PositionsOfTwoObjects, UnboundedCast, ScopeOriginOutsideCallback);

        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.RegisterCompilationStartAction(Start);
        }

        private sealed class Known
        {
            public INamedTypeSymbol PhysicsFrame, PhysicsFrames, NetworkBehaviour, PhysicsScene, Physics, Transform, Rigidbody, UnityObject, Vector3;
            public INamedTypeSymbol List, Dictionary, ScopeFrame;
            public IPropertySymbol FrameRoot, FrameOrigin, TransformParent, TransformPosition, RigidbodyPosition;
            public ImmutableHashSet<IPropertySymbol> FrameMembers, ScopeOrigins;
        }

        private static void Start(CompilationStartAnalysisContext start)
        {
            var compilation = start.Compilation;
            var name = compilation.AssemblyName ?? "";
            if (name.StartsWith("Nebula", System.StringComparison.Ordinal)) return;

            var k = new Known
            {
                PhysicsFrame = compilation.GetTypeByMetadataName("Nebula.PhysicsFrame"),
                PhysicsFrames = compilation.GetTypeByMetadataName("Nebula.PhysicsFrames"),
                NetworkBehaviour = compilation.GetTypeByMetadataName("Nebula.NetworkBehaviour"),
                PhysicsScene = compilation.GetTypeByMetadataName("UnityEngine.PhysicsScene"),
                Physics = compilation.GetTypeByMetadataName("UnityEngine.Physics"),
                Transform = compilation.GetTypeByMetadataName("UnityEngine.Transform"),
                Rigidbody = compilation.GetTypeByMetadataName("UnityEngine.Rigidbody"),
                UnityObject = compilation.GetTypeByMetadataName("UnityEngine.Object"),
                Vector3 = compilation.GetTypeByMetadataName("UnityEngine.Vector3"),
                List = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1"),
                Dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2"),
                ScopeFrame = compilation.GetTypeByMetadataName("Nebula.World.ScopeFrame"),
            };
            if (k.PhysicsFrame == null && k.ScopeFrame == null) return;

            k.FrameRoot = Prop(k.PhysicsFrame, "Root");
            k.FrameOrigin = Prop(k.PhysicsFrame, "Origin");
            k.TransformParent = Prop(k.Transform, "parent");
            k.TransformPosition = Prop(k.Transform, "position");
            k.RigidbodyPosition = Prop(k.Rigidbody, "position");
            var members = ImmutableHashSet.CreateBuilder<IPropertySymbol>(SymbolEqualityComparer.Default);
            foreach (var n in new[] { "Root", "Scene", "PhysicsScene", "Origin" })
            {
                var p = Prop(k.PhysicsFrame, n);
                if (p != null) members.Add(p);
            }
            k.FrameMembers = members.ToImmutable();
            var origins = ImmutableHashSet.CreateBuilder<IPropertySymbol>(SymbolEqualityComparer.Default);
            foreach (var n in new[] { "Cell", "OriginOffset" })
            {
                var p = Prop(k.ScopeFrame, n);
                if (p != null) origins.Add(p);
            }
            k.ScopeOrigins = origins.ToImmutable();

            if (k.PhysicsScene != null)
                start.RegisterSymbolAction(c => CheckStored(c, k), SymbolKind.Field, SymbolKind.Property);
            start.RegisterOperationAction(c => CheckInvocation(c, k), OperationKind.Invocation);
            start.RegisterOperationAction(c => CheckAssignment(c, k), OperationKind.SimpleAssignment);
            start.RegisterOperationAction(c => CheckBinary(c, k), OperationKind.Binary);
            start.RegisterOperationAction(c => CheckCompound(c, k), OperationKind.CompoundAssignment);
            start.RegisterOperationAction(c => CheckMemberRead(c, k), OperationKind.PropertyReference);
        }

        private static IPropertySymbol Prop(INamedTypeSymbol type, string name) =>
            type?.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();

        // ---- NEB0001 ----

        private static void CheckStored(SymbolAnalysisContext c, Known k)
        {
            ITypeSymbol type;
            if (c.Symbol is IFieldSymbol f)
            {
                if (f.IsImplicitlyDeclared) return; // an auto-property's backing field: the property is what we report
                type = f.Type;
            }
            else if (c.Symbol is IPropertySymbol p)
            {
                if (!IsAutoProperty(p)) return;
                type = p.Type;
            }
            else return;

            if (!HoldsPhysicsScene(type, k)) return;
            if (c.Symbol.ContainingType.GetMembers("OnPhysicsSceneChanged").OfType<IMethodSymbol>().Any(m => m.IsOverride)) return;
            var location = c.Symbol.Locations.FirstOrDefault();
            if (location == null || !location.IsInSource) return;
            c.ReportDiagnostic(Diagnostic.Create(StoredPhysicsScene, location));
        }

        private static bool IsAutoProperty(IPropertySymbol p)
        {
            foreach (var r in p.DeclaringSyntaxReferences)
            {
                if (r.GetSyntax() is PropertyDeclarationSyntax d)
                {
                    if (d.ExpressionBody != null) return false;
                    if (d.AccessorList == null) return false;
                    return d.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null);
                }
            }
            return false;
        }

        private static bool HoldsPhysicsScene(ITypeSymbol type, Known k)
        {
            if (SymbolEqualityComparer.Default.Equals(type, k.PhysicsScene)) return true;
            if (type is IArrayTypeSymbol arr) return SymbolEqualityComparer.Default.Equals(arr.ElementType, k.PhysicsScene);
            if (type is INamedTypeSymbol n && n.IsGenericType)
            {
                var def = n.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(def, k.List) || SymbolEqualityComparer.Default.Equals(def, k.Dictionary))
                    return SymbolEqualityComparer.Default.Equals(n.TypeArguments[n.TypeArguments.Length - 1], k.PhysicsScene);
            }
            return false;
        }

        // ---- shared helpers ----

        private static IOperation Strip(IOperation op)
        {
            while (op is IConversionOperation conv) op = conv.Operand;
            while (op is IParenthesizedOperation par) op = par.Operand;
            return op;
        }

        private static bool IsRead(IOperation op, IPropertySymbol property) =>
            property != null && Strip(op) is IPropertyReferenceOperation r &&
            SymbolEqualityComparer.Default.Equals(r.Property.OriginalDefinition, property);

        private static bool IsFrameRoot(IOperation op, Known k) => IsRead(op, k.FrameRoot);
        private static bool IsFrameOrigin(IOperation op, Known k) => IsRead(op, k.FrameOrigin);

        private static bool IsParentTarget(IInvocationOperation inv, Known k) =>
            inv.TargetMethod.Name == "SetParent" && k.Transform != null &&
            SymbolEqualityComparer.Default.Equals(inv.TargetMethod.ContainingType, k.Transform);

        private static bool IsInstantiate(IInvocationOperation inv, Known k) =>
            inv.TargetMethod.Name == "Instantiate" && k.UnityObject != null &&
            SymbolEqualityComparer.Default.Equals(inv.TargetMethod.ContainingType, k.UnityObject);

        // ---- NEB0002 ----

        private static void CheckInvocation(OperationAnalysisContext c, Known k)
        {
            var inv = (IInvocationOperation)c.Operation;
            if (k.ScopeFrame != null && inv.TargetMethod.Name == "OriginOffsetPrecise" && SymbolEqualityComparer.Default.Equals(inv.TargetMethod.ContainingType, k.ScopeFrame))
            {
                if (!InACallbackOrNear(c, inv.Syntax, inv.SemanticModel, k))
                    c.ReportDiagnostic(Diagnostic.Create(ScopeOriginOutsideCallback, inv.Syntax.GetLocation(), "OriginOffsetPrecise"));
                return;
            }
            if (IsCast(inv, k))
            {
                CheckCast(c, inv);
                return;
            }
            if (IsParentTarget(inv, k) || IsInstantiate(inv, k))
            {
                bool first = true;
                foreach (var a in inv.Arguments)
                {
                    // Instantiate's first argument is the original, never the parent.
                    if (!(first && IsInstantiate(inv, k)) && IsFrameRoot(a.Value, k))
                        c.ReportDiagnostic(Diagnostic.Create(ParentedUnderFrameRoot, Strip(a.Value).Syntax.GetLocation()));
                    first = false;
                }
            }
            else if (k.Vector3 != null && inv.TargetMethod.Name == "Distance" && SymbolEqualityComparer.Default.Equals(inv.TargetMethod.ContainingType, k.Vector3)
                     && inv.Arguments.Length == 2)
            {
                var a = inv.Arguments[0].Value;
                var b = inv.Arguments[1].Value;
                if (TwoPositions(a, b, k)) c.ReportDiagnostic(Diagnostic.Create(PositionsOfTwoObjects, inv.Syntax.GetLocation()));
            }
        }

        private static void CheckAssignment(OperationAnalysisContext c, Known k)
        {
            var a = (ISimpleAssignmentOperation)c.Operation;
            if (IsRead(a.Target, k.TransformParent) && IsFrameRoot(a.Value, k))
                c.ReportDiagnostic(Diagnostic.Create(ParentedUnderFrameRoot, Strip(a.Value).Syntax.GetLocation()));
        }

        // ---- NEB0003 and NEB0005 ----

        private static bool IsAddSub(BinaryOperatorKind kind) => kind == BinaryOperatorKind.Add || kind == BinaryOperatorKind.Subtract;

        private static void CheckBinary(OperationAnalysisContext c, Known k)
        {
            var b = (IBinaryOperation)c.Operation;
            if (IsAddSub(b.OperatorKind))
            {
                if (IsFrameOrigin(b.LeftOperand, k)) c.ReportDiagnostic(Diagnostic.Create(FrameOriginArithmetic, Strip(b.LeftOperand).Syntax.GetLocation()));
                if (IsFrameOrigin(b.RightOperand, k)) c.ReportDiagnostic(Diagnostic.Create(FrameOriginArithmetic, Strip(b.RightOperand).Syntax.GetLocation()));
            }
            if (b.OperatorKind == BinaryOperatorKind.Subtract && TwoPositions(b.LeftOperand, b.RightOperand, k))
                c.ReportDiagnostic(Diagnostic.Create(PositionsOfTwoObjects, b.Syntax.GetLocation()));
        }

        private static void CheckCompound(OperationAnalysisContext c, Known k)
        {
            var b = (ICompoundAssignmentOperation)c.Operation;
            if (!IsAddSub(b.OperatorKind)) return;
            if (IsFrameOrigin(b.Target, k)) c.ReportDiagnostic(Diagnostic.Create(FrameOriginArithmetic, Strip(b.Target).Syntax.GetLocation()));
            if (IsFrameOrigin(b.Value, k)) c.ReportDiagnostic(Diagnostic.Create(FrameOriginArithmetic, Strip(b.Value).Syntax.GetLocation()));
        }

        private static IPropertyReferenceOperation AsPosition(IOperation op, Known k)
        {
            if (Strip(op) is IPropertyReferenceOperation r)
            {
                var def = r.Property.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(def, k.TransformPosition) || SymbolEqualityComparer.Default.Equals(def, k.RigidbodyPosition)) return r;
            }
            return null;
        }

        private static SyntaxNode Receiver(IPropertyReferenceOperation r) =>
            r.Syntax is MemberAccessExpressionSyntax m ? m.Expression : null;

        private static bool TwoPositions(IOperation a, IOperation b, Known k)
        {
            var pa = AsPosition(a, k);
            var pb = AsPosition(b, k);
            if (pa == null || pb == null) return false;
            var ra = Receiver(pa);
            var rb = Receiver(pb);
            if (ra == null && rb == null) return false; // both are this object's own position
            if (ra == null || rb == null) return true;
            return !SyntaxFactory.AreEquivalent(ra, rb);
        }

        // ---- NEB0006 ----

        /// <summary>PhysicsScene.Raycast, SphereCast, CapsuleCast or BoxCast, or Physics.* of those (their All and NonAlloc forms too).</summary>
        private static bool IsCast(IInvocationOperation inv, Known k)
        {
            var type = inv.TargetMethod.ContainingType;
            if (type == null) return false;
            bool scene = k.PhysicsScene != null && SymbolEqualityComparer.Default.Equals(type, k.PhysicsScene);
            bool physics = k.Physics != null && SymbolEqualityComparer.Default.Equals(type, k.Physics);
            if (!scene && !physics) return false;
            var name = inv.TargetMethod.Name;
            return name.StartsWith("Raycast", System.StringComparison.Ordinal) || name.StartsWith("SphereCast", System.StringComparison.Ordinal)
                   || name.StartsWith("CapsuleCast", System.StringComparison.Ordinal) || name.StartsWith("BoxCast", System.StringComparison.Ordinal);
        }

        private static void CheckCast(OperationAnalysisContext c, IInvocationOperation inv)
        {
            IArgumentOperation distance = null;
            foreach (var a in inv.Arguments)
                if (a.Parameter != null && a.Parameter.Name == "maxDistance") distance = a;
            bool unbounded = distance == null || distance.ArgumentKind == ArgumentKind.DefaultValue || Infinite(distance.Value);
            if (!unbounded) return;
            var location = distance != null && distance.ArgumentKind != ArgumentKind.DefaultValue ? distance.Syntax.GetLocation() : inv.Syntax.GetLocation();
            c.ReportDiagnostic(Diagnostic.Create(UnboundedCast, location));
        }

        /// <summary>A constant infinity or float.MaxValue (Mathf.Infinity, float.PositiveInfinity, float.MaxValue).</summary>
        private static bool Infinite(IOperation value)
        {
            var constant = value.ConstantValue;
            if (!constant.HasValue) constant = Strip(value).ConstantValue;
            if (!constant.HasValue) return false;
            switch (constant.Value)
            {
                case float f: return float.IsPositiveInfinity(f) || f >= float.MaxValue;
                case double d: return double.IsPositiveInfinity(d) || d >= float.MaxValue;
                default: return false;
            }
        }

        // ---- NEB0004 ----

        private static void CheckMemberRead(OperationAnalysisContext c, Known k)
        {
            var r = (IPropertyReferenceOperation)c.Operation;
            if (k.ScopeOrigins.Contains(r.Property.OriginalDefinition))
            {
                // NEB0007: a scope frame's origin, which answers for one cluster of the scope's space.
                if (!InACallbackOrNear(c, r.Syntax, r.SemanticModel, k))
                    c.ReportDiagnostic(Diagnostic.Create(ScopeOriginOutsideCallback, r.Syntax.GetLocation(), r.Property.Name));
                return;
            }
            if (!k.FrameMembers.Contains(r.Property.OriginalDefinition)) return;
            // A write (the setters are internal) is not a read.
            if (r.Parent is IAssignmentOperation asg && asg.Target == r) return;

            var type = c.ContainingSymbol?.ContainingType;
            if (type != null && k.NetworkBehaviour != null && DerivesFrom(type, k.NetworkBehaviour)) return;
            if (CoveredByOtherRule(r, k)) return;
            if (InsideNear(r.Syntax, r.SemanticModel, k, c.CancellationToken)) return;
            c.ReportDiagnostic(Diagnostic.Create(FrameMemberOutsideCallback, r.Syntax.GetLocation()));
        }

        /// <summary>In a member of a <c>NetworkBehaviour</c> (its callbacks), or inside <c>using (PhysicsFrames.Near(...))</c>.</summary>
        private static bool InACallbackOrNear(OperationAnalysisContext c, SyntaxNode node, SemanticModel model, Known k)
        {
            var type = c.ContainingSymbol?.ContainingType;
            if (type != null && k.NetworkBehaviour != null && DerivesFrom(type, k.NetworkBehaviour)) return true;
            return InsideNear(node, model, k, c.CancellationToken);
        }

        private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (SymbolEqualityComparer.Default.Equals(t, baseType)) return true;
            return false;
        }

        /// <summary>True when NEB0002 or NEB0003 reports this very read, so NEB0004 stays quiet.</summary>
        private static bool CoveredByOtherRule(IPropertyReferenceOperation r, Known k)
        {
            IOperation node = r;
            var parent = node.Parent;
            while (parent is IConversionOperation || parent is IParenthesizedOperation) { node = parent; parent = parent.Parent; }

            if (SymbolEqualityComparer.Default.Equals(r.Property.OriginalDefinition, k.FrameRoot))
            {
                if (parent is IArgumentOperation arg && arg.Parent is IInvocationOperation inv)
                {
                    if (IsParentTarget(inv, k)) return true;
                    if (IsInstantiate(inv, k) && inv.Arguments.Length > 0 && inv.Arguments[0] != arg) return true;
                }
                if (parent is ISimpleAssignmentOperation a && a.Value == node && IsRead(a.Target, k.TransformParent)) return true;
            }
            else if (SymbolEqualityComparer.Default.Equals(r.Property.OriginalDefinition, k.FrameOrigin))
            {
                if (parent is IBinaryOperation b && IsAddSub(b.OperatorKind)) return true;
                if (parent is ICompoundAssignmentOperation ca && IsAddSub(ca.OperatorKind)) return true;
            }
            return false;
        }

        private static bool InsideNear(SyntaxNode node, SemanticModel model, Known k, System.Threading.CancellationToken ct)
        {
            if (k.PhysicsFrames == null || model == null) return false;
            SyntaxNode child = node;
            for (var cur = node.Parent; cur != null; child = cur, cur = cur.Parent)
            {
                if (cur is UsingStatementSyntax us && us.Statement == child)
                {
                    if (IsNear(us.Expression, model, k, ct)) return true;
                    if (us.Declaration != null && us.Declaration.Variables.Any(v => IsNear(v.Initializer?.Value, model, k, ct))) return true;
                }
                else if (cur is BlockSyntax block)
                {
                    if (PrecededByUsingNear(block.Statements, child, model, k, ct)) return true;
                }
                else if (cur is SwitchSectionSyntax section)
                {
                    if (PrecededByUsingNear(section.Statements, child, model, k, ct)) return true;
                }
            }
            return false;
        }

        private static bool PrecededByUsingNear(SyntaxList<StatementSyntax> statements, SyntaxNode child, SemanticModel model, Known k, System.Threading.CancellationToken ct)
        {
            foreach (var s in statements)
            {
                if (s == child) return false;
                if (s is LocalDeclarationStatementSyntax d && d.UsingKeyword.RawKind != 0 &&
                    d.Declaration.Variables.Any(v => IsNear(v.Initializer?.Value, model, k, ct)))
                    return true;
            }
            return false;
        }

        private static bool IsNear(ExpressionSyntax expr, SemanticModel model, Known k, System.Threading.CancellationToken ct)
        {
            while (expr is ParenthesizedExpressionSyntax p) expr = p.Expression;
            if (!(expr is InvocationExpressionSyntax inv)) return false;
            var symbol = model.GetSymbolInfo(inv, ct).Symbol as IMethodSymbol;
            return symbol != null && symbol.Name == "Near" && SymbolEqualityComparer.Default.Equals(symbol.ContainingType, k.PhysicsFrames);
        }
    }
}
