using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Code generator for <c>AHierarchyGetBaseBenchmark&lt;T,O,L&gt;</c>.
///
/// The class body is a "matrix": Instance (the receiver — MonoBehaviour/T,
/// GameObject, or Transform) x Method (GetComponent / TryGetComponent /
/// GetComponentInChildren / GetComponentInParent) x Type (concrete component vs
/// the ICustomComponent interface) x Variation (Found / Missing / FoundNullCheck /
/// MissingNullCheck / DestroyedNullCheck) x AndDisabled (InChildren/InParent only,
/// since neither GetComponent nor TryGetComponent has an includeInactive
/// overload). A handful of hand-written methods predate the matrix and are reused
/// verbatim by the cells whose semantics match — see UsesExistingMethod for
/// exactly which (Instance, Method, Type, Variation) combinations qualify; every
/// other cell gets a newly generated method (EmitMatrixMethod), parameterised on
/// the receiver type by Instance (see ReceiverType).
///
/// Found/Missing are "bare": the call happens and the result is only inspected
/// after stopwatch.Stop() (or, for TryGetComponent, its bool return is discarded
/// entirely). The *NullCheck variants instead capture the presence check INSIDE
/// the timed region — see IsChecked. Found/Missing already existed as hand-written
/// bare-style cases for GetComponent/InChildren/InParent (reused verbatim, under
/// new case names for InChildren/InParent — see CaseNameBody). TryGetComponent is
/// the one exception: for the Behaviour instance its only pre-existing T-receiver
/// case (MonoBehaviour_Dot_TryGetComponentMissing) already captures the bool
/// inline, so it is checked-style and is reused for MissingNullCheck instead of
/// Missing — Behaviour's bare Found and Missing are both newly generated. The
/// Transform/GameObject instances instead have pre-existing bare Found and checked
/// FoundNullCheck methods (both Component-typed only); their Missing/Interface/
/// Destroyed cells and the whole GetComponentInChildren/InParent method are newly
/// generated, since no Transform/GameObject hand-written equivalent predates them.
///
/// "DestroyedNullCheck" measures a checked lookup against a GameObject that used to
/// carry the target: a dedicated probe component (DestroyedProbeMonoBehaviour /
/// IDestroyedProbe) is attached to each gos[i] then immediately
/// DestroyImmediate()'d in CreateCases, and every DestroyedNullCheck case body —
/// including GetComponent's — performs a real, live GetComponent-family call
/// against the probe type, searching a target that was recently removed rather
/// than one that was never present.
///
/// Run via Tools ▸ Benchmarks ▸ Generate Hierarchy GetComponent Benchmarks, or
/// headlessly with -executeMethod HierarchyGetComponentBenchmarkGenerator.Generate.
/// </summary>
public static class HierarchyGetComponentBenchmarkGenerator
{
	private const string k_outputDir = "Assets/Scripts/Benchmarks/Generated/Hierarchial/HierarchyGetComponent";
	private const string k_className = "AHierarchyGetBaseBenchmark";

	private const string Tab1 = "\t";
	private const string Tab2 = "\t\t";

	[MenuItem("Benchmarks/Generate Hierarchy GetComponent Benchmarks")]
	public static void Generate()
	{
		Directory.CreateDirectory(k_outputDir);

		string source = Emit();
		string path = Path.Combine(k_outputDir, k_className + ".cs");
		File.WriteAllText(path, source);
		Debug.Log($"[HierarchyGetComponentBenchmarkGenerator] wrote {path} ({source.Length} bytes)");

		AssetDatabase.Refresh();
		Debug.Log("[HierarchyGetComponentBenchmarkGenerator] done.");
	}

	// -------------------------------------------------------------------------
	// Matrix spec
	// -------------------------------------------------------------------------

	private enum Instance { GameObject, Transform, Behaviour }
	private enum Method { GetComponent, TryGetComponent, GetComponentInChildren, GetComponentInParent }
	private enum TypeAxis { Component, Interface }

	// Found/Missing are "bare": the call happens and only the return value is
	// inspected AFTER stopwatch.Stop() (or not at all, for TryGetComponent's
	// discarded bool). The three *NullCheck variants capture the presence check
	// INSIDE the timed region instead — see IsChecked/EmitMatrixMethod.
	private enum Variation { Found, Missing, FoundNullCheck, MissingNullCheck, DestroyedNullCheck }

	private struct MatrixCell
	{
		public Method Method;
		public TypeAxis Type;
		public Variation Variation;
		public Instance Instance;
		public bool AndDisabled;
	}

