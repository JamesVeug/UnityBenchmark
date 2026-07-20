using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Code generator for the loop-strategy benchmark family.
///
/// One spec (the <c>Elements</c> and <c>Collections</c> tables below) is the single
/// source of truth: editing it — or the body templates in the emitter region — and
/// re-running the generator updates every collection benchmark at once. Each output
/// is a concrete, <b>monomorphic</b> benchmark: every loop body is emitted as
/// hand-written-equivalent C# with no runtime generics, so the generated code
/// measures exactly what the original hand-written benchmark did (shared-generic
/// codegen and extra interface dispatch would otherwise contaminate the result).
///
/// This is a pure C# editor tool — no external SDK or project. Run it via
/// <c>Tools ▸ Benchmarks ▸ Generate Loop Benchmarks</c>, or headlessly in the build
/// matrix with <c>-executeMethod LoopBenchmarkGenerator.Generate</c>. It writes the
/// runtime benchmark scripts that then compile into the player build.
///
/// Adding a collection is one entry in <see cref="s_collections"/> plus the matching
/// arms in the kind-specific helpers; adding an element type is one entry in
/// <see cref="s_elements"/>.
/// </summary>
public static class LoopBenchmarkGenerator
{
    // Output folder for the generated runtime scripts (project-relative). Must match where
    // the tracked generated files live so a re-run overwrites them in place rather than
    // emitting a duplicate set in a second folder (two definitions of the same class in the
    // single Assembly-CSharp would be a CS0111 conflict).
    private const string k_outputDir = "Assets/Scripts/Benchmarks/Generated/LoopBenchmarks";

    // Collection sizes (element counts) every benchmark sweeps, smallest to largest.
    // Powers of two from 8 to 4096 so a log-x chart reads evenly and the sweep walks
    // up the cache hierarchy: the small end stays comfortably inside L1 (1024 ints x
    // 4 bytes = 4 KB, the suite's original single size), the large end starts to spill
    // further out. Each entry repeats the whole element x strategy matrix, so the count
    // is capped at k_maxSizes to keep the generated files and CSV manageable.
    private static readonly int[] s_sizes =
        { 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096 };

    private const int k_maxSizes = 10;

    [MenuItem("Benchmarks/Generate Loop Benchmarks")]
    public static void Generate()
    {
        if (s_sizes.Length > k_maxSizes)
            throw new InvalidOperationException(
                $"s_sizes has {s_sizes.Length} entries but the cap is {k_maxSizes}.");

        Directory.CreateDirectory(k_outputDir);

        int count = 0;
        foreach (CollectionSpec coll in s_collections)
        {
            string source = Emit(coll);
            string path = Path.Combine(k_outputDir, coll.ClassName + ".cs");
            File.WriteAllText(path, source);
            Debug.Log($"[LoopBenchmarkGenerator] wrote {path} ({source.Length} bytes)");
            count++;
        }

        AssetDatabase.Refresh();
        Debug.Log($"[LoopBenchmarkGenerator] done: {count} file(s).");
    }

    // -------------------------------------------------------------------------
    // Spec model
    // -------------------------------------------------------------------------

    private enum Workload { Count }
    private enum Strategy { For, ForCached, ForReversed, ForEach, Linq, ZLinq, LinqCached, ZLinqCached, Span}

    private enum CollectionKind { Array, List, HashSet, Dictionary }

    /// <summary>
    /// One element ("payload") type, shared across every collection. This is the axis
    /// that drives the JIT behaviour the suite measures: value vs. reference, virtual
    /// dispatch, interface dispatch.
    /// </summary>
    private sealed class ElementType
    {
        public string Key;            // case/local-name key, e.g. "int"
        public string TypeName;       // C# type, e.g. "TestClass"
        public string ValueAccess;    // "" for a bare int, ".Value" otherwise

        // RHS that builds one element for index i, e.g. "(i % 99) + 1" or
        // "new TestClass(){Value = i + 1}". Null when the type is derived.
        public string ElementInit;
        public string InitComment;    // optional trailing line comment, may be null

        // Element-init override that guarantees DISTINCT elements, used by the HashSet
        // builder where the normal init would collide. Null => ElementInit is already
        // distinct (reference types, distinct-valued structs).
        public string DistinctInit;

        public string LocalName { get { return Key + "Data"; } }

        public string BuilderName
        {
            get { return "Build" + char.ToUpperInvariant(Key[0]) + Key.Substring(1) + "Data"; }
        }
    }

    /// <summary>One concrete collection benchmark to emit (naming + behavioural kind).</summary>
    private sealed class CollectionSpec
    {
        public CollectionKind Kind;
        public string ClassName;        // e.g. "LoopArrayBenchmark"
        public string BenchmarkName;    // BenchmarkName override
        public string CollectionType;   // CollectionType override, e.g. "Array<T>"
        public string CsvFileName;      // CsvFileName override
        public string BaselineCaseName; // BaselineCaseName override
        public string[] HeaderComment;  // verbatim XML-doc lines (no leading "/// ")
    }

    private struct Step
    {
        public Workload Workload;
        public Strategy Strategy;
        public Step(Workload w, Strategy s) { Workload = w; Strategy = s; }
    }

