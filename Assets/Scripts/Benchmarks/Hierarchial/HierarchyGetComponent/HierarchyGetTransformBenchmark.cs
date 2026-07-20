using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

public class HierarchyGetTransformBenchmark : AHierarchyBenchmark<MyMonoBehaviour, MyOtherMonoBehaviour, MyLastMonoBehaviour>
{
	protected override string BenchmarkName    => "HierarchyGetTransform";
	protected override string CsvFileName      => "HierarchyGetTransformBenchmark.csv";
	protected override int ComponentsPerGameObject => 1;

	// Use the size-pivot layout instead of the base's Strategy pivot: one row per
	// operation, a Time (ms) column per depth, plus the trailing Average Time +
	// Allocated (megabytes) summary columns (matching the loop benchmarks).
	// DepthIsSizeAxis pushes depth into the case name's Size slot so it becomes the
	// pivot's column axis.
	protected override bool PivotStrategyColumns => false;
	protected override bool PivotSizeColumns     => true;
	protected override bool DepthIsSizeAxis      => true;

	protected override BenchmarkCase[] CreateCases()
	{
		base.CreateCases();

		List<BenchmarkCase> cases = new List<BenchmarkCase>();

		// Transform
		#if !UNITY_6000_7_OR_NEWER
		AddCasesPerDepth(cases, transforms, Transform_Dot_InstanceID, "transform_.GetInstanceID()");
		#endif
		#if UNITY_6000_0_OR_NEWER
		AddCasesPerDepth(cases, transforms, Transform_Dot_EntityID, "transform_.GetEntityID()");
		#endif
		AddCasesPerDepth(cases, transforms, Transform_Dot_Parent, "transform_.parent");
		AddCasesPerDepth(cases, transforms, Transform_Dot_Root, "transform_.root");
		AddCasesPerDepth(cases, transforms, Transform_Dot_ChildrenForeach, "transform_.childrenForeach");
		AddCasesPerDepth(cases, transforms, Transform_Dot_ChildrenFor, "transform_.childrenFor");

		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Dot_GameObject, $"Behaviour_.gameObject");
		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Dot_Transform, $"Behaviour_.transform");
		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Cached_Transform, $"Behaviour_.cachedTransform");
		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Cached_GameObject, $"Behaviour_.cachedGameObject");
#if !UNITY_6000_7_OR_NEWER
		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Cached_InstanceID, $"Behaviour_.cachedInstanceID");
#endif
#if UNITY_6000_0_OR_NEWER
		AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Cached_EntityID, $"Behaviour_.cachedEntityID");
#endif
		
		// GameObject
		#if !UNITY_6000_7_OR_NEWER
		AddCasesPerDepth(cases, gos, GameObject_Dot_InstanceID, "gameobject_.GetInstanceID()");
		#endif
		#if UNITY_6000_0_OR_NEWER
		AddCasesPerDepth(cases, gos, GameObject_Dot_EntityID, "gameobject_.GetEntityID()");
		#endif
		AddCasesPerDepth(cases, gos, GameObject_Dot_Transform, "gameobject_.transform");
		AddCasesPerDepth(cases, gos, GameObject_GetComponent_Transform, "gameobject_.getComponent<Transform>");
		AddCasesPerDepth(cases, gos, GameObject_GetComponentNullCheck_Transform, "gameobject_.getComponentNullCheck<Transform>");
		AddCasesPerDepth(cases, gos, GameObject_TryGetComponent_Transform, "gameobject_.tryGetComponent<Transform>");

		return cases.ToArray();
	}
	
	private static int MonoBehaviour_Dot_Transform(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		Transform vector3;
		stopwatch.Start();
		vector3 = data.transform;
		stopwatch.Stop();

		return vector3 != null ? 1 : 0;
	}

	private static int MonoBehaviour_Dot_GameObject(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		bool active = false;
		stopwatch.Start();
		GameObject t = data.gameObject;
		stopwatch.Stop();
		active = t.activeSelf;

		return active ? 0 : 1;
	}

	private static int MonoBehaviour_Cached_Transform(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		Transform t = null;
		stopwatch.Start();
		t = data.CachedTransform;
		stopwatch.Stop();

		return t != null ? 1 : 0;
	}

	private static int MonoBehaviour_Cached_GameObject(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		GameObject t = null;
		stopwatch.Start();
		t = data.CachedGameObject;
		stopwatch.Stop();

		return t != null ? 1 : 0;
	}

	private static int MonoBehaviour_Cached_InstanceID(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		int instanceID = data.CachedInstanceID;
		stopwatch.Stop();

		return instanceID;
	}