	// Neither GetComponent nor TryGetComponent has an includeInactive overload, so
	// AndDisabled only applies to the two tree-walking methods. Order here is
	// case-list order in the output.
	private static IEnumerable<MatrixCell> Matrix()
	{
		Method[] methods = { Method.GetComponent, Method.TryGetComponent, Method.GetComponentInChildren, Method.GetComponentInParent };
		TypeAxis[] types = { TypeAxis.Component, TypeAxis.Interface };
		Variation[] variations =
		{
			Variation.Found, Variation.Missing,
			Variation.FoundNullCheck, Variation.MissingNullCheck, Variation.DestroyedNullCheck,
		};
		Instance[] instances = { Instance.Behaviour, Instance.GameObject, Instance.Transform };

		foreach (Instance i in instances)
		foreach (Method m in methods)
		{
			bool supportsAndDisabled = m == Method.GetComponentInChildren || m == Method.GetComponentInParent;
			foreach (TypeAxis t in types)
			foreach (Variation v in variations)
			{
				yield return new MatrixCell { Instance = i, Method = m, Type = t, Variation = v, AndDisabled = false };
				if (supportsAndDisabled)
					yield return new MatrixCell { Instance = i, Method = m, Type = t, Variation = v, AndDisabled = true };
			}
		}
	}

	private static string MethodPart(Method m)
	{
		switch (m)
		{
			case Method.GetComponent: return "";
			case Method.TryGetComponent: return "";
			case Method.GetComponentInChildren: return "InChildren";
			case Method.GetComponentInParent: return "InParent";
			default: throw new InvalidOperationException();
		}
	}

	// Case-name verb: "getComponent" for GetComponent/InChildren/InParent,
	// "tryGetComponent" for TryGetComponent — matches the pre-existing fixed
	// Transform/GameObject tryGetComponent cases' naming.
	private static string Verb(Method m) => m == Method.TryGetComponent ? "tryGetComponent" : "getComponent";

	// C# method-name prefix, same split as Verb but PascalCase.
	private static string MethodNamePrefix(Method m) => m == Method.TryGetComponent ? "TryGetComponent" : "GetComponent";

	private static string VariantWord(Variation v)
	{
		switch (v)
		{
			case Variation.Found: return "";
			case Variation.Missing: return "Missing";
			// Kept short (not "FoundNullCheck") to match the pre-existing fixed
			// Transform/GameObject "...NullCheck<T>" case names — this variation IS
			// what those names already mean (found, but the check runs).
			case Variation.FoundNullCheck: return "NullCheck";
			case Variation.MissingNullCheck: return "MissingNullCheck";
			case Variation.DestroyedNullCheck: return "DestroyedNullCheck";
			default: throw new InvalidOperationException();
		}
	}

	// Found/Missing are bare (call, then inspect the result outside the timed
	// region, or not at all); the three *NullCheck variants capture the presence
	// check inside the timed region.
	private static bool IsChecked(Variation v) => v != Variation.Found && v != Variation.Missing;

	private enum TargetFamily { Present, Missing, Destroyed }

	private static TargetFamily FamilyOf(Variation v)
	{
		switch (v)
		{
			case Variation.Found:
			case Variation.FoundNullCheck:
				return TargetFamily.Present;
			case Variation.Missing:
			case Variation.MissingNullCheck:
				return TargetFamily.Missing;
			case Variation.DestroyedNullCheck:
				return TargetFamily.Destroyed;
			default: throw new InvalidOperationException();
		}
	}

	// The type argument passed to the GetComponent-family/TryGetComponent call,
	// resolved from the cell's Type axis and which "family" of target its
	// Variation is searching for (a genuinely present one, a never-existed marker,
	// or the per-depth destroyed probe).
	private static string TargetType(MatrixCell cell)
	{
		switch (FamilyOf(cell.Variation))
		{
			case TargetFamily.Missing:
				return cell.Type == TypeAxis.Component ? "DoesNotExistAnywhere" : "IDoesNotExist";
			case TargetFamily.Destroyed:
				return cell.Type == TypeAxis.Component ? "DestroyedProbeMonoBehaviour" : "IDestroyedProbe";
			case TargetFamily.Present:
				if (cell.Type == TypeAxis.Interface)
					return "ICustomComponent";
				if (cell.Method == Method.GetComponent || cell.Method == Method.TryGetComponent)
					return "T";
				return cell.Method == Method.GetComponentInChildren ? "MyLastMonoBehaviour" : "MyOtherMonoBehaviour";
			default: throw new InvalidOperationException();
		}
	}

	// "{typeName}" (a literal token, not a generator-time substitution — it is
	// resolved at generated-class runtime by the typeName local in CreateCases)
	// for the Component axis, or the literal word "Interface" for the interface
	// axis, matching the bracket convention the pre-existing GetComponent cases
	// already used (e.g. "getComponent<{typeName}>", "getComponent<Interface>").
	private static string Bracket(TypeAxis t) => t == TypeAxis.Interface ? "Interface" : "{typeName}";

	// Case-name suffix after the fixed "{typeName}_." receiver prefix. This single
	// formula reproduces the pre-existing GetComponent Found/Missing names exactly
	// (e.g. "getComponent<{typeName}>", "getComponentMissing<Interface>") and gives
	// GetComponentInChildren/InParent a new, uniform bracketed name (accepted as a
	// breaking rename for those cells per the approved plan). Note that
	// "tryGetComponentMissing<...>" now names a NEWLY generated bare method — the
	// pre-existing checked-style body under that name moved to
	// "tryGetComponentMissingNullCheck<...>" instead, see UsesExistingMethod.
	private static string CaseNameBody(MatrixCell cell)
	{
		return Verb(cell.Method) + MethodPart(cell.Method) + (cell.AndDisabled ? "AndDisabled" : "")
			+ VariantWord(cell.Variation) + "<" + Bracket(cell.Type) + ">";
	}