    // Workload/strategy pairs in case-list order. The indexer-based strategies ('For',
    // 'ForCached', 'ForReversed') and the contiguous-storage 'Span' strategy are emitted
    // only for collections whose kind supports them. New strategies are appended after
    // the original 'Linq'/'Span' steps in each group so existing case order — and the
    // CSV keys derived from it — stays stable.
    private static readonly Step[] s_matrix =
    {
        // Count is the sole workload: it walks every element and reads its Value, so the
        // only variable is the iteration strategy. The LINQ/ZLinq cases project the lazy
        // 'data.Select(a=>a.Value)' iterator and reduce it with a terminal '.Sum()',
        // forcing a full enumeration comparable to the for/foreach loops. Sum is used
        // rather than '.Count()' on purpose: '.Count()' has a non-enumerated fast-path
        // (System.Linq's GetCount and ZLinq's TryGetNonEnumeratedCount, which a 1:1 Select
        // preserves) that returns the backing count in O(1) without visiting any element —
        // making the case time-invariant to size and never invoking the getter. Sum has no
        // such fast-path in either library, so the pass is real and per-element.
        new Step(Workload.Count, Strategy.For),
        new Step(Workload.Count, Strategy.ForCached),
        new Step(Workload.Count, Strategy.ForReversed),
        new Step(Workload.Count, Strategy.ForEach),
        new Step(Workload.Count, Strategy.Span),
        new Step(Workload.Count, Strategy.Linq),
        // LinqCached repeats the LINQ Count but reads its 'a=>a.Value' projection from an
        // explicit cached static Func<,> field instead of an inline call-site lambda, so the
        // selector delegate is constructed once and reused rather than (re)materialised at the
        // Select call. Appended last so existing case order — and the CSV keys derived from it
        // — stays stable. Applies to every collection kind (LINQ needs no indexer/span).
        new Step(Workload.Count, Strategy.LinqCached),
        // ZLinq mirrors the LINQ Count — same 'Select(a=>a.Value)' projection and terminal
        // '.Sum()' — but routed through ZLinq's zero-alloc struct pipeline via
        // 'AsValueEnumerable()', so it measures ZLinq against System.Linq for the same work.
        // Appended last so existing case order — and the CSV keys derived from it — stays
        // stable. Applies to every collection kind (no indexer/span needed).
        new Step(Workload.Count, Strategy.ZLinq),
        // ZLinqCached is to ZLinq what LinqCached is to LINQ: the same ZLinq
        // 'AsValueEnumerable().Select(...).Sum()' pass, but the projection is read from a
        // cached static Func<,> field instead of an inline lambda, so the selector delegate is
        // built once and reused. Appended last so existing case order — and the CSV keys derived
        // from it — stays stable. Applies to every collection kind (no indexer/span needed).
        new Step(Workload.Count, Strategy.ZLinqCached),
    };

    // Order here is the case-list order within each workload/strategy group. Four
    // element types isolate value vs. reference storage and direct vs. interface
    // dispatch: a plain struct and class (read as their concrete type), and a class
    // and struct stored THROUGH the ITestInterface field type (so the struct boxes
    // and both read via interface dispatch). Element Values are i+1, which keeps the
    // 1024 elements distinct for the HashSet/Dictionary keys without a separate init.
    private static readonly ElementType[] s_elements =
    {
        new ElementType
        {
            // Struct with a single int getter — the value-type baseline, read directly.
            Key = "struct", TypeName = "TestStruct", ValueAccess = ".Value",
            ElementInit = "new TestStruct(i + 1)",
        },
        new ElementType
        {
            // ~64-byte struct (int + 7 longs) — far past register width, so the by-value
            // copy foreach/Current and span indexing make is the cost this surfaces vs
            // the tiny struct. Distinct by Value, so no separate DistinctInit is needed.
            Key = "structlarge", TypeName = "TestStructLarge", ValueAccess = ".Value",
            ElementInit = "new TestStructLarge(i + 1)",
        },
        new ElementType
        {
            // Same as the plain struct baseline but with an added string field, so the value
            // type now carries a managed reference: the by-value copy foreach/Current/span
            // indexing make must copy the pointer, and the GC must scan the struct.
            Key = "structwithref", TypeName = "TestStructWithRef", ValueAccess = ".Value",
            ElementInit = "new TestStructWithRef(i + 1)",
        },
        new ElementType
        {
            // Class with a single int getter — the reference-type baseline, read directly.
            Key = "class", TypeName = "TestClass", ValueAccess = ".Value",
            ElementInit = "new TestClass(i + 1)",
        },
        new ElementType
        {
            // Reference type with the same ~64-byte payload as structlarge. Only the
            // reference is copied during iteration, so this is the like-for-like
            // reference-type counterpart that isolates the struct's by-value copy cost.
            Key = "classlarge", TypeName = "TestClassLarge", ValueAccess = ".Value",
            ElementInit = "new TestClassLarge(i + 1)",
        },
        new ElementType
        {
            // Same as the plain class baseline but with an added string field — the like-for-
            // like reference-type counterpart to structwithref (only the reference is copied
            // during iteration), isolating the struct-with-ref's by-value copy cost.
            Key = "classwithref", TypeName = "TestClassWithRef", ValueAccess = ".Value",
            ElementInit = "new TestClassWithRef(i + 1)",
        },
        new ElementType
        {
            // Record (reference type) with a single int getter — like the class baseline
            // for iteration (only the reference is copied), but the compiler generates
            // value-based equality/hashing, which is what governs the HashSet/Dictionary
            // key behaviour here. Distinct by Value (i + 1), so no separate DistinctInit.
            Key = "record", TypeName = "TestRecord", ValueAccess = ".Value",
            ElementInit = "new TestRecord(i + 1)",
        },
        new ElementType
        {
            // Struct implementing ITestInterface, stored through the interface field type:
            // each element is boxed and the read goes through interface dispatch.
            Key = "structinterface", TypeName = "ITestInterface", ValueAccess = ".Value",
            ElementInit = "new TestStructInterface(i + 1)",
        },
        new ElementType
        {
            // Class implementing ITestInterface, stored through the interface field type:
            // the read goes through interface dispatch on a reference type.
            Key = "classinterface", TypeName = "ITestInterface", ValueAccess = ".Value",
            ElementInit = "new TestClassInterface(i + 1)",
        },
    };

