using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Code generator for the hierarchy-activation benchmark component families.
///
/// One spec table (<see cref="s_families"/>) is the single source of truth: editing a
/// family's range, base type or message set — then re-running the generator — rewrites
/// every script in that family at once. Run it via
/// <c>Tools ▸ Benchmarks ▸ Generate Hierarchy Components</c>, or headlessly in the build
/// matrix with <c>-executeMethod HierarchyComponentGenerator.Generate</c>.
///
/// Three families are emitted into <see cref="k_outputDir"/>:
///   - MyMonoBehaviour2..20       : empty <see cref="MonoBehaviour"/> subclasses (no messages).
///   - MyBehaviour..MyBehaviour20 : <see cref="MonoBehaviour"/> subclasses — index 1 (MyBehaviour)
///                                  mirrors MyMonoBehaviour's cached fields + Awake; 2..20 empty.
///   - MyMonoBehaviourFull..20    : MonoBehaviour subclasses — index 1 (MyMonoBehaviourFull)
///                                  mirrors MyMonoBehaviour; 2..20 implement the Unity messages.
///
/// Index 1 of every family is the "head" variant that mirrors the hand-written
/// <c>MyMonoBehaviour</c> (the cached-reference fields plus the Awake that populates them), so
/// the only benchmarked variable across heads is the base type / message set. The empty-
/// MonoBehaviour family is the one exception: its head IS the hand-written MyMonoBehaviour, so
/// that family starts at index 2 and the generator never overwrites it.
/// </summary>
public static class HierarchyComponentGenerator
{
	// The components live alongside the hand-written ones the benchmarks already reference.
	private const string k_outputDir = "Assets/Scripts/Benchmarks/Hierarchial/Components";

	private const string Tab = "\t";

	[MenuItem("Benchmarks/Generate Hierarchy Components")]
	public static void Generate()
	{
		Directory.CreateDirectory(k_outputDir);

		int count = 0;
		foreach (Family family in s_families)
			count += EmitFamily(family);

		AssetDatabase.Refresh();
		Debug.Log($"[HierarchyComponentGenerator] done: {count} file(s) across {s_families.Length} families.");
	}

	// -------------------------------------------------------------------------
	// Spec model
	// -------------------------------------------------------------------------

	/// <summary>
	/// One family of generated components: a contiguous index range sharing a base type and
	/// (optionally) a fixed set of Unity message stubs.
	/// </summary>
	private sealed class Family
	{
		public string Label;        // log label
		public string Prefix;       // class-name prefix, e.g. "MyMonoBehaviour"
		public int First;           // first index (inclusive)
		public int Last;            // last index (inclusive)
		public string BaseType;     // "MonoBehaviour" / "Component"
		public string[] Messages;   // empty-bodied Unity message stubs; null => empty body

		// Index 1 drops the numeric suffix ("MyBehaviour"); every other index appends it
		// ("MyBehaviour2"). Matches the existing MyMonoBehaviour / MyMonoBehaviour2 naming.
		public string ClassName(int index)
		{
			return index == 1 ? Prefix : Prefix + index;
		}
	}

	// The common Unity messages a MonoBehaviour can receive, at the widest practical set.
	// Empty bodies — the benchmark measures the per-message registration/dispatch overhead,
	// not any work inside them. Private on purpose: Unity binds messages by reflection, so
	// they do not need to be public.
	private static readonly string[] s_fullMessages =
	{
		"private void Awake() { }",
		"private void OnEnable() { }",
		"private void OnDisable() { }",
		"private void OnDestroy() { }",
		"private void Start() { }",
		// "private void FixedUpdate() { }",
		// "private void Update() { }",
		// "private void LateUpdate() { }",
		// "private void OnTransformChildrenChanged() { }",
		// "private void OnTransformParentChanged() { }",
	};