	// C# method-name prefix identifying the receiver instance: matches the fixed
	// Transform_/GameObject_ method naming already used elsewhere in this file, and
	// "MonoBehaviour" for the original T-receiver (Behaviour) axis.
	private static string InstanceName(Instance i)
	{
		switch (i)
		{
			case Instance.GameObject: return "GameObject";
			case Instance.Transform: return "Transform";
			case Instance.Behaviour: return "MonoBehaviour";
			default: throw new ArgumentOutOfRangeException();
		}
	}

	// The C# parameter type of the generated/reused method's receiver.
	private static string ReceiverType(Instance i)
	{
		switch (i)
		{
			case Instance.GameObject: return "GameObject";
			case Instance.Transform: return "Transform";
			case Instance.Behaviour: return "T";
			default: throw new ArgumentOutOfRangeException();
		}
	}

	// Case-name prefix for the receiver: the pre-existing fixed Transform/GameObject
	// cases used literal lowercase "transform_."/"gameobject_." prefixes (not tied to
	// typeName, since Transform/GameObject aren't generic over T), while the
	// Behaviour receiver keeps the dynamic "{typeName}_." prefix (resolved at
	// generated-class runtime, see Bracket). Keeping these prefixes distinct is what
	// keeps a Transform cell's case name from colliding with the otherwise-identical
	// Behaviour cell's case name.
	private static string CaseInstancePrefix(Instance i)
	{
		switch (i)
		{
			case Instance.GameObject: return "gameobject_.";
			case Instance.Transform: return "transform_.";
			case Instance.Behaviour: return "{typeName}_.";
			default: throw new ArgumentOutOfRangeException();
		}
	}

	// A cell reuses a pre-existing hand-written method (baked into EmitFixedMethods)
	// when one already existed with matching receiver/bare/checked semantics:
	//  - Behaviour: bare Found/Missing for GetComponent/InChildren/InParent, and
	//    checked MissingNullCheck for TryGetComponent (its only pre-existing
	//    T-receiver case — MonoBehaviour_Dot_TryGetComponentMissing — captures the
	//    bool inline, i.e. is already "checked", not "bare").
	//  - Transform/GameObject: only the four hand-written Component-typed methods
	//    that predate the matrix (Transform_/GameObject_ {GetComponent,
	//    TryGetComponent}{,NullCheck}_MonoBehaviour) — bare Found and checked
	//    FoundNullCheck, Component type only. Missing/Interface/Destroyed variants,
	//    and GetComponentInChildren/InParent entirely, have no Transform/GameObject
	//    hand-written equivalent (the pre-existing Transform_GetComponentInChildren
	//    etc. target fixed MyLastMonoBehaviour/MyOtherMonoBehaviour types, not
	//    T/ICustomComponent, so they aren't reused by the matrix at all).
	// Every other cell is newly generated.
	private static bool UsesExistingMethod(MatrixCell cell)
	{
		switch (cell.Method)
		{
			case Method.GetComponent:
			case Method.TryGetComponent:
				if (cell.Instance == Instance.Behaviour)
					return cell.Method == Method.TryGetComponent
						? cell.Variation == Variation.MissingNullCheck
						: cell.Variation == Variation.Found || cell.Variation == Variation.Missing;
				return cell.Type == TypeAxis.Component
					&& (cell.Variation == Variation.Found || cell.Variation == Variation.FoundNullCheck);

			case Method.GetComponentInChildren:
			case Method.GetComponentInParent:
				return cell.Instance == Instance.Behaviour
					&& (cell.Variation == Variation.Found || cell.Variation == Variation.Missing);

			default:
				throw new InvalidOperationException();
		}
	}

	private static string MethodName(MatrixCell cell) => UsesExistingMethod(cell) ? ExistingMethodName(cell) : NewMethodName(cell);

	// Only called when UsesExistingMethod(cell) is true — see that method for which
	// (Instance, Method, Type, Variation) combinations are guaranteed to have a
	// matching hand-written method in EmitFixedMethods.
	private static string ExistingMethodName(MatrixCell cell)
	{
		switch (cell.Method)
		{
			case Method.GetComponent:
				if (cell.Instance == Instance.Behaviour)
				{
					if (cell.Type == TypeAxis.Component)
						return cell.Variation == Variation.Found ? "MonoBehaviour_Dot_GetComponent" : "MonoBehaviour_Dot_GetComponentMissing";
					return cell.Variation == Variation.Found ? "MonoBehaviour_Dot_GetInterface" : "MonoBehaviour_Dot_GetInterfaceMissing";
				}
				return InstanceName(cell.Instance) + (cell.Variation == Variation.Found ? "_GetComponent_MonoBehaviour" : "_GetComponentNullCheck_MonoBehaviour");

			case Method.TryGetComponent:
				if (cell.Instance == Instance.Behaviour)
					return cell.Type == TypeAxis.Component ? "MonoBehaviour_Dot_TryGetComponentMissing" : "MonoBehaviour_Dot_TryGetInterfaceMissing";
				return InstanceName(cell.Instance) + (cell.Variation == Variation.Found ? "_TryGetComponent_MonoBehaviour" : "_TryGetComponentNullCheck_MonoBehaviour");

			case Method.GetComponentInChildren:
			case Method.GetComponentInParent:
			{
				string componentBase = cell.Method == Method.GetComponentInChildren ? "GetComponentInChildren" : "GetComponentInParent";
				string interfaceBase = cell.Method == Method.GetComponentInChildren ? "GetInterfaceInChildren" : "GetInterfaceInParent";
				string baseName = cell.Type == TypeAxis.Component ? componentBase : interfaceBase;
				string disabled = cell.AndDisabled ? "AndDisabled" : "";
				string missing = cell.Variation == Variation.Missing ? "Missing" : "";
				return "MonoBehaviour_" + baseName + disabled + missing;
			}

			default:
				throw new InvalidOperationException();
		}
	}

