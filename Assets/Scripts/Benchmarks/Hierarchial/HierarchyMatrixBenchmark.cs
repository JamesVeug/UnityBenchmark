using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
#endif

public partial class HierarchyMatrixBenchmark : AHierarchyBenchmark<MyMonoBehaviour, MyOtherMonoBehaviour, MyLastMonoBehaviour>
{
	protected override string BenchmarkName    => "HierarchyMatrix";
	protected override string CsvFileName      => "HierarchyMatrixBenchmark.csv";

	// Use the size-pivot layout instead of the base's Strategy pivot: one row per operation,
	// a Time (ms) column per depth, plus the trailing Average Time + Allocated (megabytes)
	// summary columns (matching the loop benchmarks). DepthIsSizeAxis pushes depth into the
	// case name's Size slot so it becomes the pivot's column axis.
	protected override bool PivotStrategyColumns => false;
	protected override bool PivotSizeColumns     => true;
	protected override bool DepthIsSizeAxis      => true;

	protected override BenchmarkCase[] CreateCases()
	{
		base.CreateCases();

		List<BenchmarkCase> benchmarkCases = new List<BenchmarkCase>();
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetPosition, "transform_.getPosition");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLocalPosition, "transform_.getLocalPosition");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetRotation, "transform_.getRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLocalRotation, "transform_.getLocalRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLocalScale, "transform_.getLocalScale");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLossyScale, "transform_.getLossyScale");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetEulerAngles, "transform_.getEulerAngles");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLocalEulerAngles, "transform_.getLocalEulerAngles");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetLocalToWorldMatrix, "transform_.getLocalToWorldMatrix");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_GetWorldToLocalMatrix, "transform_.getWorldToLocalMatrix");
		
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetPosition, "transform_.setPosition");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetLocalPosition, "transform_.setLocalPosition");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetRotation, "transform_.setRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetLocalRotation, "transform_.setLocalRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetEulerAngles, "transform_.setEulerAngles");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetLocalEulerAngles, "transform_.setLocalEulerAngles");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetLocalScale, "transform_.setlocalScale");
		
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetPositionAndRotation, "transform_.SetPositionAndRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_SetLocalPositionAndRotation, "transform_.SetLocalPositionAndRotation");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_RotateSelf, "transform_.RotateSelf");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_RotateWorld, "transform_.RotateWorld");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_TranslateSelf, "transform_.TranslateSelf");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_TranslateWorld, "transform_.TranslateWorld");
		AddCasesPerDepth(benchmarkCases, transforms, Transform_Dot_LookAtWorld, "transform_.LookAtWorld");
		
		return benchmarkCases.ToArray();
	}
	
	private static int Transform_Dot_GetLocalToWorldMatrix(Transform transform, Stopwatch stopwatch)
	{
		Matrix4x4 vector3 = Matrix4x4.identity;
		stopwatch.Start();
		vector3 = transform.localToWorldMatrix;
		stopwatch.Stop();

		return (int)vector3.m00;
	}
	
	private static int Transform_Dot_GetWorldToLocalMatrix(Transform transform, Stopwatch stopwatch)
	{
		Matrix4x4 vector3 = Matrix4x4.identity;
		stopwatch.Start();
		vector3 = transform.worldToLocalMatrix;
		stopwatch.Stop();

		return (int)vector3.m00;
	}

	private static int Transform_Dot_GetPosition(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		vector3 = transform.position;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetLocalPosition(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		vector3 = transform.localPosition;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetLocalScale(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		vector3 = transform.localScale;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetLossyScale(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		vector3 = transform.lossyScale;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetRotation(Transform transform, Stopwatch stopwatch)
	{
		Quaternion vector3 = Quaternion.identity;
		stopwatch.Start();
		vector3 = transform.rotation;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetLocalRotation(Transform transform, Stopwatch stopwatch)
	{
		Quaternion vector3 = Quaternion.identity;
		stopwatch.Start();
		vector3 = transform.localRotation;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetEulerAngles(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		vector3 = transform.eulerAngles;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_GetLocalEulerAngles(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.zero;
		stopwatch.Start();
		vector3 = transform.localEulerAngles;
		stopwatch.Stop();

		return (int)vector3.x;
	}

	private static int Transform_Dot_SetLocalPosition(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		transform.localPosition = vector3;
		stopwatch.Stop();
		transform.localPosition = Vector3.zero;

		return 0;
	}

	private static int Transform_Dot_SetPosition(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		transform.position = vector3;
		stopwatch.Stop();
		transform.position = Vector3.zero;

		return 0;
	}
	
	private static int Transform_Dot_SetEulerAngles(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		transform.eulerAngles = vector3;
		stopwatch.Stop();
		transform.eulerAngles = Vector3.zero;

		return 0;
	}
	
	private static int Transform_Dot_SetLocalEulerAngles(Transform transform, Stopwatch stopwatch)
	{
		Vector3 vector3 = Vector3.one;
		stopwatch.Start();
		transform.localEulerAngles = vector3;
		stopwatch.Stop();
		transform.localEulerAngles = Vector3.zero;

		return 0;
	}

	private static int Transform_Dot_SetLocalRotation(Transform transform, Stopwatch stopwatch)
	{
		Quaternion quaternion = Quaternion.Euler(0, 90, 0);
		stopwatch.Start();
		transform.localRotation = quaternion;
		stopwatch.Stop();
		transform.localRotation = Quaternion.identity;

		return 0;
	}

	private static int Transform_Dot_SetRotation(Transform transform, Stopwatch stopwatch)
	{
		Quaternion quaternion = Quaternion.Euler(0, 90, 0);
		stopwatch.Start();
		transform.rotation = quaternion;
		stopwatch.Stop();
		transform.rotation = Quaternion.identity;

		return 0;
	}

	private static int Transform_Dot_SetLocalScale(Transform transform, Stopwatch stopwatch)
	{
		Vector3 localScale = Vector3.one * 2;
		stopwatch.Start();
		transform.localScale = localScale;
		stopwatch.Stop();
		transform.localScale = Vector3.one;

		return 0;
	}

	private static int Transform_Dot_SetPositionAndRotation(Transform transform, Stopwatch stopwatch)
	{
		Vector3 position = Vector3.one;
		Quaternion quaternion = Quaternion.Euler(0, 90, 0);
		stopwatch.Start();
		transform.SetPositionAndRotation(position, quaternion);
		stopwatch.Stop();
		transform.position = Vector3.zero;
		transform.rotation = Quaternion.identity;

		return 0;
	}
	
	private static int Transform_Dot_SetLocalPositionAndRotation(Transform transform, Stopwatch stopwatch)
	{
		Vector3 position = Vector3.one;
		Quaternion quaternion = Quaternion.Euler(0, 90, 0);
		stopwatch.Start();
		transform.SetLocalPositionAndRotation(position, quaternion);
		stopwatch.Stop();
		transform.position = Vector3.zero;
		transform.rotation = Quaternion.identity;

		return 0;
	}
	
	private static int Transform_Dot_RotateSelf(Transform transform, Stopwatch stopwatch)
	{
		Vector3 axis = Vector3.up;
		stopwatch.Start();
		transform.Rotate(axis, 90, Space.Self);
		stopwatch.Stop();
		transform.position = Vector3.zero;
		transform.rotation = Quaternion.identity;

		return 0;
	}
	
	private static int Transform_Dot_RotateWorld(Transform transform, Stopwatch stopwatch)
	{
		Vector3 axis = Vector3.up;
		stopwatch.Start();
		transform.Rotate(axis, 90, Space.World);
		stopwatch.Stop();
		transform.position = Vector3.zero;
		transform.rotation = Quaternion.identity;

		return 0;
	}
	
	private static int Transform_Dot_TranslateSelf(Transform transform, Stopwatch stopwatch)
	{
		Vector3 axis = Vector3.one;
		stopwatch.Start();
		transform.Translate(axis, Space.Self);
		stopwatch.Stop();
		transform.position = Vector3.zero;
		transform.rotation = Quaternion.identity;

		return 0;
	}
	
	private static int Transform_Dot_TranslateWorld(Transform transform, Stopwatch stopwatch)
	{
		Vector3 axis = Vector3.one;
		stopwatch.Start();
		transform.Translate(axis, Space.World);
		stopwatch.Stop();
		transform.position = Vector3.zero;

		return 0;
	}
	
	private static int Transform_Dot_LookAtWorld(Transform transform, Stopwatch stopwatch)
	{
		Vector3 axis = Vector3.one;
		stopwatch.Start();
		transform.LookAt(axis);
		stopwatch.Stop();
		transform.position = Vector3.zero;

		return 0;
	}
}
