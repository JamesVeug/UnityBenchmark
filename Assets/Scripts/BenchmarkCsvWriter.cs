using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>
/// Shared CSV writer for benchmark results.
/// Writes to a file under Application.persistentDataPath. By default the first
/// write to a given file in the process truncates it (so each Editor / player
/// run starts from a clean file); later writes to that same file in the same
/// process append. Each row records the Unity version, runtime description, and
/// scripting backend so results from different build configurations can be
/// compared in the same file.
///
/// The results file name carries the active platform, Unity version and
/// scripting backend (see <see cref="PathFor"/>), so every (platform × version ×
/// backend) configuration the build matrix (run_benchmark_matrix.ps1) runs as a
/// separate process writes to its own file rather than accumulating into a shared
/// one. <c>-benchmarkAppend</c> still forces append-only mode for any case where
/// the same configuration is run across multiple processes into one file.
///
/// The default file name (<see cref="k_defaultFileName"/>) is used by the
/// original property-inlining benchmark; benchmarks built on BenchmarkBase
/// pass their own file name via the <see cref="Write(string,string,Row[])"/>
/// overload so each exports to its own CSV.
/// </summary>
public static class BenchmarkCsvWriter
{
    private const string k_defaultFileName = "InliningBenchmarks.csv";

    // Sentinel file the mobile harness polls for to detect "run finished". Desktop
    // runs signal completion through the process exit code instead, so this is only
    // written on platforms that need it (see WriteDoneSentinel).
    private const string k_doneSentinelName = "benchmark_done.flag";

    // Files this process has already written to. The first write to a file
    // truncates it (fresh results per run); subsequent writes in the same
    // process append. Reset per process — the build matrix relies on each build
    // being a separate process plus -benchmarkAppend to accumulate instead.
    private static readonly HashSet<string> s_writtenThisSession = new HashSet<string>();

    // When set (via the -benchmarkAppend command-line argument the build matrix
    // passes), writes always append and never truncate, so multiple build
    // processes can accumulate into one combined CSV. Cached because the
    // command line does not change over the process lifetime.
    private static bool? s_appendOnly;
    private static bool AppendOnly =>
        s_appendOnly ??= BenchmarkArgs.HasFlag("-benchmarkAppend");

    // When the results file is locked by another process (usually the CSV being
    // open in Excel), the write is retried rather than abandoned so the user can
    // close the file mid-run instead of having to rerun the whole benchmark.
    private static readonly TimeSpan k_lockRetryTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan k_lockRetryDelay   = TimeSpan.FromSeconds(1);

    /// <summary>Absolute path of the default results file.</summary>
    public static string FilePath => PathFor(k_defaultFileName);

    /// <summary>
    /// Absolute path of an arbitrarily named results file. The active platform
    /// (<see cref="Application.platform"/>, e.g. <c>WindowsPlayer</c> /
    /// <c>Android</c>), Unity version (<see cref="Application.unityVersion"/>,
    /// e.g. <c>2022.3.62f3</c> / <c>6000.6.0a6</c>) and scripting backend
    /// (<see cref="ScriptingBackend"/>, e.g. <c>Mono</c> / <c>IL2CPP</c>) are
    /// inserted before the extension, so each (platform × version × backend)
    /// configuration writes its own file in the same folder (e.g.
    /// <c>LoopArrayBenchmarks_Android_2022.3.62f3_IL2CPP.csv</c>). Splitting on
    /// all three axes lets any single configuration be re-run on its own without
    /// clearing or regenerating the others' results, since each owns a separate
    /// file. The <c>Platform</c>, <c>Unity Version</c> and <c>Scripting Backend</c>
    /// columns still record the same values, so the files remain self-describing
    /// if later concatenated.
    /// </summary>
    public static string PathFor(string fileName) =>
        Path.Combine(Application.persistentDataPath, ResultFileName(fileName));