	private static string NewMethodName(MatrixCell cell)
	{
		string typeSuffix = cell.Type == TypeAxis.Component ? "Component" : "Interface";
		return InstanceName(cell.Instance) + "_" + MethodNamePrefix(cell.Method) + MethodPart(cell.Method) + (cell.AndDisabled ? "AndDisabled" : "")
			+ VariantWord(cell.Variation) + "_" + typeSuffix;
	}

	// Every matrix cell reads live off its receiver, including Destroyed — the
	// probe fixture lives on the GameObject, not in a stored array.
	private static string CollectionVar(MatrixCell cell)
	{
		switch (cell.Instance)
		{
			case Instance.Behaviour:
				return "myMonoBehaviours";
			case Instance.GameObject:
				return "gos";
			case Instance.Transform:
				return "transforms";
		}
		throw new NotSupportedException(cell.Instance + " is not supported.");
	}

	// -------------------------------------------------------------------------
	// Emitter
	// -------------------------------------------------------------------------

	private static string Emit()
	{
		var sb = new StringBuilder();

		sb.AppendLine("// <auto-generated>");
		sb.AppendLine("//   Generated by Assets/Editor/HierarchyGetComponentBenchmarkGenerator.cs. Do not edit");
		sb.AppendLine("//   by hand — change the spec or templates in the generator and re-run it.");
		sb.AppendLine("// </auto-generated>");
		sb.AppendLine("using System;");
		sb.AppendLine("using System.Collections.Generic;");
		sb.AppendLine("using System.Diagnostics;");
		sb.AppendLine("using System.Linq;");
		sb.AppendLine("using UnityEngine;");
		sb.AppendLine();

		sb.AppendLine("public abstract class AHierarchyGetBaseBenchmark<T,O,L> : AHierarchyBenchmark<T,O,L>");
		sb.AppendLine(Tab1 + "where T : Component, ICustomComponent");
		sb.AppendLine(Tab1 + "where O : Component");
		sb.AppendLine(Tab1 + "where L : Component");
		sb.AppendLine("{");
		sb.AppendLine(Tab1 + "protected override string BenchmarkName    => \"HierarchyGetComponent\";");
		sb.AppendLine(Tab1 + "protected override string CsvFileName      => \"HierarchyGetComponentBenchmark.csv\";");
		sb.AppendLine();
		sb.AppendLine(Tab1 + "// Use the size-pivot layout instead of the base's Strategy pivot: one row per");
		sb.AppendLine(Tab1 + "// operation, a Time (ms) column per depth, plus the trailing Average Time +");
		sb.AppendLine(Tab1 + "// Allocated (megabytes) summary columns (matching the loop benchmarks).");
		sb.AppendLine(Tab1 + "// DepthIsSizeAxis pushes depth into the case name's Size slot so it becomes the");
		sb.AppendLine(Tab1 + "// pivot's column axis.");
		sb.AppendLine(Tab1 + "protected override bool PivotStrategyColumns => false;");
		sb.AppendLine(Tab1 + "protected override bool PivotSizeColumns     => true;");
		sb.AppendLine(Tab1 + "protected override bool DepthIsSizeAxis      => true;");
		sb.AppendLine();

		EmitCreateCases(sb);
		sb.AppendLine();

		EmitFixedMethods(sb);
		EmitMatrixMethods(sb);

		sb.AppendLine("}");
		return sb.ToString();
	}