    private static readonly CollectionSpec[] s_collections =
    {
        new CollectionSpec
        {
            Kind = CollectionKind.Array,
            ClassName = "LoopArrayBenchmark",
            BenchmarkName = "LoopArray",
            CollectionType = "Array<T>",
            CsvFileName = "LoopArrayBenchmarks.csv",
            BaselineCaseName = "struct_Count_for_1024",
            HeaderComment = new[]
            {
                "Example benchmark built on <see cref=\"BenchmarkBase\"/>: index <c>for</c> vs",
                "<c>foreach</c> vs LINQ over an array — counting every element.",
                "",
                "All strategies walk the same data and tally the same count, so the only",
                "variable is the iteration strategy:",
                "  - for     : index loop, the JIT's happy path (range-check elimination).",
                "  - foreach : array enumeration; on arrays the C# compiler lowers this to an",
                "              index loop, so it should track 'for' closely.",
                "  - LINQ    : Select(a=>a.Value).Sum() allocates an enumerator and calls through",
                "              an interface every element — the cost this benchmark surfaces.",
                "              (Sum, not Count(), so the non-enumerated count fast-path can't",
                "              skip the pass — Count() would return the backing count in O(1).)",
                "  - span    : index loop over a span from AsSpan() — a zero-copy view of the",
                "              array; should track 'for' closely (same range-check-elimination).",
                "",
                "The whole element x strategy matrix is swept across a range of collection",
                "sizes (powers of two from 8 to 4096, recorded in the Size column) so the",
                "scaling curve walks up the cache hierarchy: the small end stays hot in L1,",
                "the large end starts to spill out. 'for' at size 1024 is the baseline.",
            },
        },

        new CollectionSpec
        {
            Kind = CollectionKind.List,
            ClassName = "LoopListBenchmark",
            BenchmarkName = "LoopList",
            CollectionType = "List<T>",
            CsvFileName = "LoopListBenchmarks.csv",
            BaselineCaseName = "struct_Count_for_1024",
            HeaderComment = new[]
            {
                "Loop-strategy benchmark over a <see cref=\"List{T}\"/> — the same matrix as",
                "the array benchmark, so the two are directly comparable.",
                "",
                "Only the backing store changes; the work per element is identical:",
                "  - for     : index loop via the indexer and <c>Count</c>. The indexer is a",
                "              method call (bounds-checked) rather than a raw array load, so",
                "              this is the interesting comparison against the array 'for'.",
                "  - foreach : uses List<T>'s struct enumerator (MoveNext/Current) — unlike an",
                "              array, the compiler does NOT lower this to an index loop.",
                "  - LINQ    : Select(a=>a.Value).Sum() over the list; allocates an enumerator and",
                "              calls through an interface every element. (Sum, not Count(), so the",
                "              non-enumerated count fast-path can't skip the pass.)",
                "",
                "Swept across collection sizes (powers of two from 8 to 4096, in the Size",
                "column) so the scaling curve walks up the cache hierarchy. 'for' at size 1024",
                "is the baseline.",
            },
        },

        new CollectionSpec
        {
            Kind = CollectionKind.HashSet,
            ClassName = "LoopHashSetBenchmark",
            BenchmarkName = "LoopHashSet",
            CollectionType = "HashSet<T>",
            CsvFileName = "LoopHashSetBenchmarks.csv",
            // No indexer => no 'for' cases, so the baseline is a foreach case that exists here.
            BaselineCaseName = "struct_Count_foreach_1024",
            HeaderComment = new[]
            {
                "Loop-strategy benchmark over a <see cref=\"HashSet{T}\"/>.",
                "",
                "A set has no indexer, so the index <c>for</c> strategy does not apply and is",
                "omitted — only foreach and LINQ are measured. foreach uses HashSet<T>'s struct",
                "enumerator, which walks the internal slot array (with empty-slot skips), so it",
                "is not as tight as array/list iteration even for the same element count.",
                "",
                "Note: ratios here are NOT directly comparable to the array/list benchmarks —",
                "the backing store and its memory layout differ. Compare strategies WITHIN this",
                "benchmark. foreach is the baseline.",
            },
        },

        new CollectionSpec
        {
            Kind = CollectionKind.Dictionary,
            ClassName = "LoopDictionaryBenchmark",
            BenchmarkName = "LoopDictionary",
            CollectionType = "Dictionary<T,int>",
            CsvFileName = "LoopDictionaryBenchmarks.csv",
            // No integer indexer => no 'for' cases, so the baseline is a foreach case.
            BaselineCaseName = "struct_Count_foreach_1024",
            HeaderComment = new[]
            {
                "Loop-strategy benchmark over a <see cref=\"Dictionary{TKey, TValue}\"/> keyed by",
                "the payload, with an int value — iterating the payload stored in each key.",
                "",
                "A dictionary has no integer indexer for sequential iteration, so the index",
                "<c>for</c> strategy is omitted. foreach yields KeyValuePair&lt;T, int&gt; and",
                "tallies each one; this walks the internal entries array (with tombstone skips).",
                "",
                "Note: ratios here are NOT directly comparable to the array/list benchmarks —",
                "the backing store and its memory layout differ. Compare strategies WITHIN this",
                "benchmark. foreach is the baseline.",
            },
        },
    };