    // Inserts the active platform, Unity version and scripting backend between the
    // file's base name and extension, e.g.
    // "LoopArrayBenchmarks.csv" -> "LoopArrayBenchmarks_Android_2022.3.62f3_IL2CPP.csv".
    // The Application.platform enum values are plain alphanumerics, the scripting
    // backend is one of a fixed alphanumeric set, and the Unity version is a
    // well-formed version string (digits, dots and a release-type letter), so the
    // result is always a valid file name.
    private static string ResultFileName(string fileName)
    {
        string baseName = Path.GetFileNameWithoutExtension(fileName);
        string ext      = Path.GetExtension(fileName); // includes the leading '.'
        return $"{baseName}_{Application.platform}_{Application.unityVersion}_{ScriptingBackend}{ext}";
    }

    // Base name (no extension) of the Resources text asset BenchmarkBuildScript
    // stamps with the resolved backend at build time (see
    // BenchmarkBuildScript.WriteScriptingBackendResource). Must match the name
    // used there.
    private const string k_backendResourceBaseName = "BenchmarkScriptingBackend";

    // Cached once per process: the resource is immutable for the process
    // lifetime and Resources.Load hits disk on every call.
    private static string s_scriptingBackend;

    // Authoritative when the build stamped a resource (see above): that value is
    // exactly what BenchmarkBuildScript resolved and asked PlayerSettings to build
    // with, so it needs no runtime guessing. Falls back to a heuristic for runs
    // with no build-time stamp, e.g. pressing Play in the Editor directly.
    private static string ScriptingBackend
    {
        get
        {
            if (s_scriptingBackend != null)
                return s_scriptingBackend;

            TextAsset stamped = Resources.Load<TextAsset>(k_backendResourceBaseName);
            if (stamped != null && !string.IsNullOrWhiteSpace(stamped.text))
                return s_scriptingBackend = stamped.text.Trim();

            return s_scriptingBackend = DetectScriptingBackendHeuristically();
        }
    }

#if ENABLE_IL2CPP
    private static string DetectScriptingBackendHeuristically() => "IL2CPP";
#else
    // Mono and CoreCLR cannot be told apart by scripting define alone — the
    // CoreCLR backend currently still defines ENABLE_MONO, so a compile-time
    // check mislabels CoreCLR as Mono. This runtime probe (the internal
    // Mono.Runtime type is present only on the Mono runtime) is itself unreliable
    // — Unity 6000.7.0a2's CoreCLR standalone player was observed reporting
    // "Mono" through it — which is why the build-time stamp above is preferred;
    // this is only the last-resort fallback when no stamp exists.
    private static string DetectScriptingBackendHeuristically() =>
        Type.GetType("Mono.Runtime") != null ? "Mono" : "CoreCLR";
#endif

    private static readonly string[] k_headers =
    {
        "Unity Version",
        "Scripting Backend",
        "Platform",
        "Collection Type",
        "Type",
        "Workload",
        "Strategy",
        "Size",
        "Time (ms)",
        // "Ratio vs Baseline",
        "Allocated (megabytes)"
    };

    // Fixed leading columns for the pivoted (wide) layout written by
    // WritePivoted. The distinct Strategy values become the remaining columns,
    // appended at write time (data-dependent), with Time (ms) as each cell. Unlike
    // the long format there is no Allocated column: a pivot grid holds a single
    // metric per cell.
    private static readonly string[] k_pivotHeaderPrefix =
    {
        "Unity Version",
        "Scripting Backend",
        "Platform",
        "Collection Type",
        "Type",
        "Workload",
        "Label"
    };

    // Fixed leading columns for the size-pivoted (wide) layout written by
    // WritePivotedBySize. The distinct Size values become the data columns, appended at
    // write time (data-dependent), with Time (ms) as each cell, followed by the trailing
    // Regression / Allocated summary columns. Unlike the Strategy pivot the Strategy
    // stays a leading column (it identifies the row here, since Size is the column axis),
    // and Label is "{type}_{workload}_{strategy}" — the full series key — to match the
    // Strategy pivot's "{type}_{workload}" Label.
    private static readonly string[] k_sizePivotHeaderPrefix =
    {
        "Unity Version",
        "Scripting Backend",
        "Platform",
        "Collection Type",
        "Type",
        "Workload",
        "Strategy",
        "Average Time",
        "Allocated (megabytes)",
        "Label"
    };