	private static void EmitCreateCases(StringBuilder sb)
	{
		sb.AppendLine(Tab1 + "protected override BenchmarkCase[] CreateCases()");
		sb.AppendLine(Tab1 + "{");
		sb.AppendLine(Tab2 + "base.CreateCases();");
		sb.AppendLine();
		sb.AppendLine(Tab2 + "// Per-depth fake-null fixture for the Destroyed variation: a probe is attached");
		sb.AppendLine(Tab2 + "// to each gos[i] then immediately DestroyImmediate()'d, so every Destroyed case");
		sb.AppendLine(Tab2 + "// (including GetComponent's) can perform a real GetComponent-family call that");
		sb.AppendLine(Tab2 + "// searches for a target recently removed rather than one never present. Done");
		sb.AppendLine(Tab2 + "// here rather than in PostCreatedCases so it's in place before any case runs.");
		sb.AppendLine(Tab2 + "for (int i = 0; i < GameObjectDepth; i++)");
		sb.AppendLine(Tab2 + "{");
		sb.AppendLine(Tab2 + Tab1 + "DestroyedProbeMonoBehaviour probe = gos[i].AddComponent<DestroyedProbeMonoBehaviour>();");
		sb.AppendLine(Tab2 + Tab1 + "DestroyImmediate(probe);");
		sb.AppendLine(Tab2 + "}");
		sb.AppendLine();
		sb.AppendLine(Tab2 + "List<BenchmarkCase> cases = new List<BenchmarkCase>();");
		sb.AppendLine(Tab2 + "string typeName = typeof(T) is MyMonoBehaviour ? \"MonoBehaviour\" : \"Behaviour\";");
		sb.AppendLine();

		// EmitFixedCases(sb);
		EmitMatrixCases(sb);

		sb.AppendLine();
		sb.AppendLine(Tab2 + "return cases.ToArray();");
		sb.AppendLine(Tab1 + "}");
	}

	private static void EmitFixedCases(StringBuilder sb)
	{
		sb.AppendLine(Tab2 + "// Transform");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_GetComponent_MonoBehaviour, $\"transform_.getComponent<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_GetComponentNullCheck_MonoBehaviour, $\"transform_.getComponentNullCheck<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_TryGetComponent_MonoBehaviour, $\"transform_.tryGetComponent<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_TryGetComponentNullCheck_MonoBehaviour, $\"transform_.tryGetComponentNullCheck<{typeName}>\");");
		sb.AppendLine();

