using UnityEngine;

public class HierarchyActivationFullBenchmark : HierarchyActivationBenchmark
{
	protected override string BenchmarkName    => "HierarchyActivationFull";
	protected override string CsvFileName      => "HierarchyActivationFullBenchmark.csv";
	protected override System.Type[] ComponentTypes => MyMonoBehaviourFull.Types;
}