    // Fixed columns for the labeled-rows layout written by WriteLabeled: one row per
    // (Type, Workload, Strategy) case — no pivoting, each row keeps its own Time (ms)
    // and Allocated (megabytes) — plus a Label ("{type}_{workload}_{strategy}")
    // uniquely identifying the row. Suited to benchmarks whose Strategy is a small set
    // of named alternatives to compare directly (e.g. direct vs reflectionWorst vs
    // reflectionBest) rather than an axis worth charting as columns.
    private static readonly string[] k_labeledHeader =
    {
        "Unity Version",
        "Scripting Backend",
        "Platform",
        "Collection Type",
        "Type",
        "Workload",
        "Strategy",
        "Time (ms)",
        "Allocated (megabytes)",
        "Label"
    };

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    public readonly struct Row
    {
        public readonly string TestCase;
        public readonly int    Iterations;
        public readonly double TimeMs;
        public readonly double Ratio;
        public readonly long   AllocatedBytes;

        public Row(string testCase, int iterations, double timeMs, double ratio, long allocatedBytes)
        {
            TestCase       = testCase;
            Iterations     = iterations;
            TimeMs         = timeMs;
            Ratio          = ratio;
            AllocatedBytes = allocatedBytes;
        }
    }

    /// <summary>
    /// Writes <paramref name="rows"/> to the default results file
    /// (<see cref="FilePath"/>). The first write to the file in this process
    /// truncates it; later writes append. See <see cref="AppendOnly"/>.
    /// </summary>
    public static void Write(string collectionType, Row[] rows) =>
        Write(k_defaultFileName, collectionType, rows);