    // -------------------------------------------------------------------------
    // Emitter
    // -------------------------------------------------------------------------

    private const string Tab = "\t";

    private static string Emit(CollectionSpec coll)
    {
        var sb = new StringBuilder();

        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("//   Generated by Assets/Editor/LoopBenchmarkGenerator.cs. Do not edit by hand —");
        sb.AppendLine("//   change the spec or templates in the generator and re-run it.");
        sb.AppendLine("// </auto-generated>");
        // Always needed: the LinqCached strategy caches its projection in a static
        // Func<,> field (every collection), and the array Span strategy additionally
        // uses MemoryExtensions.AsSpan. The ZLinq strategy (emitted for every collection)
        // uses ZLinq's AsValueEnumerable() extension from the ZLinq namespace; the package
        // is vendored under Assets/Packages (NuGetForUnity), netstandard2.1.
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Diagnostics;");                  // Stopwatch
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using ZLinq;");
        sb.AppendLine();

        EmitHeaderComment(sb, coll);
        sb.AppendLine($"public class {coll.ClassName} : BenchmarkBase");
        sb.AppendLine("{");

        sb.AppendLine($"{Tab}protected override string BenchmarkName    => \"{coll.BenchmarkName}\";");
        sb.AppendLine($"{Tab}protected override string CollectionType   => \"{coll.CollectionType}\";");
        sb.AppendLine($"{Tab}protected override string CsvFileName      => \"{coll.CsvFileName}\";");
        sb.AppendLine($"{Tab}protected override string BaselineCaseName => \"{coll.BaselineCaseName}\";");
        // Loop benchmarks sweep a collection-size axis, so they export the size-pivoted
        // (wide) layout: one row per (Type, Workload, Strategy) series, a column per size.
        // See BenchmarkBase.PivotSizeColumns / BenchmarkCsvWriter.WritePivotedBySize.
        sb.AppendLine($"{Tab}protected override bool   PivotSizeColumns => true;");
        sb.AppendLine();

        EmitCreateCases(sb, coll);
        sb.AppendLine();
        EmitBuilders(sb, coll);
        EmitNestedTypes(sb);
        EmitLoopMethods(sb, coll);

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitHeaderComment(StringBuilder sb, CollectionSpec coll)
    {
        sb.AppendLine("/// <summary>");
        foreach (string line in coll.HeaderComment)
            sb.AppendLine(line.Length == 0 ? "///" : $"/// {line}");
        sb.AppendLine("/// </summary>");
    }

    private static void EmitCreateCases(StringBuilder sb, CollectionSpec coll)
    {
        sb.AppendLine($"{Tab}protected override BenchmarkCase[] CreateCases()");
        sb.AppendLine($"{Tab}{{");

        // Each (element, size) builds its own collection via the element's builder; the
        // interface-typed elements box/cast their concrete instances inside that builder.
        // All strategies for a given (element, size) share the one collection, matching the
        // single-size suite's build-once / reuse-across-strategies behaviour.
        foreach (ElementType e in s_elements)
            foreach (int size in s_sizes)
                sb.AppendLine($"{Tab}{Tab}{FieldType(coll, e)} {LocalName(e, size)} = {e.BuilderName}({size});");

        sb.AppendLine($"{Tab}{Tab}return new[]");
        sb.AppendLine($"{Tab}{Tab}{{");

        foreach (Step step in s_matrix)
        {
            if (RequiresIndexer(step.Strategy) && !SupportsIndexer(coll.Kind))
                continue;
            if (step.Strategy == Strategy.Span && !SupportsSpan(coll.Kind))
                continue;

            sb.AppendLine();
            sb.AppendLine($"{Tab}{Tab}{Tab}// {GroupComment(step)}");
            string method = MethodName(step);
            foreach (ElementType e in s_elements)
            {
                // Sizes sweep inner so a single (element, strategy) curve is contiguous
                // in the case list (and thus in the CSV) — e.g. struct_Count_for_1 ..
                // struct_Count_for_4096 — before moving to the next element type.
                foreach (int size in s_sizes)
                {
                    string name = CaseName(e, step, size);
                    sb.AppendLine(
                        $"{Tab}{Tab}{Tab}new BenchmarkCase(\"{name}\", " +
                        $"stopwatch => {method}({LocalName(e, size)}, stopwatch)),");
                }
            }
        }

        sb.AppendLine($"{Tab}{Tab}}};");
        sb.AppendLine($"{Tab}}}");
    }

    private static void EmitBuilders(StringBuilder sb, CollectionSpec coll)
    {
        foreach (ElementType e in s_elements)
        {
            sb.AppendLine($"{Tab}private static {FieldType(coll, e)} {e.BuilderName}(int count)");
            sb.AppendLine($"{Tab}{{");
            foreach (string line in BuilderBody(coll, e))
                sb.AppendLine(line.Length == 0 ? "" : $"{Tab}{Tab}{line}");
            sb.AppendLine($"{Tab}}}");
            sb.AppendLine();
        }
    }

    private static string[] BuilderBody(CollectionSpec coll, ElementType e)
    {
        switch (coll.Kind)
        {
            case CollectionKind.Array:
            {
                string comment = e.InitComment == null ? "" : $" // {e.InitComment}";
                return new[]
                {
                    $"{e.TypeName}[] data = new {e.TypeName}[count];",
                    "for (int i = 0; i < count; i++)",
                    $"{Tab}data[i] = {e.ElementInit};{comment}",
                    "return data;",
                };
            }

            case CollectionKind.List:
            {
                string comment = e.InitComment == null ? "" : $" // {e.InitComment}";
                string type = FieldType(coll, e);
                return new[]
                {
                    $"{type} data = new {type}(count);",
                    "for (int i = 0; i < count; i++)",
                    $"{Tab}data.Add({e.ElementInit});{comment}",
                    "return data;",
                };
            }

            case CollectionKind.HashSet:
            {
                // Sets need distinct elements; use DistinctInit when the normal init collides.
                string init = e.DistinctInit ?? e.ElementInit;
                string type = FieldType(coll, e);
                return new[]
                {
                    $"{type} data = new {type}();",
                    "for (int i = 0; i < count; i++)",
                    $"{Tab}data.Add({init});",
                    "return data;",
                };
            }

            case CollectionKind.Dictionary:
            {
                // The payload is the key now, so it must be distinct; use DistinctInit
                // when the normal init collides (same concern as the HashSet builder).
                // The int value i is naturally distinct but its distinctness is irrelevant.
                string init = e.DistinctInit ?? e.ElementInit;
                string type = FieldType(coll, e);
                return new[]
                {
                    $"{type} data = new {type}();",
                    "for (int i = 0; i < count; i++)",
                    $"{Tab}data[{init}] = i;",
                    "return data;",
                };
            }

            default:
                throw new NotImplementedException("Builder for " + coll.Kind + " not implemented yet.");
        }
    }

    private static void EmitNestedTypes(StringBuilder sb)
    {
        string[] block =
        {
            "// The single-getter contract the interface-typed elements are read through.",
            "public interface ITestInterface",
            "{",
            "\tint Value { get; }",
            "}",
            "",
            "// Struct with a single int getter — the value-type baseline, read directly.",
            "public struct TestStruct",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic TestStruct(int value) { Value = value; }",
            "}",
            "",
            "// ~64-byte value type: the by-value copy foreach/Current and span indexing make",
            "// is the cost this surfaces vs the tiny struct.",
            "public struct TestStructLarge",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic long F0, F1, F2, F3, F4, F5, F6; // pad far past register width",
            "\tpublic TestStructLarge(int value) : this() { Value = value; }",
            "}",
            "",
            "// Class with a single int getter — the reference-type baseline, read directly.",
            "public class TestClass",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic TestClass(int value) { Value = value; }",
            "}",
            "",
            "// Reference type with the same ~64-byte payload as TestStructLarge; only the",
            "// reference is copied during iteration, so it isolates the struct's copy cost.",
            "public class TestClassLarge",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic long F0, F1, F2, F3, F4, F5, F6; // match TestStructLarge's size",
            "\tpublic TestClassLarge(int value) { Value = value; }",
            "}",
            "",
            "// Class implementing ITestInterface; stored through the interface field type,",
            "// so the read goes through interface dispatch on a reference type.",
            "public class TestClassInterface : ITestInterface",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic TestClassInterface(int value) { Value = value; }",
            "}",
            "",
            "// Struct implementing ITestInterface; stored through the interface field type,",
            "// so each element is boxed and the read goes through interface dispatch.",
            "public struct TestStructInterface : ITestInterface",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic TestStructInterface(int value) { Value = value; }",
            "}",
            "",
            "// Same as TestStruct but with an added string field, so the value type now carries",
            "// a managed reference (pointer copied by value on iteration; scanned by the GC).",
            "public struct TestStructWithRef",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic string Text;",
            "\tpublic TestStructWithRef(int value) { Value = value; Text = \"x\"; }",
            "}",
            "",
            "// Same as TestClass but with an added string field — the like-for-like reference-type",
            "// counterpart to TestStructWithRef (only the reference is copied during iteration).",
            "public class TestClassWithRef",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic string Text;",
            "\tpublic TestClassWithRef(int value) { Value = value; Text = \"x\"; }",
            "}",
            "",
            "// Record (reference type) with a single int getter — iterates like TestClass (only",
            "// the reference is copied), but the compiler synthesises value-based equality and",
            "// GetHashCode, which is what drives its HashSet/Dictionary key behaviour.",
            "public record TestRecord",
            "{",
            "\tpublic int Value { get; }",
            "\tpublic TestRecord(int value) { Value = value; }",
            "}",
        };

        foreach (string line in block)
            sb.AppendLine(line.Length == 0 ? "" : $"{Tab}{line}");
        sb.AppendLine();
    }

    private static void EmitLoopMethods(StringBuilder sb, CollectionSpec coll)
    {
        // A loop method is identified by its name (workload+strategy) and parameter type
        // (the element's field type). Several element types can share one field type — e.g.
        // classinterface and structinterface are both stored as ITestInterface — so emitting
        // one method per element would produce duplicate definitions (CS0111). Emit each
        // (method, field type) signature once; the loop body depends only on the field type
        // (constant per field type), while the per-element data still differs via its own
        // builder and is dispatched by overload resolution.
        var emittedSignatures = new HashSet<string>();
        foreach (Step step in s_matrix)
        {
            if (RequiresIndexer(step.Strategy) && !SupportsIndexer(coll.Kind))
                continue;
            if (step.Strategy == Strategy.Span && !SupportsSpan(coll.Kind))
                continue;

            foreach (ElementType e in s_elements)
            {
                string signature = MethodName(step) + "(" + FieldType(coll, e) + ")";
                if (!emittedSignatures.Add(signature))
                    continue;
                sb.AppendLine();
                EmitLoopMethod(sb, coll, e, step);
            }
        }
    }

    private static void EmitLoopMethod(StringBuilder sb, CollectionSpec coll, ElementType e, Step step)
    {
        // The cached LINQ strategies (LinqCached / ZLinqCached) read their projection from a
        // cached static delegate; emit that field immediately before the method that consumes
        // it. Each cached strategy owns its own field (distinct names), so the two never collide
        // even though the method bodies share the same Func<,> shape. Methods are de-duplicated
        // per (name, field type) signature, so each field is emitted exactly once per field type
        // too — the Select source element type is the foreach var type (the element itself, or
        // KeyValuePair<T,int> for a Dictionary), so that is the Func<,> input type.
        if (step.Strategy == Strategy.LinqCached)
        {
            sb.AppendLine(
                $"{Tab}private static readonly Func<{ForeachVarType(coll, e)}, int> {LinqSelectorName(e)} = " +
                $"a => {ValueRead(coll, e, "a")};");
        }
        else if (step.Strategy == Strategy.ZLinqCached)
        {
            sb.AppendLine(
                $"{Tab}private static readonly Func<{ForeachVarType(coll, e)}, int> {ZLinqSelectorName(e)} = " +
                $"a => {ValueRead(coll, e, "a")};");
        }

        sb.AppendLine(
            $"{Tab}private static int {MethodName(step)}({FieldType(coll, e)} data, Stopwatch stopwatch)");
        sb.AppendLine($"{Tab}{{");
        foreach (string line in LoopBody(coll, e, step))
            sb.AppendLine(line.Length == 0 ? "" : $"{Tab}{Tab}{line}");
        sb.AppendLine($"{Tab}}}");
    }

    private static string[] LoopBody(CollectionSpec coll, ElementType e, Step step)
    {
        switch (step.Workload)
        {
            case Workload.Count:
                switch (step.Strategy)
                {
                    case Strategy.For:         return CountForBody(coll, e);
                    case Strategy.ForEach:     return CountForEachBody(coll, e);
                    case Strategy.Linq:        return CountLinqBody(coll, e);
                    case Strategy.ZLinq:       return CountZLinqBody(coll, e);
                    case Strategy.LinqCached:  return CountLinqCachedBody(coll, e);
                    case Strategy.ZLinqCached: return CountZLinqCachedBody(coll, e);
                    case Strategy.Span:        return CountSpanBody(coll, e);
                    case Strategy.ForCached:   return CountForCachedBody(coll, e);
                    case Strategy.ForReversed: return CountForReversedBody(coll, e);
                }
                break;
        }
        throw new NotImplementedException();
    }

    // Count walks every element and tallies it. Each body now performs a SINGLE pass and
    // brackets it with stopwatch.Start()/Stop() (BenchmarkBase.Measure drives the repeat
    // count and reads the accumulated ticks), so only the pass itself is timed — the
    // untimed gap between passes is free for work like a cache flush. Each body copies the
    // element into a local (the full by-value copy for structs — the cost
    // structlarge/structwithref surface), then reads its 'Value' getter into 'valueSink'
    // so the property access is actually invoked (and the read can't be elided);
    // 'valueSink' is folded into the returned sink. The LINQ/ZLinq bodies do the same via a
    // 'Select(a=>a.Value)' projection that a terminal '.Sum()' enumerates (Sum, not Count(),
    // so neither library's non-enumerated count fast-path can skip the pass). The Dictionary
    // payload is the key, so its bodies read 'value.Key.Value'.
    private static string[] CountForBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "int valueSink = 0;",
            "stopwatch.Start();",
            "int count = 0;",
            $"for (int i = 0; i < data.{CountMember(coll.Kind)}; i++)",
            "{",
            "\tvar current = data[i];",
            "\tcount++;",
            $"\tvalueSink += {ValueRead(coll, e, "current")};",
            "}",
            "stopwatch.Stop();",
            "return count + valueSink;",
        };
    }

    private static string[] CountForEachBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "int valueSink = 0;",
            "stopwatch.Start();",
            "int count = 0;",
            $"foreach ({ForeachVarType(coll, e)} value in data)",
            "{",
            "\tcount++;",
            $"\tvalueSink += {ValueRead(coll, e, "value")};",
            "}",
            "stopwatch.Stop();",
            "return count + valueSink;",
        };
    }

    // Builds the lazy 'data.Select(a=>a.Value)' projection and reduces it with a terminal
    // '.Sum()', so the pipeline is genuinely enumerated and the 'Value' getter is invoked per
    // element. Sum is used rather than '.Count()' deliberately: '.Count()' has a
    // non-enumerated fast-path (System.Linq's SelectListIterator.GetCount and ZLinq's
    // TryGetNonEnumeratedCount, which a 1:1 Select preserves) that can return the backing
    // count in O(1) WITHOUT visiting any element — making the case time-invariant to size and
    // never running the projection. Sum has no such fast-path in either library, so it forces
    // a full O(n) pass that reads every element's Value, which is the work this case measures.
    private static string[] CountLinqBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "stopwatch.Start();",
            $"int sum = {LinqSelectExpr(coll, e)}.Sum();",
            "stopwatch.Stop();",
            "return sum;",
        };
    }

    // ZLinq counterpart to CountLinqBody: the same 'Select(a=>a.Value)' projection reduced by a
    // terminal '.Sum()', but routed through ZLinq's struct-based pipeline via
    // 'data.AsValueEnumerable()' (the only line that differs from the System.Linq case). ZLinq
    // ships dedicated value-enumerable sources for every collection kind here — FromArray,
    // FromList, FromHashSet, FromDictionary — so AsValueEnumerable() resolves for all of them.
    // Sum (not '.Count()') is essential here: ZLinq's Select forwards TryGetNonEnumeratedCount,
    // so '.Count()' would short-circuit to list.Count in O(1) and never enumerate or invoke the
    // getter (a flat, size-invariant time that is not a real measurement). Sum forces the full
    // pass, so the result is directly comparable to the System.Linq Sum.
    private static string[] CountZLinqBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "stopwatch.Start();",
            $"int sum = data.AsValueEnumerable().Select(a=>{ValueRead(coll, e, "a")}).Sum();",
            "stopwatch.Stop();",
            "return sum;",
        };
    }

    // Same terminal '.Sum()' pass as CountLinqBody, but the 'a=>a.Value' projection is read
    // from a cached static Func<,> field (emitted alongside the method) instead of an inline
    // lambda, so the selector delegate is built once and reused across runs rather than
    // (re)materialised at the Select call.
    private static string[] CountLinqCachedBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "stopwatch.Start();",
            $"int sum = data.Select({LinqSelectorName(e)}).Sum();",
            "stopwatch.Stop();",
            "return sum;",
        };
    }

    // ZLinq counterpart to CountLinqCachedBody: the same cached static Func<,> projection as the
    // ZLinq Sum, but routed through 'data.AsValueEnumerable()' instead of System.Linq, so the
    // selector delegate is built once and reused rather than (re)materialised at the Select call.
    private static string[] CountZLinqCachedBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "stopwatch.Start();",
            $"int sum = data.AsValueEnumerable().Select({ZLinqSelectorName(e)}).Sum();",
            "stopwatch.Stop();",
            "return sum;",
        };
    }

    private static string[] CountSpanBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "int valueSink = 0;",
            "stopwatch.Start();",
            "int count = 0;",
            $"var span = {SpanExpr(coll)};",
            "for (int i = 0; i < span.Length; i++)",
            "{",
            "\tvar current = span[i];",
            "\tcount++;",
            $"\tvalueSink += {ValueRead(coll, e, "current")};",
            "}",
            "stopwatch.Stop();",
            "return count + valueSink;",
        };
    }

    private static string[] CountForCachedBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "int valueSink = 0;",
            "stopwatch.Start();",
            "int count = 0;",
            $"int length = data.{CountMember(coll.Kind)};",
            "for (int i = 0; i < length; i++)",
            "{",
            "\tvar current = data[i];",
            "\tcount++;",
            $"\tvalueSink += {ValueRead(coll, e, "current")};",
            "}",
            "stopwatch.Stop();",
            "return count + valueSink;",
        };
    }

    private static string[] CountForReversedBody(CollectionSpec coll, ElementType e)
    {
        return new[]
        {
            "int valueSink = 0;",
            "stopwatch.Start();",
            "int count = 0;",
            $"for (int i = data.{CountMember(coll.Kind)} - 1; i >= 0; i--)",
            "{",
            "\tvar current = data[i];",
            "\tcount++;",
            $"\tvalueSink += {ValueRead(coll, e, "current")};",
            "}",
            "stopwatch.Stop();",
            "return count + valueSink;",
        };
    }

    // -------------------------------------------------------------------------
    // Collection-kind traits (the per-family switch arms)
    // -------------------------------------------------------------------------

    private static bool SupportsIndexer(CollectionKind kind)
    {
        return kind == CollectionKind.Array || kind == CollectionKind.List;
    }

    // Index-loop strategies that read elements through the integer indexer and the
    // collection's Count/Length. They only apply to kinds that expose an indexer, so
    // they are omitted for HashSet/Dictionary exactly like the plain 'For' strategy.
    private static bool RequiresIndexer(Strategy strategy)
    {
        return strategy == Strategy.For
            || strategy == Strategy.ForCached
            || strategy == Strategy.ForReversed;
    }

    // Span strategy: only the array exposes a portable zero-copy Span<T> view via
    // AsSpan(). List<T> would need CollectionsMarshal.AsSpan(), which was added in
    // .NET 5 and is NOT available across this project's API compatibility level /
    // Mono profiles (it fails to compile on the targeted Unity versions), so List is
    // deliberately excluded. HashSet/Dictionary have no contiguous view either.
    private static bool SupportsSpan(CollectionKind kind)
    {
        return kind == CollectionKind.Array;
    }

    private static string CountMember(CollectionKind kind)
    {
        switch (kind)
        {
            case CollectionKind.Array: return "Length";
            case CollectionKind.List:  return "Count";
            default: throw new NotImplementedException("No indexer/count for " + kind + ".");
        }
    }

    // Expression that yields a Span<T> over the collection's contiguous backing store.
    // Only reached for kinds where SupportsSpan is true.
    private static string SpanExpr(CollectionSpec coll)
    {
        switch (coll.Kind)
        {
            case CollectionKind.Array: return "data.AsSpan()";
            default: throw new NotImplementedException("No span view for " + coll.Kind + ".");
        }
    }

    private static string FieldType(CollectionSpec coll, ElementType e)
    {
        switch (coll.Kind)
        {
            case CollectionKind.Array:      return e.TypeName + "[]";
            case CollectionKind.List:       return "List<" + e.TypeName + ">";
            case CollectionKind.HashSet:    return "HashSet<" + e.TypeName + ">";
            case CollectionKind.Dictionary: return "Dictionary<" + e.TypeName + ", int>";
            default: throw new NotImplementedException("Field type for " + coll.Kind + " not implemented yet.");
        }
    }

    private static string ForeachVarType(CollectionSpec coll, ElementType e)
    {
        switch (coll.Kind)
        {
            case CollectionKind.Array:      return e.TypeName;
            case CollectionKind.List:       return e.TypeName;
            case CollectionKind.HashSet:    return e.TypeName;
            case CollectionKind.Dictionary: return "KeyValuePair<" + e.TypeName + ", int>";
            default: throw new NotImplementedException("foreach var type for " + coll.Kind + " not implemented yet.");
        }
    }

    // The lazy 'data.Select(a=>a.Value)' projection the Count LINQ case enumerates. The
    // selector reads the payload's Value getter (the Dictionary payload is the key), so the
    // property access is invoked per element; the terminal '.Sum()' then forces a full pass.
    private static string LinqSelectExpr(CollectionSpec coll, ElementType e)
    {
        switch (coll.Kind)
        {
            case CollectionKind.Array:
            case CollectionKind.List:
            case CollectionKind.HashSet:
            case CollectionKind.Dictionary:
                return $"data.Select(a=>{ValueRead(coll, e, "a")})";
            default: throw new NotImplementedException("LINQ select expr for " + coll.Kind + " not implemented yet.");
        }
    }

    // Reads the payload's Value getter from a foreach/lambda/local variable. The Dictionary
    // payload is the key (KeyValuePair.Key); every other kind yields the element directly.
    // The trailing accessor is the element's ValueAccess ('.Value').
    private static string ValueRead(CollectionSpec coll, ElementType e, string varName)
    {
        string payload = coll.Kind == CollectionKind.Dictionary ? varName + ".Key" : varName;
        return payload + e.ValueAccess;
    }

    // Name of the cached selector field backing the LinqCached strategy. Keyed off the element
    // TYPE name (not its case key) so element types that share a field type — structinterface
    // and classinterface both stored as ITestInterface — also share one selector field, matching
    // the single de-duplicated method emitted for that field type.
    private static string LinqSelectorName(ElementType e)
    {
        return e.TypeName + "Selector";
    }

    // Name of the cached selector field backing the ZLinqCached strategy. Distinct from
    // LinqSelectorName so the two cached strategies emit separate fields (no collision) even
    // though the delegate shape is identical; keyed off the element TYPE name for the same
    // shared-field-type reason as LinqSelectorName.
    private static string ZLinqSelectorName(ElementType e)
    {
        return e.TypeName + "ZLinqSelector";
    }

    // -------------------------------------------------------------------------
    // Naming
    // -------------------------------------------------------------------------

    // Per-(element, size) local that holds the built collection in CreateCases. The
    // size suffix keeps the names distinct across the sweep, e.g. "structData_1024".
    private static string LocalName(ElementType e, int size)
    {
        return e.LocalName + "_" + size;
    }

    private static string CaseName(ElementType e, Step step, int size)
    {
        string wl;
        switch (step.Workload)
        {
            case Workload.Count: wl = "Count"; break;
            default: throw new NotImplementedException();
        }
        string st;
        switch (step.Strategy)
        {
            case Strategy.For:     st = "for"; break;
            case Strategy.ForEach: st = "foreach"; break;
            // Count is a real-work group (now reduced with a terminal Sum so it can't
            // short-circuit), so LINQ keeps the upper-case spelling the original
            // hand-written Sum/Where groups used, so CSV keys stay stable.
            case Strategy.Linq:    st = "LINQ"; break;
            // Span/forCached/forReversed/linqCached/zLinq/zLinqCached have no hand-written
            // predecessor, so each uses one consistent lower-case spelling across the group.
            case Strategy.Span:        st = "span"; break;
            case Strategy.ForCached:   st = "forCached"; break;
            case Strategy.ForReversed: st = "forReversed"; break;
            case Strategy.LinqCached:  st = "linqCached"; break;
            case Strategy.ZLinq:       st = "zLinq"; break;
            case Strategy.ZLinqCached: st = "zLinqCached"; break;
            default: throw new NotImplementedException();
        }
        // Size is the trailing axis: {element}_{workload}_{strategy}_{size}, split into the
        // Type/Workload/Strategy/Size CSV columns by BenchmarkCsvWriter.SplitTestCase.
        return $"{e.Key}_{wl}_{st}_{size}";
    }

    private static string MethodName(Step step)
    {
        string wl;
        switch (step.Workload)
        {
            case Workload.Count: wl = "Count"; break;
            default: throw new NotImplementedException();
        }
        string st;
        switch (step.Strategy)
        {
            case Strategy.For:     st = "For"; break;
            case Strategy.ForEach: st = "ForEach"; break;
            case Strategy.Linq:    st = "Linq"; break;
            case Strategy.ZLinq:   st = "ZLinq"; break;
            case Strategy.LinqCached: st = "LinqCached"; break;
            case Strategy.ZLinqCached: st = "ZLinqCached"; break;
            case Strategy.Span:    st = "Span"; break;
            case Strategy.ForCached:   st = "ForCached"; break;
            case Strategy.ForReversed: st = "ForReversed"; break;
            default: throw new NotImplementedException();
        }
        return wl + st;
    }

    private static string GroupComment(Step step)
    {
        string wl;
        switch (step.Workload)
        {
            case Workload.Count: wl = "Count"; break;
            default: throw new NotImplementedException();
        }
        string st;
        switch (step.Strategy)
        {
            case Strategy.For:     st = "For"; break;
            case Strategy.ForEach: st = "Foreach"; break;
            case Strategy.Linq:    st = "LinQ"; break;
            case Strategy.ZLinq:   st = "ZLinq"; break;
            case Strategy.LinqCached: st = "LinqCached"; break;
            case Strategy.ZLinqCached: st = "ZLinqCached"; break;
            case Strategy.Span:    st = "Span"; break;
            case Strategy.ForCached:   st = "ForCached"; break;
            case Strategy.ForReversed: st = "ForReversed"; break;
            default: throw new NotImplementedException();
        }
        return wl + " " + st;
    }
}
