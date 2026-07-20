using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
#endif

public abstract partial class AHierarchyBenchmark<T,O,L> : BenchmarkBase
	where T : Component
	where O : Component
	where L : Component
{
	protected virtual int GameObjectDepth => 40;
	protected virtual int ComponentsPerGameObject => 2;
	
	// The family this benchmark adds to each GameObject. Each family exposes its full type set
	// (head + variants 2..20) as a static field on its head class, so this defaults to the plain
	// MonoBehaviour set; the Behaviour / Full benchmarks override it with MyBehaviour.Types /
	// MyMonoBehaviourFull.Types.
	protected virtual Type[] ComponentTypes => MyMonoBehaviour.Types;

	// Strategy here is the 0..15 hierarchy depth, an ordered axis worth charting on
	// the X-axis, so results are written in the pivoted (wide) layout: one row per
	// operation (e.g. Hierarchy_gameObject_enable) with a column per depth.
	protected override bool PivotStrategyColumns => true;

	// When true, the depth axis is emitted as the case name's Size segment (parts[3])
	// instead of the Strategy segment (parts[2]). This lets a derived benchmark opt into
	// the size-pivot layout (one row per operation, a column per depth, plus the trailing
	// Average Time + Allocated summary columns) rather than the Strategy pivot above.
	// Defaults false, keeping depth in the Strategy slot for the Strategy pivot the other
	// hierarchy benchmarks use.
	protected virtual bool DepthIsSizeAxis => false;

	protected GameObject[] gos;
	protected Transform[] transforms;
	protected T[] myMonoBehaviours;

	public override void RunBenchmarkEditor()
	{
#if UNITY_EDITOR
		if (!EditorApplication.isPlaying)
		{
			UnityEngine.Debug.LogError("Cannot run benchmark in editor");
			return;
		}
#endif
		base.RunBenchmarkEditor();
	}
	
	protected override BenchmarkCase[] CreateCases()
	{
		gos = BuildStructData();
		transforms = gos.Select(a=>a.transform).ToArray();

		myMonoBehaviours = new T[gos.Length];
		if (ComponentsPerGameObject > 0)
		{
			for (int i = 0; i < gos.Length; i++)
			{
				GameObject go = gos[i];
				for (int c = 0; c < ComponentsPerGameObject; c++)
				{
					int componentIndex = c % ComponentTypes.Length;
					go.AddComponent(ComponentTypes[componentIndex]);
				}

				// Cache the family head once. myMonoBehaviours is only non-null for the default
				// MyMonoBehaviour family (HierarchyGetComponentBenchmark needs its typed members);
				// headBehaviours is the family-generic handle the activation benchmark toggles
				// (MyMonoBehaviour / MyBehaviour / MyMonoBehaviourFull heads are all Behaviours).
				Component head = go.GetComponent(ComponentTypes[0]);
				myMonoBehaviours[i] = head as T;
			}
		}

		return null;
	}

	protected override void PostCreatedCases()
	{
		// First 10 GameObjects are active and Components are active
		if (ComponentsPerGameObject > 0)
		{
			gos[0].AddComponent<O>();
			gos[(GameObjectDepth / 2) - 1].AddComponent<L>();

			gos[GameObjectDepth / 2].AddComponent<O>();
			gos[^1].AddComponent<L>();
		}
	}

	override protected void TeardownCases()
	{
		base.TeardownCases();

		if (gos != null)
		{
			for (int i = 0; i < gos.Length; i++)
			{
				Destroy(gos[i]);
			}
		}
	}

	private GameObject[] BuildStructData()
	{
		GameObject[] data = new GameObject[GameObjectDepth];
		for (int i = 0; i < GameObjectDepth; i++)
		{
			data[i] = new GameObject();
			data[i].name = "GO_" + (i+1);
			if (i < GameObjectDepth / 2)
			{
				// Depth
				if (i > 0)
				{
					data[i].transform.SetParent(data[i-1].transform);
				}
			}
			else
			{
				if (i > GameObjectDepth / 2)
				{
					data[i].transform.SetParent(data[GameObjectDepth/2].transform);
				}
			}
		}

		return data;
	}

	public void AddCasesPerDepth<C>(List<BenchmarkCase> cases, C[] collection, Func<C, Stopwatch, int> callback, string benchmarkName)
	{
		// benchmarkName is "{type}_{workload}". The depth (i+1) is appended as the trailing
		// case-name segment. By default it lands in the Strategy slot (parts[2]) for the
		// Strategy pivot; when DepthIsSizeAxis is set an empty Strategy segment is inserted
		// so depth lands in the Size slot (parts[3]) for the size-pivot layout instead.
		string depthSeparator = DepthIsSizeAxis ? "__" : "_";
		for (int i = 0; i < GameObjectDepth; i++)
		{
			int index = i;
			C transform1 = collection[index];
			cases.Add(new BenchmarkCase(benchmarkName + depthSeparator + (i+1),
				run:stopwatch => callback(transform1, stopwatch)
			));
		}
	}
}