		sb.AppendLine(Tab2 + "// GameObject");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_TryGetComponent_MonoBehaviour, $\"gameobject_.tryGetComponent<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_TryGetComponentNullCheck_MonoBehaviour, $\"gameobject_.tryGetComponentNullCheck<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_GetComponent_MonoBehaviour, $\"gameobject_.getComponent<{typeName}>\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_GetComponentNullCheck_MonoBehaviour, $\"gameobject_.getComponentNullCheck<{typeName}>\");");
		sb.AppendLine();

		sb.AppendLine(Tab2 + "// Parent/Child getters (fixed, non-matrix: Transform/GameObject receivers only)");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_GetComponentInChildren, $\"transform_.getComponentInChildren\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, transforms, Transform_GetComponentInParent, $\"transform_.getComponentInParent\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_GetComponentInChildren, $\"gameObject_.getComponentInChildren\");");
		sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, gos, GameObject_GetComponentInParent, $\"gameObject_.getComponentInParent\");");
	}

	private static void EmitMatrixCases(StringBuilder sb)
	{
		sb.AppendLine();
		sb.AppendLine(Tab2 + "// HierarchyGetComponent matrix: GetComponent / TryGetComponent /");
		sb.AppendLine(Tab2 + "// GetComponentInChildren / GetComponentInParent crossed with Type (component vs");
		sb.AppendLine(Tab2 + "// ICustomComponent), Variation (Found / Missing / FoundNullCheck /");
		sb.AppendLine(Tab2 + "// MissingNullCheck / DestroyedNullCheck) and AndDisabled (InChildren/InParent");
		sb.AppendLine(Tab2 + "// only). Generated — see HierarchyGetComponentBenchmarkGenerator.cs.");
		foreach (MatrixCell cell in Matrix())
		{
			string collectionVar = CollectionVar(cell);
			string methodName = MethodName(cell);
			string caseNameBody = CaseNameBody(cell);
			sb.AppendLine(Tab2 + "AddCasesPerDepth(cases, " + collectionVar + ", " + methodName + ", $\"" + CaseInstancePrefix(cell.Instance) + caseNameBody + "\");");
		}
	}

	// Fixed method bodies: the 30 Transform/GameObject/Cached/TryGetComponent
	// methods that stay outside the matrix, plus the 20 pre-existing
	// GetComponent/InChildren/InParent Found/Missing methods the matrix reuses
	// verbatim under new case names. Baked as literal text rather than looped —
	// these bodies are irregular (each was hand-styled) and there is no precedent
	// to preserve for a formula to reproduce them from.
	private static void EmitFixedMethods(StringBuilder sb)
	{
		string[] lines =
		{
			"private static int GameObject_GetComponent_Transform(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tVector3 vector3 = Vector3.zero;",
			"\tstopwatch.Start();",
			"\tTransform t = data.GetComponent<Transform>();",
			"\tstopwatch.Stop();",
			"\tvector3 = t.localPosition;",
			"",
			"\treturn (int)vector3.x;",
			"}",
			"",
			"private static int GameObject_GetComponentNullCheck_Transform(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tbool isActive = false;",
			"\tstopwatch.Start();",
			"\tTransform t = data.GetComponent<Transform>();",
			"\tisActive = t != null;",
			"\tstopwatch.Stop();",
			"",
			"\treturn isActive ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_TryGetComponent_Transform(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tVector3 vector3 = Vector3.zero;",
			"\tstopwatch.Start();",
			"\tdata.TryGetComponent<Transform>(out Transform t);",
			"\tstopwatch.Stop();",
			"\tvector3 = t.localPosition;",
			"",
			"\treturn (int)vector3.x;",
			"}",
			"",
			"private static int GameObject_TryGetComponent_MonoBehaviour(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tdata.TryGetComponent<T>(out T t);",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_TryGetComponentNullCheck_MonoBehaviour(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tbool isPresent = false;",
			"\tstopwatch.Start();",
			"\tisPresent = data.TryGetComponent<T>(out T t);",
			"\tstopwatch.Stop();",
			"",
			"\treturn isPresent ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_GetComponent_MonoBehaviour(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tT t = data.GetComponent<T>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_GetComponentNullCheck_MonoBehaviour(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tbool isActive = false;",
			"\tstopwatch.Start();",
			"\tT t = data.GetComponent<T>();",
			"\tisActive = t != null;",
			"\tstopwatch.Stop();",
			"",
			"\treturn isActive ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_Dot_Transform(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tVector3 vector3 = Vector3.zero;",
			"\tstopwatch.Start();",
			"\tTransform t = data.transform;",
			"\tstopwatch.Stop();",
			"\tvector3 = t.localPosition;",
			"",
			"\treturn (int)vector3.x;",
			"}",
			"",
			"private static int Transform_Dot_Parent(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tTransform t = data.parent;",
			"\tstopwatch.Stop();",
			"\tactive = t != null;",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"private static int Transform_Dot_Root(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tTransform t = data.root;",
			"\tstopwatch.Stop();",
			"\tactive = t != null;",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"private static int Transform_GetComponent_MonoBehaviour(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tT t = data.GetComponent<T>();",
			"\tstopwatch.Stop();",
			"\tactive = t != null;",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"private static int Transform_GetComponentNullCheck_MonoBehaviour(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tT t = data.GetComponent<T>();",
			"\tactive = t != null;",
			"\tstopwatch.Stop();",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"private static int Transform_TryGetComponent_MonoBehaviour(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tactive = data.TryGetComponent<T>(out T t);",
			"\tstopwatch.Stop();",
			"",
			"\treturn active && t != null? 0 : 1;",
			"}",
			"",
			"private static int Transform_TryGetComponentNullCheck_MonoBehaviour(Transform data, Stopwatch stopwatch)",
			"{",
			"\tbool isPresent = false;",
			"\tstopwatch.Start();",
			"\tisPresent = data.TryGetComponent<T>(out T t);",
			"\tstopwatch.Stop();",
			"",
			"\treturn isPresent ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_Transform(T data, Stopwatch stopwatch)",
			"{",
			"\tTransform vector3;",
			"\tstopwatch.Start();",
			"\tvector3 = data.transform;",
			"\tstopwatch.Stop();",
			"",
			"\treturn vector3 != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_GameObject(T data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tGameObject t = data.gameObject;",
			"\tstopwatch.Stop();",
			"\tactive = t.activeSelf;",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"// -- Reused by the matrix (TryGetComponent Missing cells) under the same case names --",
			"",
			"private static int MonoBehaviour_Dot_TryGetComponentMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere c = null;",
			"\tbool exists = false;",
			"\tstopwatch.Start();",
			"\texists = data.TryGetComponent<DoesNotExistAnywhere>(out c);",
			"\tstopwatch.Stop();",
			"",
			"\treturn exists && c != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_TryGetInterfaceMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist c = null;",
			"\tbool exists = false;",
			"\tstopwatch.Start();",
			"\texists = data.TryGetComponent<IDoesNotExist>(out c);",
			"\tstopwatch.Stop();",
			"",
			"\treturn exists && c != null ? 1 : 0;",
			"}",
			"",
			"#if !UNITY_6000_7_OR_NEWER",
			"private static int MonoBehaviour_Dot_InstanceID(T data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tint t = data.GetInstanceID();",
			"\tstopwatch.Stop();",
			"\treturn t;",
			"}",
			"#endif",
			"",
			"#if UNITY_6000_0_OR_NEWER",
			"private static int MonoBehaviour_Dot_EntityID(T data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tvar t = data.GetEntityId();",
			"\tstopwatch.Stop();",
			"\treturn t.GetHashCode();",
			"}",
			"#endif",
			"",
			"#if !UNITY_6000_7_OR_NEWER",
			"private static int Transform_Dot_InstanceID(Transform data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tint t = data.GetInstanceID();",
			"\tstopwatch.Stop();",
			"\treturn t;",
			"}",
			"#endif",
			"",
			"#if UNITY_6000_0_OR_NEWER",
			"private static int Transform_Dot_EntityID(Transform data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tvar t = data.GetEntityId();",
			"\tstopwatch.Stop();",
			"\treturn t.GetHashCode();",
			"}",
			"#endif",
			"",
			"#if !UNITY_6000_7_OR_NEWER",
			"private static int GameObject_Dot_InstanceID(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tint t = data.GetInstanceID();",
			"\tstopwatch.Stop();",
			"\treturn t;",
			"}",
			"#endif",
			"",
			"#if UNITY_6000_0_OR_NEWER",
			"private static int GameObject_Dot_EntityID(GameObject data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tvar t = data.GetEntityId();",
			"\tstopwatch.Stop();",
			"\treturn t.GetHashCode();",
			"}",
			"#endif",
			"",
			"private static int MonoBehaviour_Cached_Transform(T data, Stopwatch stopwatch)",
			"{",
			"\tVector3 vector3 = Vector3.zero;",
			"\tstopwatch.Start();",
			"\tTransform t = data.CachedTransform;",
			"\tstopwatch.Stop();",
			"\tvector3 = t.localPosition;",
			"",
			"\treturn (int)vector3.x;",
			"}",
			"",
			"private static int MonoBehaviour_Cached_GameObject(T data, Stopwatch stopwatch)",
			"{",
			"\tbool active = false;",
			"\tstopwatch.Start();",
			"\tGameObject t = data.CachedGameObject;",
			"\tstopwatch.Stop();",
			"\tactive = t.activeSelf;",
			"",
			"\treturn active ? 0 : 1;",
			"}",
			"",
			"private static int MonoBehaviour_Cached_InstanceID(T data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tint instanceID = data.CachedInstanceID;",
			"\tstopwatch.Stop();",
			"",
			"\treturn instanceID;",
			"}",
			"",
			"#if UNITY_6000_0_OR_NEWER",
			"private static int MonoBehaviour_Cached_EntityID(T data, Stopwatch stopwatch)",
			"{",
			"\tstopwatch.Start();",
			"\tvar instanceID = data.CachedEntityID;",
			"\tstopwatch.Stop();",
			"",
			"\treturn instanceID.GetHashCode();",
			"}",
			"#endif",
			"",
			"private static int Transform_GetComponentInChildren(Transform transform, Stopwatch stopwatch)",
			"{",
			"\tMyLastMonoBehaviour vector3 = null;",
			"\tstopwatch.Start();",
			"\tvector3 = transform.GetComponentInChildren<MyLastMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn vector3 != null ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_GetComponentInChildren(GameObject gameObject, Stopwatch stopwatch)",
			"{",
			"\tMyLastMonoBehaviour vector3 = null;",
			"\tstopwatch.Start();",
			"\tvector3 = gameObject.GetComponentInChildren<MyLastMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn vector3 != null ? 1 : 0;",
			"}",
			"",
			"private static int Transform_GetComponentInParent(Transform transform, Stopwatch stopwatch)",
			"{",
			"\tMyOtherMonoBehaviour vector3 = null;",
			"\tstopwatch.Start();",
			"\tvector3 = transform.GetComponentInParent<MyOtherMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn vector3 != null ? 1 : 0;",
			"}",
			"",
			"private static int GameObject_GetComponentInParent(GameObject gameObject, Stopwatch stopwatch)",
			"{",
			"\tMyOtherMonoBehaviour vector3 = null;",
			"\tstopwatch.Start();",
			"\tvector3 = gameObject.GetComponentInParent<MyOtherMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn vector3 != null ? 1 : 0;",
			"}",
			"",
			"// -- Reused by the matrix (Found/Missing cells) under new case names --",
			"",
			"private static int MonoBehaviour_Dot_GetComponent(T data, Stopwatch stopwatch)",
			"{",
			"\tT t = default;",
			"\tstopwatch.Start();",
			"\tt = data.GetComponent<T>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_GetComponentMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere t = null;",
			"\tstopwatch.Start();",
			"\tt = data.GetComponent<DoesNotExistAnywhere>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_GetInterface(T data, Stopwatch stopwatch)",
			"{",
			"\tICustomComponent t = default;",
			"\tstopwatch.Start();",
			"\tt = data.GetComponent<ICustomComponent>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_Dot_GetInterfaceMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist t = null;",
			"\tstopwatch.Start();",
			"\tt = data.GetComponent<IDoesNotExist>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn t != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInChildren(T data, Stopwatch stopwatch)",
			"{",
			"\tMyLastMonoBehaviour found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<MyLastMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInChildrenAndDisabled(T data, Stopwatch stopwatch)",
			"{",
			"\tMyLastMonoBehaviour found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<MyLastMonoBehaviour>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInChildrenMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<DoesNotExistAnywhere>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInChildrenAndDisabledMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<DoesNotExistAnywhere>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInChildren(T data, Stopwatch stopwatch)",
			"{",
			"\tICustomComponent found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<ICustomComponent>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInChildrenAndDisabled(T data, Stopwatch stopwatch)",
			"{",
			"\tICustomComponent found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<ICustomComponent>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInChildrenMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<IDoesNotExist>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInChildrenAndDisabledMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInChildren<IDoesNotExist>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInParent(T data, Stopwatch stopwatch)",
			"{",
			"\tMyOtherMonoBehaviour found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<MyOtherMonoBehaviour>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInParentAndDisabled(T data, Stopwatch stopwatch)",
			"{",
			"\tMyOtherMonoBehaviour found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<MyOtherMonoBehaviour>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInParentMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<DoesNotExistAnywhere>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetComponentInParentAndDisabledMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tDoesNotExistAnywhere found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<DoesNotExistAnywhere>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInParent(T data, Stopwatch stopwatch)",
			"{",
			"\tICustomComponent found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<ICustomComponent>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInParentAndDisabled(T data, Stopwatch stopwatch)",
			"{",
			"\tICustomComponent found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<ICustomComponent>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInParentMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<IDoesNotExist>();",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
			"",
			"private static int MonoBehaviour_GetInterfaceInParentAndDisabledMissing(T data, Stopwatch stopwatch)",
			"{",
			"\tIDoesNotExist found = null;",
			"\tstopwatch.Start();",
			"\tfound = data.GetComponentInParent<IDoesNotExist>(true);",
			"\tstopwatch.Stop();",
			"",
			"\treturn found != null ? 1 : 0;",
			"}",
		};

		foreach (string line in lines)
			sb.AppendLine(line.Length == 0 ? "" : Tab1 + line);
	}

	// New methods for the matrix cells that don't reuse a pre-existing one — see
	// UsesExistingMethod.
	private static void EmitMatrixMethods(StringBuilder sb)
	{
		foreach (MatrixCell cell in Matrix())
		{
			if (UsesExistingMethod(cell))
				continue;

			sb.AppendLine();
			EmitMatrixMethod(sb, cell);
		}
	}

	private static void EmitMatrixMethod(StringBuilder sb, MatrixCell cell)
	{
		string methodName = NewMethodName(cell);
		string targetType = TargetType(cell);
		string receiverType = ReceiverType(cell.Instance);
		bool isChecked = IsChecked(cell.Variation);

		switch (cell.Method)
		{
			case Method.GetComponent:
				EmitGetComponentBody(sb, methodName, receiverType, targetType, isChecked);
				break;
			case Method.TryGetComponent:
				EmitTryGetComponentBody(sb, methodName, receiverType, targetType, isChecked);
				break;
			case Method.GetComponentInChildren:
				EmitTreeBody(sb, methodName, receiverType, targetType, isChecked, "GetComponentInChildren", cell.AndDisabled);
				break;
			case Method.GetComponentInParent:
				EmitTreeBody(sb, methodName, receiverType, targetType, isChecked, "GetComponentInParent", cell.AndDisabled);
				break;
			default:
				throw new InvalidOperationException();
		}
	}

	// Bare: declare the local, call, return the null-check outside the timed region
	// (or not at all — the caller only wants the return value to keep the JIT from
	// eliding the work). Checked: capture the presence check inside the region.

	private static void EmitGetComponentBody(StringBuilder sb, string methodName, string receiverType, string targetType, bool isChecked)
	{
		sb.AppendLine(Tab1 + "private static int " + methodName + "(" + receiverType + " data, Stopwatch stopwatch)");
		sb.AppendLine(Tab1 + "{");
		if (isChecked)
		{
			sb.AppendLine(Tab2 + "bool isPresent = false;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + targetType + " t = data.GetComponent<" + targetType + ">();");
			sb.AppendLine(Tab2 + "isPresent = t != null;");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return isPresent ? 1 : 0;");
		}
		else
		{
			sb.AppendLine(Tab2 + targetType + " t = default;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + "t = data.GetComponent<" + targetType + ">();");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return t != null ? 1 : 0;");
		}
		sb.AppendLine(Tab1 + "}");
	}

	private static void EmitTryGetComponentBody(StringBuilder sb, string methodName, string receiverType, string targetType, bool isChecked)
	{
		sb.AppendLine(Tab1 + "private static int " + methodName + "(" + receiverType + " data, Stopwatch stopwatch)");
		sb.AppendLine(Tab1 + "{");
		if (isChecked)
		{
			sb.AppendLine(Tab2 + "bool isPresent = false;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + "isPresent = data.TryGetComponent<" + targetType + ">(out " + targetType + " t);");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return isPresent ? 1 : 0;");
		}
		else
		{
			sb.AppendLine(Tab2 + targetType + " t = default;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + "data.TryGetComponent<" + targetType + ">(out t);");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return t != null ? 1 : 0;");
		}
		sb.AppendLine(Tab1 + "}");
	}

	private static void EmitTreeBody(StringBuilder sb, string methodName, string receiverType, string targetType, bool isChecked, string unityCall, bool andDisabled)
	{
		string callArgs = andDisabled ? "(true)" : "()";
		sb.AppendLine(Tab1 + "private static int " + methodName + "(" + receiverType + " data, Stopwatch stopwatch)");
		sb.AppendLine(Tab1 + "{");
		if (isChecked)
		{
			sb.AppendLine(Tab2 + "bool isPresent = false;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + targetType + " found = data." + unityCall + "<" + targetType + ">" + callArgs + ";");
			sb.AppendLine(Tab2 + "isPresent = found != null;");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return isPresent ? 1 : 0;");
		}
		else
		{
			sb.AppendLine(Tab2 + targetType + " found = null;");
			sb.AppendLine(Tab2 + "stopwatch.Start();");
			sb.AppendLine(Tab2 + "found = data." + unityCall + "<" + targetType + ">" + callArgs + ";");
			sb.AppendLine(Tab2 + "stopwatch.Stop();");
			sb.AppendLine();
			sb.AppendLine(Tab2 + "return found != null ? 1 : 0;");
		}
		sb.AppendLine(Tab1 + "}");
	}
}
