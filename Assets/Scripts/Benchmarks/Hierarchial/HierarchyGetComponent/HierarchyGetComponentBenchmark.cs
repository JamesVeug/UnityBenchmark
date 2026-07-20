using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
#endif

public partial class HierarchyGetComponentBenchmark : AHierarchyGetBaseBenchmark<MyMonoBehaviour, MyOtherMonoBehaviour, MyLastMonoBehaviour>
{
	protected override Type[] ComponentTypes => MyMonoBehaviour.Types;
}