#if UNITY_6000_0_OR_NEWER
	private static int MonoBehaviour_Cached_EntityID(MyMonoBehaviour data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		EntityId instanceID = data.CachedEntityID;
		stopwatch.Stop();

		return instanceID.GetHashCode();
	}
#endif

	private int Transform_Dot_ChildrenForeach(Transform parent, Stopwatch stopwatch)
	{
		int active = 0;
		stopwatch.Start();
		foreach (Transform child in parent)
		{
			active += child != null ? 1 : 0;
		}
		stopwatch.Stop();
		return active;
	}
	
	private int Transform_Dot_ChildrenFor(Transform parent, Stopwatch stopwatch)
	{
		int active = 0;
		stopwatch.Start();
		for (int i = 0; i < parent.childCount; i++)
		{
			active += parent.GetChild(i) != null ? 1 : 0;
		}
		stopwatch.Stop();
		return active;
	}

	private static int GameObject_GetComponent_Transform(GameObject data, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		Transform t = data.GetComponent<Transform>();
		stopwatch.Stop();
		vector3 = t.localPosition;

		return (int)vector3.x;
	}

	private static int GameObject_GetComponentNullCheck_Transform(GameObject data, Stopwatch stopwatch)
	{
		bool isActive = false;
		stopwatch.Start();
		Transform t = data.GetComponent<Transform>();
		isActive = t != null;
		stopwatch.Stop();

		return isActive ? 1 : 0;
	}

	private static int GameObject_TryGetComponent_Transform(GameObject data, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		data.TryGetComponent<Transform>(out Transform t);
		stopwatch.Stop();
		vector3 = t.localPosition;

		return (int)vector3.x;
	}

	private static int GameObject_Dot_Transform(GameObject data, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		Transform t = data.transform;
		stopwatch.Stop();
		vector3 = t.localPosition;

		return (int)vector3.x;
	}

	private static int Transform_Dot_Parent(Transform data, Stopwatch stopwatch)
	{
		bool active = false;
		stopwatch.Start();
		Transform t = data.parent;
		stopwatch.Stop();
		active = t != null;

		return active ? 0 : 1;
	}

	private static int Transform_Dot_Root(Transform data, Stopwatch stopwatch)
	{
		bool active = false;
		stopwatch.Start();
		Transform t = data.root;
		stopwatch.Stop();
		active = t != null;

		return active ? 0 : 1;
	}

	#if !UNITY_6000_7_OR_NEWER
	private static int Transform_Dot_InstanceID(Transform data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		int t = data.GetInstanceID();
		stopwatch.Stop();
		return t;
	}
	#endif

	#if UNITY_6000_0_OR_NEWER
	private static int Transform_Dot_EntityID(Transform data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		var t = data.GetEntityId();
		stopwatch.Stop();
		return t.GetHashCode();
	}
	#endif

	#if !UNITY_6000_7_OR_NEWER
	private static int GameObject_Dot_InstanceID(GameObject data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		int t = data.GetInstanceID();
		stopwatch.Stop();
		return t;
	}
	#endif

	#if UNITY_6000_0_OR_NEWER
	private static int GameObject_Dot_EntityID(GameObject data, Stopwatch stopwatch)
	{
		stopwatch.Start();
		var t = data.GetEntityId();
		stopwatch.Stop();
		return t.GetHashCode();
	}
	#endif
}