	private static readonly Family[] s_families =
	{
		// Empty MonoBehaviours. Index 1 (MyMonoBehaviour) is the hand-written cached variant
		// and is intentionally excluded so the generator never overwrites it.
		new Family
		{
			Label    = "Empty MonoBehaviour",
			Prefix   = "MyMonoBehaviour",
			First    = 2,
			Last     = 20,
			BaseType = "MonoBehaviour",
			Messages = null,
		},

		// Empty MonoBehaviours under a distinct name: MyBehaviour .. MyBehaviour20. A raw
		// Component cannot be AddComponent'd at runtime (Unity only attaches MonoBehaviour
		// scripts), so this family derives from MonoBehaviour to stay attachable; index 1 is the
		// cached head, 2..20 are empty (no messages).
		// new Family
		// {
		// 	Label    = "Empty Behaviour",
		// 	Prefix   = "MyBehaviour",
		// 	First    = 1,
		// 	Last     = 20,
		// 	BaseType = "Behaviour",
		// 	Messages = null,
		// },

		// MonoBehaviours with the Unity message stubs: MyMonoBehaviourFull .. MyMonoBehaviourFull20.
		// Index 1 (MyMonoBehaviourFull) is the head that mirrors MyMonoBehaviour; 2..20 get the
		// message set, so this family starts at index 1.
		new Family
		{
			Label    = "Full MonoBehaviour",
			Prefix   = "MyMonoBehaviourFull",
			First    = 1,
			Last     = 20,
			BaseType = "MonoBehaviour",
			Messages = s_fullMessages,
		},
	};

	// -------------------------------------------------------------------------
	// Emitter
	// -------------------------------------------------------------------------

	private static int EmitFamily(Family family)
	{
		int count = 0;
		for (int i = family.First; i <= family.Last; i++)
		{
			string className = family.ClassName(i);
			string source = Emit(family, className, i);
			string path = Path.Combine(k_outputDir, className + ".cs");
			File.WriteAllText(path, source);
			count++;
		}

		Debug.Log($"[HierarchyComponentGenerator] {family.Label}: wrote {count} file(s).");
		return count;
	}

	private static string Emit(Family family, string className, int index)
	{
		var sb = new StringBuilder();

		sb.AppendLine("// <auto-generated>");
		sb.AppendLine("//   Generated by Assets/Editor/HierarchyComponentGenerator.cs. Do not edit by hand —");
		sb.AppendLine("//   change the spec in the generator and re-run Tools > Benchmarks > Generate Hierarchy Components.");
		sb.AppendLine("// </auto-generated>");
		sb.AppendLine("using UnityEngine;");
		sb.AppendLine();
		sb.AppendLine($"public class {className} : {family.BaseType}" + (index == 1 ? ", ICustomComponent" : ""));
		sb.AppendLine("{");

		string[] body = BodyLines(family, index);
		if (body == null)
		{
			// Empty body — one blank line between the braces, matching the hand-written files.
			sb.AppendLine();
		}
		else
		{
			foreach (string line in body)
				sb.AppendLine(line.Length == 0 ? "" : $"{Tab}{line}");
		}

		sb.AppendLine("}");
		return sb.ToString();
	}

	// Index 1 is the head variant mirroring MyMonoBehaviour (cached fields + Awake); every other
	// index uses the family's own body — the message stubs, or null for an empty body.
	private static string[] BodyLines(Family family, int index)
	{
		return index == 1 ? HeadBody(family) : family.Messages;
	}

	// The "head" body that mirrors the hand-written MyMonoBehaviour. It carries:
	//   - a static Types lookup of every type in the family (head + variants 2..Last), so a
	//     benchmark references e.g. MyBehaviour.Types instead of maintaining its own array;
	//   - the cached-reference fields + Awake, with the cached field family-relative (it caches
	//     the family's own index-2 member, e.g. MyBehaviour -> MyBehaviour2), so the head stays
	//     structurally identical to MyMonoBehaviour while referencing its own family's type.
	private static string[] HeadBody(Family family)
	{
		string cachedType = family.ClassName(2);

		var lines = new List<string>();

		lines.Add("public static readonly System.Type[] Types = new System.Type[]");
		lines.Add("{");
		for (int i = 1; i <= family.Last; i++)
			lines.Add($"\ttypeof({family.ClassName(i)}),");
		lines.Add("};");
		lines.Add("");

		lines.Add("public GameObject CachedGameObject { get; set; }");
		lines.Add("public Transform CachedTransform { get; set; }");
		lines.Add("public int CachedInstanceID { get; set; }");
		
		lines.Add("#if UNITY_6000_0_OR_NEWER");
		lines.Add("public EntityId CachedEntityID { get; set; }");
		lines.Add("#endif");
		lines.Add("");
		lines.Add("private void Awake()");
		lines.Add("{");
		lines.Add("\tCachedGameObject = gameObject;");
		lines.Add("\tCachedTransform = transform;");
		lines.Add("#if !UNITY_6000_7_OR_NEWER");
		lines.Add("\tCachedInstanceID = this.GetInstanceID();");
		lines.Add("#endif");
		lines.Add("#if UNITY_6000_0_OR_NEWER");
		lines.Add("\tCachedEntityID = this.GetEntityId();");
		lines.Add("#endif");
		lines.Add("}");

		return lines.ToArray();
	}
}
