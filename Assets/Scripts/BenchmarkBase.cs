using System;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Reusable base for micro-benchmark MonoBehaviours.
///
/// It owns everything that is identical across benchmarks — warmup, the
/// best-of-N timed runs that filter OS scheduling noise, ratio-vs-baseline
/// maths, CSV export (one file per benchmark), the on-screen readout, and the
/// headless <c>-benchmarkQuit</c> exit used by the build matrix. A concrete
/// benchmark only supplies:
///
///   <see cref="BenchmarkName"/>   label written to the CSV / log.
///   <see cref="CsvFileName"/>     the benchmark's own results file.
///   <see cref="CreateCases"/>     the named workloads to compare.
///
/// Each <see cref="BenchmarkCase"/> body performs a SINGLE pass of the work and
/// times it via the <see cref="Stopwatch"/> handed to it — it Starts the watch
/// immediately before the work and Stops it immediately after. Measure owns the
/// repeat loop, invoking the body <c>iterations</c> times and reusing one Stopwatch
/// across every pass; because the watch is only ever resumed inside the body, its
/// accumulated ticks are the sum of the timed regions alone. Per-pass delegate-call
/// overhead — and anything done in the untimed gap between passes (e.g. a cache
/// flush) — therefore stay out of the measurement.
///
/// Run in a player build — Mono standalone JIT behaviour differs from the Editor.
/// </summary>
public abstract class BenchmarkBase : MonoBehaviour
{
	[Header("Benchmark Settings")]
	[SerializeField] private int m_iterations = 10_000;
	[SerializeField] private int m_warmupIterations = 5_000;
	[SerializeField] private bool m_runOnStart = true;

	// Best of k_runs per case to filter OS scheduling noise.
	private const int k_runs = 5;

	// Accumulated across every case so the JIT cannot prove the work is dead
	// and elide it. Static to match the property-inlining benchmark's pattern.
	protected static double s_sink;

	private CaseResult[] m_results;
	private bool m_running;

	// -------------------------------------------------------------------------
	// Derived-class contract
	// -------------------------------------------------------------------------

	/// <summary>Human-readable benchmark name, written to the CSV and log.</summary>
	protected abstract string BenchmarkName { get; }

	/// <summary>
	/// File name (not full path) this benchmark appends its results to, under
	/// Application.persistentDataPath.
	/// </summary>
	protected abstract string CsvFileName { get; }

	/// <summary>
	/// Builds the workloads to compare. Called once per <see cref="RunBenchmark"/>
	/// so any test data is freshly allocated. Order is preserved in the output.
	/// </summary>
	protected abstract BenchmarkCase[] CreateCases();

	protected virtual void PostCreatedCases()
	{
	}

	/// <summary>
	/// Name of the case used as the 1.00x ratio baseline. When null (default)
	/// the first case is the baseline.
	/// </summary>
	protected virtual string BaselineCaseName => null;

	/// <summary>
	/// Collection type this benchmark exercises, written to the CSV's
	/// "Collection Type" column (e.g. "Array&lt;T&gt;", "List&lt;T&gt;").
	/// Defaults to <see cref="BenchmarkName"/> for benchmarks that are not
	/// collection-specific.
	/// </summary>
	protected virtual string CollectionType => BenchmarkName;

	/// <summary>
	/// When true, results are written in the pivoted (wide) layout — one row per
	/// (Type, Workload) operation with each Strategy value as its own column —
	/// instead of the default long/tidy format. Suited to benchmarks whose Strategy
	/// is an ordered axis worth charting on the X-axis (e.g. the Hierarchy
	/// benchmark's 0..15 depth). See <see cref="BenchmarkCsvWriter.WritePivoted"/>.
	/// </summary>
	protected virtual bool PivotStrategyColumns => false;

	/// <summary>
	/// When true, results are written in the size-pivoted (wide) layout — one row per
	/// (Type, Workload, Strategy) series with each Size value as its own column and
	/// Time (ms) as the cell — instead of the default long/tidy format. Suited to
	/// benchmarks that sweep a collection-size axis (the loop benchmarks), so each row
	/// is a single scaling curve charted across the size columns. Ignored when
	/// <see cref="PivotStrategyColumns"/> is also set (Strategy pivot takes precedence).
	/// See <see cref="BenchmarkCsvWriter.WritePivotedBySize"/>.
	/// </summary>
	protected virtual bool PivotSizeColumns => false;

	/// <summary>
	/// When true, results are written one row per (Type, Workload, Strategy) case — no
	/// pivoting — each carrying its own Time (ms) and Allocated (megabytes), plus a
	/// Label uniquely identifying it, instead of the default long/tidy format. Suited to
	/// benchmarks whose Strategy is a small set of named alternatives to compare
	/// directly (e.g. this project's Reflection benchmark: direct vs reflectionWorst vs
	/// reflectionBest) rather than an axis worth charting as columns — see
	/// <see cref="PivotStrategyColumns"/> for that case, which takes precedence when
	/// both are set. Also ignored when <see cref="PivotSizeColumns"/> is set (checked
	/// before this). See <see cref="BenchmarkCsvWriter.WriteLabeled"/>.
	/// </summary>
	protected virtual bool PivotStrategyRows => false;