    /// <summary>
    /// Writes <paramref name="rows"/> to <paramref name="fileName"/> under
    /// Application.persistentDataPath. The first write to the file in this
    /// process truncates it (so each run starts from a clean file); later writes
    /// to the same file in the same process append. With
    /// <see cref="AppendOnly"/> set, writes always append. The header row is
    /// written whenever the file is (re)started or does not yet exist.
    /// </summary>
    public static void Write(string fileName, string collectionType, Row[] rows)
    {
        string filePath = PathFor(fileName);
        try
        {
            // Truncate on the first write to this file in the process unless the
            // build matrix asked us to accumulate across processes.
            bool append = AppendOnly || s_writtenThisSession.Contains(filePath);

            WriteRows(filePath, append, collectionType, rows);

            s_writtenThisSession.Add(filePath);
            Debug.Log($"[BenchmarkCsvWriter] {(append ? "Appended to" : "Wrote")}: {filePath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[BenchmarkCsvWriter] Failed to write CSV: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes <paramref name="rows"/> to <paramref name="fileName"/> in a pivoted
    /// (wide) layout: one row per (Type, Workload) operation, with each distinct
    /// Strategy value becoming its own column and Time (ms) as the cell. Intended
    /// for benchmarks whose Strategy is an ordered axis worth charting on the
    /// X-axis (e.g. the Hierarchy benchmark's 0..15 depth). Truncate/append and
    /// lock-retry semantics match <see cref="Write(string,string,Row[])"/>; the
    /// per-cell Allocated figure the long format carries is omitted, since a pivot
    /// grid holds a single metric per cell.
    /// </summary>
    public static void WritePivoted(string fileName, string collectionType, Row[] rows)
    {
        string filePath = PathFor(fileName);
        try
        {
            // Truncate on the first write to this file in the process unless the
            // build matrix asked us to accumulate across processes.
            bool append = AppendOnly || s_writtenThisSession.Contains(filePath);

            WritePivotedRows(filePath, append, collectionType, rows);

            s_writtenThisSession.Add(filePath);
            Debug.Log($"[BenchmarkCsvWriter] {(append ? "Appended to" : "Wrote")} (pivoted): {filePath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[BenchmarkCsvWriter] Failed to write CSV: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes <paramref name="rows"/> to <paramref name="fileName"/> in a size-pivoted
    /// (wide) layout: one row per (Type, Workload, Strategy) series, with each distinct
    /// Size value becoming its own column and Time (ms) as the cell. Intended for
    /// benchmarks that sweep a collection-size axis (the loop benchmarks), so each
    /// row is a single scaling curve charted across the size columns. Two trailing
    /// summary columns follow the size block (kept after it so it stays contiguous for
    /// charting): <c>Regression</c>, the mean of the row's per-size Time (ms), and
    /// <c>Allocated (megabytes)</c>, this series' total managed megabytes (the sum of its
    /// per-size cases' measured bytes). Truncate/append and lock-retry semantics match
    /// <see cref="Write(string,string,Row[])"/>; the per-cell Allocated figure the long
    /// format carries is not emitted, since each size cell holds a single metric.
    /// </summary>
    public static void WritePivotedBySize(string fileName, string collectionType, Row[] rows)
    {
        string filePath = PathFor(fileName);
        try
        {
            // Truncate on the first write to this file in the process unless the
            // build matrix asked us to accumulate across processes.
            bool append = AppendOnly || s_writtenThisSession.Contains(filePath);

            WritePivotedBySizeRows(filePath, append, collectionType, rows);

            s_writtenThisSession.Add(filePath);
            Debug.Log($"[BenchmarkCsvWriter] {(append ? "Appended to" : "Wrote")} (pivoted by size): {filePath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[BenchmarkCsvWriter] Failed to write CSV: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes <paramref name="rows"/> to <paramref name="fileName"/> as one row per
    /// (Type, Workload, Strategy) case — no pivoting — each carrying its own Time (ms)
    /// and Allocated (megabytes), plus a Label ("{type}_{workload}_{strategy}")
    /// uniquely identifying the row. Intended for benchmarks whose Strategy is a small
    /// set of named alternatives to compare directly (e.g. this project's Reflection
    /// benchmark: direct vs reflectionWorst vs reflectionBest) rather than an axis worth
    /// charting as columns — see <see cref="WritePivoted"/> for that case. Truncate/
    /// append and lock-retry semantics match <see cref="Write(string,string,Row[])"/>.
    /// </summary>
    public static void WriteLabeled(string fileName, string collectionType, Row[] rows)
    {
        string filePath = PathFor(fileName);
        try
        {
            // Truncate on the first write to this file in the process unless the
            // build matrix asked us to accumulate across processes.
            bool append = AppendOnly || s_writtenThisSession.Contains(filePath);

            WriteLabeledRows(filePath, append, collectionType, rows);

            s_writtenThisSession.Add(filePath);
            Debug.Log($"[BenchmarkCsvWriter] {(append ? "Appended to" : "Wrote")} (labeled): {filePath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[BenchmarkCsvWriter] Failed to write CSV: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the completion sentinel (<see cref="k_doneSentinelName"/>) into
    /// Application.persistentDataPath. A device run has no "process exited 0" signal
    /// the desktop harness relies on, so the mobile harness polls for this file
    /// instead and treats its appearance as "run finished". The contents (a UTC
    /// timestamp and the number of result files this process wrote) are diagnostic
    /// only — the harness keys off the file's existence. Idempotent: safe to call
    /// more than once (e.g. once per benchmark on quit); the last writer wins.
    /// </summary>
    public static void WriteDoneSentinel()
    {
        string filePath = PathFor(k_doneSentinelName);
        try
        {
            string contents =
                $"{DateTime.UtcNow:O}\n{s_writtenThisSession.Count} result file(s)\n";
            File.WriteAllText(filePath, contents);
            Debug.Log($"[BenchmarkCsvWriter] Wrote completion sentinel: {filePath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[BenchmarkCsvWriter] Failed to write completion sentinel: {ex.Message}");
        }
    }

    // Note: the sentinel name is suffixed with platform/version/backend exactly
    // like the CSVs (via PathFor → ResultFileName), so a multi-config device folder
    // never has two runs collide on one flag file.

    // Writes the header (when needed) plus every row to the file, retrying for up
    // to k_lockRetryTimeout when the file is locked by another process so a CSV
    // left open in Excel can be closed mid-run instead of failing the write.
    private static void WriteRows(string filePath, bool append, string collectionType, Row[] rows)
    {
        DateTime deadline = DateTime.UtcNow + k_lockRetryTimeout;
        bool warned = false;

        while (true)
        {
            try
            {
                bool needsHeader = !append || !File.Exists(filePath);

                using (StreamWriter writer = new StreamWriter(filePath, append: append))
                {
                    if (needsHeader)
                        writer.WriteLine(string.Join(",", k_headers));

                    string unity      = Application.unityVersion;
                    string backend    = ScriptingBackend;
                    string platform   = Application.platform.ToString();
                    string collection = Quote(collectionType);

                    foreach (Row row in rows)
                    {
                        (string type, string workload, string strategy, string size) = SplitTestCase(row.TestCase);
                        double allocatedMegabytes = row.AllocatedBytes / (1024.0 * 1024.0);

                        writer.WriteLine(string.Join(",",
                            unity,
                            backend,
                            platform,
                            collection,
                            Quote(type),
                            Quote(workload),
                            Quote(strategy),
                            // Size is a plain integer (or empty for cases without a size axis),
                            // so it is written unquoted to chart as a numeric X-axis.
                            size,
                            row.TimeMs.ToString("F3"),
                            // row.Ratio.ToString("F4"),
                            allocatedMegabytes.ToString("F6")
                        ));
                    }
                }

                return;
            }
            catch (IOException ex) when (IsFileLocked(ex) && DateTime.UtcNow < deadline)
            {
                if (!warned)
                {
                    Debug.LogWarning(
                        $"[BenchmarkCsvWriter] '{filePath}' is locked by another process " +
                        $"(is it open in Excel?). Retrying for up to {k_lockRetryTimeout.TotalMinutes:0} " +
                        "minutes — close the file to let the write complete.");
                    warned = true;
                }

                Thread.Sleep(k_lockRetryDelay);
            }
        }
    }

    // Writes the labeled-rows layout: one line per case, no grouping — each row keeps
    // its own Type/Workload/Strategy, Time (ms) and Allocated (megabytes), plus a Label
    // uniquely identifying it. Shares WriteRows' lock-retry behaviour so a CSV held open
    // in Excel is retried rather than dropped.
    private static void WriteLabeledRows(string filePath, bool append, string collectionType, Row[] rows)
    {
        DateTime deadline = DateTime.UtcNow + k_lockRetryTimeout;
        bool warned = false;

        while (true)
        {
            try
            {
                bool needsHeader = !append || !File.Exists(filePath);

                using (StreamWriter writer = new StreamWriter(filePath, append: append))
                {
                    if (needsHeader)
                        writer.WriteLine(string.Join(",", k_labeledHeader));

                    string unity      = Application.unityVersion;
                    string backend    = ScriptingBackend;
                    string platform   = Application.platform.ToString();
                    string collection = Quote(collectionType);

                    foreach (Row row in rows)
                    {
                        (string type, string workload, string strategy, _) = SplitTestCase(row.TestCase);
                        double allocatedMegabytes = row.AllocatedBytes / (1024.0 * 1024.0);

                        // Mirrors the size pivot's Label formula ("{type}_{workload}_{strategy}"),
                        // with the same "." workload handling (e.g. ".gameObject") and dropping
                        // the Strategy segment when it's empty, for consistency if this layout is
                        // ever reused by a benchmark with a "." workload or no Strategy axis.
                        string separatedWorkload = workload.StartsWith(".") ? workload : $"_{workload}";
                        string label = string.IsNullOrEmpty(strategy)
                            ? $"{type}{separatedWorkload}"
                            : $"{type}{separatedWorkload}_{strategy}";

                        writer.WriteLine(string.Join(",",
                            unity,
                            backend,
                            platform,
                            collection,
                            Quote(type),
                            Quote(workload),
                            Quote(strategy),
                            row.TimeMs.ToString("F3"),
                            allocatedMegabytes.ToString("F6"),
                            Quote(label)
                        ));
                    }
                }

                return;
            }
            catch (IOException ex) when (IsFileLocked(ex) && DateTime.UtcNow < deadline)
            {
                if (!warned)
                {
                    Debug.LogWarning(
                        $"[BenchmarkCsvWriter] '{filePath}' is locked by another process " +
                        $"(is it open in Excel?). Retrying for up to {k_lockRetryTimeout.TotalMinutes:0} " +
                        "minutes — close the file to let the write complete.");
                    warned = true;
                }

                Thread.Sleep(k_lockRetryDelay);
            }
        }
    }

    // Writes the pivoted (wide) layout: groups rows by (Type, Workload), turns each
    // distinct Strategy into a column (Time (ms) per cell) and writes one row per
    // group. The grouping/column set is built once up front (the data does not change
    // between retries); the file write shares WriteRows' lock-retry behaviour so a CSV
    // held open in Excel is retried rather than dropped.
    private static void WritePivotedRows(string filePath, bool append, string collectionType, Row[] rows)
    {
        string unity    = Application.unityVersion;
        string backend  = ScriptingBackend;
        string platform = Application.platform.ToString();

        // First-seen order is preserved for both the operation rows and the strategy
        // columns so the output follows the order CreateCases emitted.
        List<string> strategyOrder = new List<string>();
        HashSet<string> seenStrategies = new HashSet<string>();

        List<(string type, string workload)> groupOrder = new List<(string, string)>();
        Dictionary<(string, string), Dictionary<string, double>> grouped =
            new Dictionary<(string, string), Dictionary<string, double>>();

        foreach (Row row in rows)
        {
            // The pivoted layout charts Strategy as its column axis and has no Size
            // column, so the size part is not emitted as its own column.
            (string type, string workload, string strategy, _) = SplitTestCase(row.TestCase);

            if (seenStrategies.Add(strategy))
                strategyOrder.Add(strategy);

            (string, string) key = (type, workload);
            if (!grouped.TryGetValue(key, out Dictionary<string, double> cells))
            {
                cells = new Dictionary<string, double>();
                grouped[key] = cells;
                groupOrder.Add(key);
            }

            // Last write wins for a duplicate (type, workload, strategy); the
            // benchmarks emit each combination once, so this is just defensive.
            cells[strategy] = row.TimeMs;
        }

        // Order the strategy columns numerically when every value parses as an int
        // (so depth reads 0,1,2,...,15 rather than the lexical 0,1,10,...,15,2);
        // otherwise keep first-seen order, which stays correct for the named
        // strategies (for / foreach / LINQ / ...).
        bool allNumeric = strategyOrder.Count > 0;
        foreach (string s in strategyOrder)
        {
            if (!int.TryParse(s, out _)) { allNumeric = false; break; }
        }
        if (allNumeric)
            strategyOrder.Sort((a, b) => int.Parse(a).CompareTo(int.Parse(b)));

        DateTime deadline = DateTime.UtcNow + k_lockRetryTimeout;
        bool warned = false;

        while (true)
        {
            try
            {
                bool needsHeader = !append || !File.Exists(filePath);

                using (StreamWriter writer = new StreamWriter(filePath, append: append))
                {
                    if (needsHeader)
                    {
                        StringBuilder header = new StringBuilder(string.Join(",", k_pivotHeaderPrefix));
                        // The Time (ms) cell for each distinct strategy value.
                        foreach (string strategy in strategyOrder)
                        {
                            header.Append(',');
                            header.Append(Quote(strategy));
                        }
                        writer.WriteLine(header.ToString());
                    }

                    string collection = Quote(collectionType);

                    foreach ((string type, string workload) in groupOrder)
                    {
                        Dictionary<string, double> cells = grouped[(type, workload)];
                        string label = workload.StartsWith(".") ? $"{type}{workload}" : $"{type}_{workload}";

                        StringBuilder line = new StringBuilder();
                        line.Append(unity).Append(',');
                        line.Append(backend).Append(',');
                        line.Append(platform).Append(',');
                        line.Append(collection).Append(',');
                        line.Append(Quote(type)).Append(',');
                        line.Append(Quote(workload)).Append(',');
                        line.Append(Quote(label));

                        // Time (ms) cell for each strategy, in the same order as the header.
                        foreach (string strategy in strategyOrder)
                        {
                            line.Append(',');
                            if (cells.TryGetValue(strategy, out double timeMs))
                                line.Append(timeMs.ToString("F3"));
                        }

                        writer.WriteLine(line.ToString());
                    }
                }

                return;
            }
            catch (IOException ex) when (IsFileLocked(ex) && DateTime.UtcNow < deadline)
            {
                if (!warned)
                {
                    Debug.LogWarning(
                        $"[BenchmarkCsvWriter] '{filePath}' is locked by another process " +
                        $"(is it open in Excel?). Retrying for up to {k_lockRetryTimeout.TotalMinutes:0} " +
                        "minutes — close the file to let the write complete.");
                    warned = true;
                }

                Thread.Sleep(k_lockRetryDelay);
            }
        }
    }

    // Writes the size-pivoted (wide) layout: groups rows by (Type, Workload, Strategy),
    // turns each distinct Size into a column (Time (ms) per cell) and writes one row per
    // group, so each row is one (element, strategy) scaling curve across the size sweep.
    // The grouping/column set is built once up front (the data does not change between
    // retries); the file write shares WriteRows' lock-retry behaviour so a CSV held open
    // in Excel is retried rather than dropped.
    private static void WritePivotedBySizeRows(string filePath, bool append, string collectionType, Row[] rows)
    {
        string unity    = Application.unityVersion;
        string backend  = ScriptingBackend;
        string platform = Application.platform.ToString();

        // First-seen order is preserved for the operation rows so the output follows the
        // order CreateCases emitted; the size columns are sorted numerically below.
        List<string> sizeOrder = new List<string>();
        HashSet<string> seenSizes = new HashSet<string>();

        List<(string type, string workload, string strategy)> groupOrder =
            new List<(string, string, string)>();
        Dictionary<(string, string, string), Dictionary<string, double>> grouped =
            new Dictionary<(string, string, string), Dictionary<string, double>>();

        // Per-series allocation: each output row is one (Type, Workload, Strategy) series
        // spanning every size, so its Allocated figure is the sum of that series' per-size
        // cases' measured bytes (ToCsvRows stamps each Row with its own per-case figure).
        // Accumulated per group as the rows are scanned.
        Dictionary<(string, string, string), long> groupAllocatedBytes =
            new Dictionary<(string, string, string), long>();

        foreach (Row row in rows)
        {
            (string type, string workload, string strategy, string size) = SplitTestCase(row.TestCase);

            if (seenSizes.Add(size))
                sizeOrder.Add(size);

            (string, string, string) key = (type, workload, strategy);
            if (!grouped.TryGetValue(key, out Dictionary<string, double> cells))
            {
                cells = new Dictionary<string, double>();
                grouped[key] = cells;
                groupOrder.Add(key);
            }

            // Last write wins for a duplicate (type, workload, strategy, size); the
            // benchmarks emit each combination once, so this is just defensive.
            cells[size] = row.TimeMs;
            groupAllocatedBytes.TryGetValue(key, out long seriesBytes);
            groupAllocatedBytes[key] = seriesBytes + row.AllocatedBytes;
        }

        // Order the size columns numerically when every value parses as an int (so the
        // sweep reads 8,16,...,4096 rather than the lexical 1024,128,16,...); otherwise
        // keep first-seen order. Every loop case carries an int size, so the numeric
        // path is the one taken in practice — the fallback is purely defensive.
        bool allNumeric = sizeOrder.Count > 0;
        foreach (string s in sizeOrder)
        {
            if (!int.TryParse(s, out _)) { allNumeric = false; break; }
        }
        if (allNumeric)
            sizeOrder.Sort((a, b) => int.Parse(a).CompareTo(int.Parse(b)));

        DateTime deadline = DateTime.UtcNow + k_lockRetryTimeout;
        bool warned = false;

        while (true)
        {
            try
            {
                bool needsHeader = !append || !File.Exists(filePath);

                using (StreamWriter writer = new StreamWriter(filePath, append: append))
                {
                    if (needsHeader)
                    {
                        StringBuilder header = new StringBuilder(string.Join(",", k_sizePivotHeaderPrefix));
                        // One Time (ms) column per size, in numeric size order. The plain
                        // integer size is the header so the row charts on a numeric X-axis.
                        foreach (string size in sizeOrder)
                        {
                            header.Append(',');
                            header.Append(Quote(size));
                        }
                        writer.WriteLine(header.ToString());
                    }

                    string collection = Quote(collectionType);

                    foreach ((string type, string workload, string strategy) in groupOrder)
                    {
                        Dictionary<string, double> cells = grouped[(type, workload, strategy)];

                        // Omit the Strategy segment when it is empty (benchmarks with no
                        // strategy axis, e.g. HierarchyGetComponentBenchmark) so the label is
                        // "{type}_{workload}" rather than carrying a trailing underscore.
                        string separatedWorkload = workload.StartsWith(".") ? workload : $"_{workload}";
                        
                        string label = string.IsNullOrEmpty(strategy)
                            ? $"{type}{separatedWorkload}"
                            : $"{type}{separatedWorkload}_{strategy}";

                        StringBuilder line = new StringBuilder();
                        line.Append(unity).Append(',');
                        line.Append(backend).Append(',');
                        line.Append(platform).Append(',');
                        line.Append(collection).Append(',');
                        line.Append(Quote(type)).Append(',');
                        line.Append(Quote(workload)).Append(',');
                        line.Append(Quote(strategy)).Append(',');
                        
                        
                        // Time (ms) cell per size, in the same size order as the header,
                        // accumulating the mean across the sizes this series actually has.
                        double sumMs = 0.0;
                        int sizeCount = 0;
                        foreach (string size in sizeOrder)
                        {
                            if (cells.TryGetValue(size, out double timeMs))
                            {
                                sumMs += timeMs;
                                sizeCount++;
                            }
                        } 

                        // Regression: mean of the row's per-size Time (ms); Allocated: this
                        // series' total megabytes (sum of its per-size cases). Order matches the header.
                        double averageMs = sizeCount > 0 ? sumMs / sizeCount : 0.0;
                        groupAllocatedBytes.TryGetValue((type, workload, strategy), out long seriesBytes);
                        double allocatedMegabytes = seriesBytes / (1024.0 * 1024.0);
                        line.Append(averageMs.ToString("F3")).Append(',');
                        line.Append(allocatedMegabytes.ToString("F6")).Append(',');
                        
                        line.Append(Quote(label));

                        // Time (ms) cell per size, in the same size order as the header,
                        // accumulating the mean across the sizes this series actually has.
                        foreach (string size in sizeOrder)
                        {
                            line.Append(',');
                            if (cells.TryGetValue(size, out double timeMs))
                            {
                                line.Append(timeMs.ToString("F3"));
                            }
                        }

                        writer.WriteLine(line.ToString());
                    }
                }

                return;
            }
            catch (IOException ex) when (IsFileLocked(ex) && DateTime.UtcNow < deadline)
            {
                if (!warned)
                {
                    Debug.LogWarning(
                        $"[BenchmarkCsvWriter] '{filePath}' is locked by another process " +
                        $"(is it open in Excel?). Retrying for up to {k_lockRetryTimeout.TotalMinutes:0} " +
                        "minutes — close the file to let the write complete.");
                    warned = true;
                }

                Thread.Sleep(k_lockRetryDelay);
            }
        }
    }

    // True when an IOException is a Windows sharing/lock violation (file held open
    // by another process) rather than a different I/O failure such as a full disk.
    // Mono sets HResult inconsistently across versions, so the Win32-mapped codes
    // are checked first and the message text is used as a fallback.
    private static bool IsFileLocked(IOException ex)
    {
        const int sharingViolation = unchecked((int)0x80070020); // ERROR_SHARING_VIOLATION (32)
        const int lockViolation    = unchecked((int)0x80070021); // ERROR_LOCK_VIOLATION (33)

        if (ex.HResult == sharingViolation || ex.HResult == lockViolation)
            return true;

        string message = ex.Message ?? string.Empty;
        return message.IndexOf("Sharing violation", StringComparison.OrdinalIgnoreCase) >= 0
            || message.IndexOf("being used by another process", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string Quote(string s) => $"\"{s.Replace("\"", "\"\"")}\"";

    // Splits a Test Case key such as "struct_Count_foreach_1024" into its four
    // components (type, workload, strategy, size). Keys that carry fewer parts —
    // e.g. the hierarchy benchmarks' three-part "transform_getPosition_5" or a bare
    // "base_test" — leave the missing trailing columns empty.
    private static (string type, string workload, string strategy, string size) SplitTestCase(string testCase)
    {
        string[] parts = testCase.Split('_');
        string type     = parts.Length > 0 ? parts[0] : string.Empty;
        string workload = parts.Length > 1 ? parts[1] : string.Empty;
        string strategy = parts.Length > 2 ? parts[2] : string.Empty;
        string size     = parts.Length > 3 ? parts[3] : string.Empty;
        return (type, workload, strategy, size);
    }
}
