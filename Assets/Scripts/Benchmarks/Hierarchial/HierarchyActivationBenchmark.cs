using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
#endif

public partial class HierarchyActivationBenchmark : AHierarchyBenchmark<MyMonoBehaviour, MyOtherMonoBehaviour, MyLastMonoBehaviour>
{
	protected override string BenchmarkName    => "HierarchyActivation";
	protected override string CsvFileName      => "HierarchyActivationBenchmark.csv";

	protected override BenchmarkCase[] CreateCases()
	{
		base.CreateCases();

		List<BenchmarkCase> cases = new List<BenchmarkCase>();
		AddCasesPerDepth(cases, gos, GameObject_Disable, "gameObject_disable");
		AddCasesPerDepth(cases, gos, GameObject_DisableAgain, "gameObject_disableAgain");
		AddCasesPerDepth(cases, gos, GameObject_DisableAgainChecked, "gameObject_disableAgainChecked");
		AddCasesPerDepth(cases, gos, GameObject_Enable, "gameObject_enable");
		AddCasesPerDepth(cases, gos, GameObject_EnableAgain, "gameObject_enableAgain");
		AddCasesPerDepth(cases, gos, GameObject_EnableAgainChecked, "gameObject_enableAgainChecked");
		if (ComponentsPerGameObject > 0)
		{
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Disable, "monoBehaviour_disable");
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_DisableAgain, "monoBehaviour_disableAgain");
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_DisableAgainChecked, "monoBehaviour_disableAgainChecked");
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_Enable, "monoBehaviour_enable");
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_EnableAgain, "monoBehaviour_enableAgain");
			AddCasesPerDepth(cases, myMonoBehaviours, MonoBehaviour_EnableAgainChecked, "monoBehaviour_enableAgainCheckedn");
		}

		return cases.ToArray();
	}

	private static int GameObject_Enable(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(false);
		stopwatch.Start();
		gameObject.SetActive(true);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int GameObject_EnableAgain(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(true);
		stopwatch.Start();
		gameObject.SetActive(true);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int GameObject_EnableAgainChecked(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(true);
		stopwatch.Start();
		if(!gameObject.activeSelf)
			gameObject.SetActive(true);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int GameObject_Disable(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(true);
		stopwatch.Start();
		gameObject.SetActive(false);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int GameObject_DisableAgain(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(false);
		stopwatch.Start();
		gameObject.SetActive(false);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int GameObject_DisableAgainChecked(GameObject gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.activeSelf;
		gameObject.SetActive(false);
		stopwatch.Start();
		if(gameObject.activeSelf)
			gameObject.SetActive(false);
		stopwatch.Stop();
		gameObject.SetActive(wasActive);

		return 1;
	}

	private static int MonoBehaviour_Enable(Behaviour gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.enabled;
		gameObject.enabled = false;
		stopwatch.Start();
		gameObject.enabled = true;
		stopwatch.Stop();
		gameObject.enabled = wasActive;

		return 1;
	}

	private static int MonoBehaviour_EnableAgain(Behaviour gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.enabled;
		gameObject.enabled = true;
		stopwatch.Start();
		gameObject.enabled = true;
		stopwatch.Stop();
		gameObject.enabled = wasActive;

		return 1;
	}

	private static int MonoBehaviour_EnableAgainChecked(Behaviour component, Stopwatch stopwatch)
	{
		bool wasActive = component.enabled;
		component.enabled = true;
		stopwatch.Start();
		if(!component.enabled)
			component.enabled = true;
		stopwatch.Stop();
		component.enabled = wasActive;

		return 1;
	}

	private static int MonoBehaviour_Disable(Behaviour gameObject, Stopwatch stopwatch)
	{
		bool wasActive = gameObject.enabled;
		gameObject.enabled = true;
		stopwatch.Start();
		gameObject.enabled = false;
		stopwatch.Stop();
		gameObject.enabled = wasActive;

		return 1;
	}

	private static int MonoBehaviour_DisableAgain(Behaviour component, Stopwatch stopwatch)
	{
		bool wasActive = component.enabled;
		component.enabled = false;
		stopwatch.Start();
		component.enabled = false;
		stopwatch.Stop();
		component.enabled = wasActive;

		return 1;
	}

	private static int MonoBehaviour_DisableAgainChecked(Behaviour component, Stopwatch stopwatch)
	{
		bool wasActive = component.enabled;
		component.enabled = false;
		stopwatch.Start();
		if(component.enabled)
			component.enabled = false;
		stopwatch.Stop();
		component.enabled = wasActive;

		return 1;
	}
}