	// -------------------------------------------------------------------------
	// Case definition
	// -------------------------------------------------------------------------

	/// <summary>
	/// A single named workload. <see cref="Run"/> performs ONE pass of the work,
	/// timing it via the supplied <see cref="Stopwatch"/> (Start before the work,
	/// Stop after), and returns an accumulated value to keep alive. The harness
	/// (Measure) drives the repeat count.
	/// </summary>
	public sealed class BenchmarkCase
	{
		public readonly string Name;
		public readonly Func<Stopwatch, double> Run;
		public readonly Action Setup;
		public readonly Action Teardown;

		public BenchmarkCase(string name, Func<Stopwatch, double> run, Action setup=null, Action teardown=null)
		{
			Name = name;
			Run  = run;
			Setup = setup;
			Teardown = teardown;
		}
	}

	protected readonly struct CaseResult
	{
		public readonly string Name;
		public readonly double TimeMs;
		public readonly double Ratio;
		public readonly long   AllocatedBytes;

		public CaseResult(string name, double timeMs, double ratio, long allocatedBytes)
		{
			Name           = name;
			TimeMs         = timeMs;
			Ratio          = ratio;
			AllocatedBytes = allocatedBytes;
		}
	}

	// -------------------------------------------------------------------------
	// Lifecycle
	// -------------------------------------------------------------------------

	// Set once the completion sentinel has been written, so that with several
	// benchmark behaviours in the scene only the first quit handler writes it.
	private static bool s_sentinelWritten;

	private void Start()
	{
		if (m_runOnStart && enabled && gameObject.activeInHierarchy)
			RunBenchmark();
	}

	// On Android the harness can't see a "process exited 0" — it launches the
	// player via `adb am start` and polls for a sentinel file instead. Every
	// benchmark runs synchronously in its Start() before the end-of-frame quit
	// requested by RunBenchmark takes effect, so by the time OnApplicationQuit
	// fires all benchmarks have already written their CSVs; writing the sentinel
	// here therefore signals "the whole run finished", not just this one benchmark.
	// Desktop is unaffected: it keys off the exit code and never reaches this
	// branch (guarded on RuntimePlatform.Android).
	private void OnApplicationQuit()
	{
		if (s_sentinelWritten)
			return;

		if (Application.platform == RuntimePlatform.Android &&
		    BenchmarkArgs.HasFlag("-benchmarkQuit"))
		{
			s_sentinelWritten = true;
			BenchmarkCsvWriter.WriteDoneSentinel();
		}
	}

	[ContextMenu("Run Benchmark")]
	public virtual void RunBenchmarkEditor()
	{
		RunBenchmark();
	}
	
	public void RunBenchmark()
	{
		if (m_running)
			return;

		m_running = true;

		BenchmarkCase[] cases = null;
		try
		{
			cases = CreateCases();
			PostCreatedCases();
			if (cases == null || cases.Length == 0)
			{
				UnityEngine.Debug.LogWarning($"[{BenchmarkName}] No cases to run.");
				return;
			}

			if (!Application.isEditor)
			{
				Warmup(cases, m_warmupIterations);
			}

			long[] ticks = new long[cases.Length];
			long[] allocations = new long[cases.Length];
			for (int i = 0; i < cases.Length; i++)
				ticks[i] = Measure(cases[i], m_iterations, out allocations[i]);

			m_results = BuildResults(cases, ticks, allocations);
		}
		finally
		{
			m_running = false;
			if (cases != null)
			{
				TeardownCases();
			}
		}

		UnityEngine.Debug.Log($"[{BenchmarkName}]\n{FormatResults(m_results)}");
		// if (!Application.isEditor)
		{
			if (PivotStrategyColumns)
				BenchmarkCsvWriter.WritePivoted(CsvFileName, CollectionType, ToCsvRows(m_results));
			else if (PivotSizeColumns)
				BenchmarkCsvWriter.WritePivotedBySize(CsvFileName, CollectionType, ToCsvRows(m_results));
			else if (PivotStrategyRows)
				BenchmarkCsvWriter.WriteLabeled(CsvFileName, CollectionType, ToCsvRows(m_results));
			else
				BenchmarkCsvWriter.Write(CsvFileName, CollectionType, ToCsvRows(m_results));
		}

		// Headless matrix runs (run_benchmark_matrix.ps1) pass -benchmarkQuit so
		// the player exits once the CSV is written and the harness can move to the
		// next build. On desktop the flag comes from the command line; on Android it
		// comes from the launch intent extras — BenchmarkArgs hides that difference.
		// Guarded on !isEditor so the normal in-editor / GUI flow is untouched.
		if (!Application.isEditor && BenchmarkArgs.HasFlag("-benchmarkQuit"))
		{
			Application.Quit();
		}
	}

	protected virtual void TeardownCases()
	{
		
	}

	// -------------------------------------------------------------------------
	// Measurement
	// -------------------------------------------------------------------------

	private static long Measure(BenchmarkCase benchmarkCase, int iterations, out long allocatedBytes)
	{
		// The case body now times a SINGLE pass via the Stopwatch passed to it (it
		// Starts the watch immediately before the work and Stops it immediately after),
		// so this method owns the pass loop. One Stopwatch is reused across every pass
		// in a run and only ever resumed inside the body, so its accumulated
		// ElapsedTicks is the sum of the timed regions alone — per-pass delegate-call
		// overhead, and anything done in the untimed gap between passes, stay out of it.
		Stopwatch stopwatch = new Stopwatch();

		// Allocation is measured in its own untimed pass, with the GC suspended, so
		// neither the GC-control calls nor the heap reads land inside the timed region.
		// It runs the full iteration count, so the figure matches the workload the timed
		// runs measure; the Stopwatch the body drives here is discarded.
		if (!Application.isEditor)
		{
			if (benchmarkCase.Setup != null)
			{
				benchmarkCase.Setup();
			}

			allocatedBytes = AllocationMeasurement.Measure(() =>
				{
					for (int i = 0; i < iterations; i++)
						s_sink += benchmarkCase.Run(stopwatch);
				}
			);
			if (benchmarkCase.Teardown != null)
			{
				benchmarkCase.Teardown();
			}
		}
		else
		{
			allocatedBytes = 0;
		}

		long best = long.MaxValue;
		for (int run = 0; run < k_runs; run++)
		{
			if (benchmarkCase.Setup != null)
			{
				benchmarkCase.Setup();
			}

			stopwatch.Reset();
			CacheFlusher.Flush();
			for (int i = 0; i < iterations; i++)
			{
				s_sink += benchmarkCase.Run(stopwatch);
			}

			if (benchmarkCase.Teardown != null)
			{
				benchmarkCase.Teardown();
			}

			if (stopwatch.ElapsedTicks < best)
				best = stopwatch.ElapsedTicks;
		}
		return best;
	}

	private static void Warmup(BenchmarkCase[] cases, int iterations)
	{
		if (iterations <= 0)
			return;

		// Run no longer takes an iteration count — it performs one timed pass via the
		// supplied Stopwatch — so warmup drives the pass loop itself. The watch is a
		// throwaway here; warmup only exists to get the code JITted and data resident.
		Stopwatch warmupStopwatch = new Stopwatch();
		for (int i = 0; i < cases.Length; i++)
			for (int j = 0; j < iterations; j++)
				cases[i].Run(warmupStopwatch);
	}

	private CaseResult[] BuildResults(BenchmarkCase[] cases, long[] ticks, long[] allocations)
	{
		int baselineIndex = BaselineIndex(cases);
		double baselineMs = TicksToMs(ticks[baselineIndex]);

		CaseResult[] results = new CaseResult[cases.Length];
		for (int i = 0; i < cases.Length; i++)
		{
			double ms = TicksToMs(ticks[i]);
			double ratio = baselineMs > 0.0 ? ms / baselineMs : 0.0;
			results[i] = new CaseResult(cases[i].Name, ms, ratio, allocations[i]);
		}
		return results;
	}

	private int BaselineIndex(BenchmarkCase[] cases)
	{
		if (!string.IsNullOrEmpty(BaselineCaseName))
		{
			for (int i = 0; i < cases.Length; i++)
			{
				if (cases[i].Name == BaselineCaseName)
					return i;
			}
			UnityEngine.Debug.LogWarning(
				$"[{BenchmarkName}] Baseline case '{BaselineCaseName}' not found; " +
				"using the first case instead.");
		}
		return 0;
	}

	private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

	// -------------------------------------------------------------------------
	// Output formatting
	// -------------------------------------------------------------------------

	private BenchmarkCsvWriter.Row[] ToCsvRows(CaseResult[] results)
	{
		BenchmarkCsvWriter.Row[] rows = new BenchmarkCsvWriter.Row[results.Length];
		for (int i = 0; i < results.Length; i++)
		{
			rows[i] = new BenchmarkCsvWriter.Row(
				results[i].Name, m_iterations, results[i].TimeMs, results[i].Ratio,
				results[i].AllocatedBytes);
		}
		return rows;
	}

	private string FormatResults(CaseResult[] results)
	{
		// Pad case names so the columns line up in the log / GUI readout.
		int nameWidth = 0;
		foreach (CaseResult r in results)
			nameWidth = Mathf.Max(nameWidth, r.Name.Length);

		var sb = new System.Text.StringBuilder();
		sb.Append($"Iterations : {m_iterations:N0}\n");
		foreach (CaseResult r in results)
		{
			sb.Append($"  {r.Name.PadRight(nameWidth)} : " +
			          $"{r.TimeMs,8:F2} ms  ({r.Ratio:F2}x)  {r.AllocatedBytes,10:N0} B\n");
		}
		sb.Append($"  sink = {s_sink:F2}");
		return sb.ToString();
	}
}
