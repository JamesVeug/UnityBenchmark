using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Code generator for the reflection-vs-direct-reference benchmark.
///
/// One spec table (<see cref="s_members"/>, built by <see cref="BuildMembers"/>) is the
/// single source of truth: editing the axis arrays below it — or the body templates in the
/// emitter region — and re-running the generator rewrites the benchmark. Run it via
/// <c>Tools ▸ Benchmarks ▸ Generate Reflection Benchmarks</c>, or headlessly in the build
/// matrix with <c>-executeMethod ReflectionBenchmarkGenerator.Generate</c>.
///
/// Unlike the loop-strategy generator, this emits a single file with no collection/element
/// sweep. The matrix crosses: member kind (method/property/field) x payload type
/// (int/string) x access modifier (private/protected/public/internal) x access strategy
/// (direct/reflectionWorst/reflectionCached/reflectionCachedNull/reflectionCachedArray/
/// reflectionCachedArrayEmpty) — plus, for methods only, parameter count (0/1/2).
/// </summary>
public static class ReflectionBenchmarkGenerator
{
    // Output folder for the generated runtime script (project-relative). Must match where
    // the tracked generated file lives so a re-run overwrites it in place.
    private const string k_outputDir = "Assets/Scripts/Benchmarks/Generated/Reflection";

    [MenuItem("Benchmarks/Generate Reflection Benchmarks")]
    public static void Generate()
    {
        Directory.CreateDirectory(k_outputDir);

        string source = Emit();
        string path = Path.Combine(k_outputDir, "ReflectionBenchmark.cs");
        File.WriteAllText(path, source);
        Debug.Log($"[ReflectionBenchmarkGenerator] wrote {path} ({source.Length} bytes)");

        AssetDatabase.Refresh();
        Debug.Log("[ReflectionBenchmarkGenerator] done.");
    }

    // -------------------------------------------------------------------------
    // Spec model
    // -------------------------------------------------------------------------

    private enum Kind { Method, Property, Field }
    private enum Op { Invoke, Get, Set }
    private enum Payload { Int, String }
    private enum Modifier { Private, Protected, Public, Internal }

    // Direct access to a Private/Protected member of a nested private class does NOT
    // compile from the enclosing class (confirmed: C# only special-cases private/protected
    // access for code INSIDE the nested type looking OUT at its container, not the reverse —
    // CS0122 on the other direction). Internal and Public members of a nested type ARE
    // directly accessible from the enclosing type (Internal because both are in the same
    // assembly; Public trivially). So "direct" is only emitted for Public/Internal members —
    // for Private/Protected, reflection is the only way in, which is exactly the point.
    //
    // ReflectionCachedArray (MethodInfo/PropertyInfo/FieldInfo cached AND the object[] args
    // array cached/reused from a project-owned field) only applies to Method Invoke:
    // PropertyInfo.GetValue/SetValue and FieldInfo.GetValue/SetValue take a single object value,
    // not an array, so there is no separate "array" tier to cache for Get/Set — ReflectionCached
    // is already their best case. Applies to every parameter count, each reusing its own shared
    // pre-built object[] field (see EmitFields): s_args1Int/s_args2Int/etc. for 1/2-param methods,
    // s_args0Int (a zero-length array) for 0-param ones.
    //
    // ReflectionCachedNull is a 0-parameter-method-only variant: every OTHER strategy now
    // passes an empty object[] for a 0-param call rather than null (see ArgsExpr), so this one
    // exists specifically to keep a "pass null" data point in the comparison — cached MemberInfo
    // lookup, but Invoke's args is literally null. Doesn't apply to 1/2-param methods: Invoke
    // throws TargetParameterCountException if you pass null args to a method that has parameters.
    //
    // ReflectionCachedArrayEmpty is also 0-parameter-method-only: same cached MemberInfo as
    // ReflectionCachedArray, but the args array is the BCL's own shared Array.Empty<object>()
    // singleton instead of the project-owned s_args0Int field — comparing "cache your own empty
    // array" against "reuse the runtime's". Kept 0-param-only for the same reason ReflectionCached
    // Array's cached fields are per-shape: there's no equivalent BCL singleton for a 1/2-length
    // args array with specific values baked in, so this comparison only makes sense at length 0.
    private enum Strategy
    {
        Direct, ReflectionWorst, ReflectionCached, ReflectionCachedNull, ReflectionCachedArray,
        ReflectionCachedArrayEmpty
    }

    /// <summary>One member/operation/payload/modifier(/param-count) combination to benchmark
    /// against every applicable access strategy.</summary>
    private sealed class MemberSpec
    {
        public Kind Kind;
        public Op Op;
        public Payload Payload;
        public Modifier Modifier;
        public int ParamCount;  // Method only; 0 for Property/Field.
        public string TypeKey;  // case-name Type segment, e.g. "method1intpublic"
    }

    // Modifier order matches the order requested: Private, Protected, Public, Internal.
    private static readonly Modifier[] s_modifiers =
        { Modifier.Private, Modifier.Protected, Modifier.Public, Modifier.Internal };

    private static readonly Payload[] s_payloads = { Payload.Int, Payload.String };

    private static readonly int[] s_methodParamCounts = { 0, 1, 2 };

    // Built (not hand-listed) — method x property x field, each crossed with payload x
    // modifier(x param count for methods), is 84 + 40 + 40 = 164 entries, too many to
    // maintain as a literal array without drift. Order: methods (by param count, then
    // payload, then modifier), then properties (Get immediately followed by its Set), then
    // fields (same Get/Set pairing) — matches the case-list order the CSV rows follow.
    private static readonly MemberSpec[] s_members = BuildMembers();

    private static MemberSpec[] BuildMembers()
    {
        var list = new List<MemberSpec>();

        foreach (int paramCount in s_methodParamCounts)
        foreach (Payload payload in s_payloads)
        foreach (Modifier modifier in s_modifiers)
        {
            list.Add(new MemberSpec
            {
                Kind = Kind.Method, Op = Op.Invoke, Payload = payload, Modifier = modifier,
                ParamCount = paramCount,
                TypeKey = $"method{paramCount}{PayloadKey(payload)}{ModifierKeyword(modifier)}",
            });
        }

        foreach (Payload payload in s_payloads)
        foreach (Modifier modifier in s_modifiers)
        {
            string typeKey = $"property{PayloadKey(payload)}{ModifierKeyword(modifier)}";
            list.Add(new MemberSpec { Kind = Kind.Property, Op = Op.Get, Payload = payload, Modifier = modifier, TypeKey = typeKey });
            list.Add(new MemberSpec { Kind = Kind.Property, Op = Op.Set, Payload = payload, Modifier = modifier, TypeKey = typeKey });
        }

        foreach (Payload payload in s_payloads)
        foreach (Modifier modifier in s_modifiers)
        {
            string typeKey = $"field{PayloadKey(payload)}{ModifierKeyword(modifier)}";
            list.Add(new MemberSpec { Kind = Kind.Field, Op = Op.Get, Payload = payload, Modifier = modifier, TypeKey = typeKey });
            list.Add(new MemberSpec { Kind = Kind.Field, Op = Op.Set, Payload = payload, Modifier = modifier, TypeKey = typeKey });
        }

        return list.ToArray();
    }

    // The strategies applicable to one member: Direct only for Public/Internal (see the
    // Strategy enum comment); ReflectionCachedArray for every Method Invoke (any param count);
    // ReflectionCachedNull and ReflectionCachedArrayEmpty only for 0-parameter Method Invoke.
    private static Strategy[] StrategiesFor(MemberSpec m)
    {
        var strategies = new List<Strategy>();
        if (m.Modifier == Modifier.Public || m.Modifier == Modifier.Internal)
            strategies.Add(Strategy.Direct);
        strategies.Add(Strategy.ReflectionWorst);
        strategies.Add(Strategy.ReflectionCached);
        if (m.Kind == Kind.Method)
            strategies.Add(Strategy.ReflectionCachedArray);
        if (m.Kind == Kind.Method && m.ParamCount == 0)
        {
            strategies.Add(Strategy.ReflectionCachedNull);
            strategies.Add(Strategy.ReflectionCachedArrayEmpty);
        }
        return strategies.ToArray();
    }

    // -------------------------------------------------------------------------
    // Emitter
    // -------------------------------------------------------------------------

    private const string Tab = "\t";

    private static string Emit()
    {
        var sb = new StringBuilder();

        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("//   Generated by Assets/Editor/ReflectionBenchmarkGenerator.cs. Do not edit by hand —");
        sb.AppendLine("//   change the spec or templates in the generator and re-run it.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Diagnostics;"); // Stopwatch
        sb.AppendLine("using System.Reflection;");  // MethodInfo/PropertyInfo/FieldInfo/BindingFlags
        sb.AppendLine();

        EmitHeaderComment(sb);
        sb.AppendLine("public class ReflectionBenchmark : BenchmarkBase");
        sb.AppendLine("{");

        sb.AppendLine($"{Tab}protected override string BenchmarkName    => \"Reflection vs Direct\";");
        sb.AppendLine($"{Tab}protected override string CsvFileName      => \"ReflectionBenchmarks.csv\";");
        sb.AppendLine($"{Tab}protected override string BaselineCaseName => \"method0intpublic_Invoke_direct\";");
        // direct/reflectionWorst/reflectionCached/reflectionCachedNull/reflectionCachedArray/
        // reflectionCachedArrayEmpty are a small set of named alternatives to compare directly,
        // not an ordered axis worth charting as columns, so this uses the labeled-rows layout:
        // one row per (Type, Workload, Strategy) case, each with its own Time (ms) and Allocated
        // (megabytes). See BenchmarkBase.PivotStrategyRows / BenchmarkCsvWriter.WriteLabeled.
        sb.AppendLine($"{Tab}protected override bool   PivotStrategyRows => true;");
        sb.AppendLine();

        EmitFields(sb);
        sb.AppendLine();
        EmitCreateCases(sb);
        sb.AppendLine();
        EmitNestedTypes(sb);
        EmitCaseMethods(sb);

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitHeaderComment(StringBuilder sb)
    {
        string[] lines =
        {
            "Benchmark comparing direct member access against <see cref=\"System.Reflection\"/>",
            "for invoking an instance method (0/1/2 parameters), and getting/setting an",
            "instance property and field — each measured for an int (value type) and a string",
            "(reference type) payload, crossed with every access modifier.",
            "",
            "Access strategies:",
            "  - direct                 : the plain reference. Only emitted for Public/Internal",
            "                              members — direct access to a Private/Protected member",
            "                              of a nested private class does not compile from the",
            "                              enclosing class, so reflection is the only way in for",
            "                              those, which is exactly the case this benchmark exists",
            "                              to measure.",
            "  - reflectionWorst        : no caching at all — GetType().GetMethod/GetProperty/",
            "                              GetField(name, flags) re-resolves the MemberInfo by",
            "                              name on every call, and a fresh object[] args array",
            "                              is allocated every call (a fresh, empty object[0] for",
            "                              0-param methods — not null; see below).",
            "  - reflectionCached       : the MemberInfo is resolved once outside the timed loop",
            "                              and reused across every call; every call still",
            "                              allocates a fresh object[] args array (again object[0],",
            "                              not null, for 0-param methods).",
            "  - reflectionCachedArray  : Method Invoke only, every parameter count. Same cached",
            "                              MemberInfo, but the args array is ALSO resolved once",
            "                              and reused across every call, from its own dedicated",
            "                              project-owned field per shape (see EmitFields):",
            "                              s_args1Int/s_args2Int/etc. for 1/2-param methods,",
            "                              s_args0Int (a zero-length array) for 0-param ones. Not",
            "                              emitted for Get/Set — GetValue/SetValue take a single",
            "                              value, not an array, so there is nothing further to",
            "                              cache beyond reflectionCached.",
            "  - reflectionCachedNull   : 0-parameter Method Invoke only. Same cached MemberInfo,",
            "                              but passes literal null as Invoke's args (Invoke throws",
            "                              TargetParameterCountException if you pass null to a",
            "                              method that actually has parameters, so this strategy",
            "                              cannot exist for 1/2-param methods). Exists to keep a",
            "                              \"pass null\" data point once every other strategy",
            "                              switched to passing an empty array for 0-param calls.",
            "  - reflectionCachedArrayEmpty : 0-parameter Method Invoke only. Same cached MemberInfo",
            "                              as reflectionCachedArray, but the args array is the",
            "                              BCL's own shared Array.Empty&lt;object&gt;() singleton",
            "                              instead of the project-owned s_args0Int field —",
            "                              comparing \"cache your own empty array\" against \"reuse",
            "                              the runtime's\". Kept 0-param-only: there is no BCL",
            "                              singleton equivalent for a 1/2-length args array with",
            "                              specific values baked in, so the comparison only makes",
            "                              sense at length 0.",
            "",
            "The modifier axis (private/protected/public/internal) drives the BindingFlags a",
            "reflection lookup needs: Public members are found via BindingFlags.Public, every",
            "other modifier via BindingFlags.NonPublic (reflection has no distinct flag for",
            "protected/internal vs. private — they are all \"non-public\" to GetMethod/",
            "GetProperty/GetField).",
            "",
            "The int/string payload axis isolates boxing cost: Invoke/GetValue/SetValue allocate",
            "an object[] args array (or box the return) either way, but only the int path also",
            "boxes the value itself onto the heap — the string path is already a reference.",
            "method0intpublic_Invoke_direct is the baseline.",
        };
        sb.AppendLine("/// <summary>");
        foreach (string line in lines)
            sb.AppendLine(line.Length == 0 ? "///" : $"/// {line}");
        sb.AppendLine("/// </summary>");
    }

    // Configuration shared by every case method below: the target instance, the arguments
    // each strategy passes, the BindingFlags each modifier needs, and the MemberInfo the
    // cached strategies reuse across every call (resolved once, at class load, rather than
    // per call). Static fields rather than CreateCases() locals so each case body can be a
    // plain named method referenced by method group — no lambda/anonymous-method closures.
    private static void EmitFields(StringBuilder sb)
    {
        sb.AppendLine($"{Tab}private static readonly ReflectionTarget s_target = new ReflectionTarget();");
        sb.AppendLine($"{Tab}private static readonly int s_intArg = 41;");
        sb.AppendLine($"{Tab}private static readonly string s_stringArg = \"abc\";");
        sb.AppendLine();
        // Cached per-shape args arrays for the reflectionCachedArray strategy — shared across
        // every method with the same (param count, payload) shape, since Invoke only reads them
        // (no ref/out params here), so reuse across different methods is safe. s_args0Int covers
        // every 0-param method regardless of payload — a length-0 array has no payload-dependent
        // contents, so one field suffices (contrast reflectionCachedArrayEmpty, which reuses the
        // BCL's own Array.Empty<object>() singleton instead of this project-owned field).
        sb.AppendLine($"{Tab}private static readonly object[] s_args0Int = new object[0];");
        sb.AppendLine($"{Tab}private static readonly object[] s_args1Int = {{ s_intArg }};");
        sb.AppendLine($"{Tab}private static readonly object[] s_args1String = {{ s_stringArg }};");
        sb.AppendLine($"{Tab}private static readonly object[] s_args2Int = {{ s_intArg, s_intArg }};");
        sb.AppendLine($"{Tab}private static readonly object[] s_args2String = {{ s_stringArg, s_stringArg }};");
        sb.AppendLine();
        sb.AppendLine($"{Tab}private static readonly BindingFlags s_publicFlags = BindingFlags.Public | BindingFlags.Instance;");
        sb.AppendLine($"{Tab}private static readonly BindingFlags s_nonPublicFlags = BindingFlags.NonPublic | BindingFlags.Instance;");
        sb.AppendLine();

        // One cached MethodInfo/PropertyInfo/FieldInfo per underlying member — Get and Set
        // MemberSpecs for the same property/field share one member, so de-duplicate by member
        // name (otherwise the same field would be declared twice: CS0102). The member name is
        // emitted as a plain string literal, not nameof(ReflectionTarget.Member) — nameof still
        // performs full accessibility checking on the referenced member even though it only
        // needs the name as a string, so it fails to compile (CS0122) for Private/Protected
        // members exactly like a real member access would. A literal has no such restriction.
        var emitted = new HashSet<string>();
        foreach (MemberSpec m in s_members)
        {
            string member = ReflectedMemberName(m);
            if (!emitted.Add(member))
                continue;

            string infoType = InfoTypeName(m.Kind);
            string infoCall = InfoCallName(m.Kind);
            string flags = BindingFlagsField(m.Modifier);
            sb.AppendLine(
                $"{Tab}private static readonly {infoType} {CachedInfoField(m)} = " +
                $"typeof(ReflectionTarget).{infoCall}(\"{member}\", {flags});");
        }
    }

    private static void EmitCreateCases(StringBuilder sb)
    {
        sb.AppendLine($"{Tab}protected override BenchmarkCase[] CreateCases()");
        sb.AppendLine($"{Tab}{{");
        sb.AppendLine($"{Tab}{Tab}return new[]");
        sb.AppendLine($"{Tab}{Tab}{{");

        foreach (MemberSpec m in s_members)
        {
            sb.AppendLine();
            sb.AppendLine($"{Tab}{Tab}{Tab}// {m.TypeKey} / {OpName(m.Op)}");
            foreach (Strategy strategy in StrategiesFor(m))
            {
                string name = CaseName(m, strategy);
                // Method-group conversion, not a lambda: each case body is its own named
                // method (emitted by EmitCaseMethods) with the exact Func<Stopwatch, double>
                // shape BenchmarkCase.Run expects.
                sb.AppendLine($"{Tab}{Tab}{Tab}new BenchmarkCase(\"{name}\", {MethodName(m, strategy)}),");
            }
        }

        sb.AppendLine($"{Tab}{Tab}}};");
        sb.AppendLine($"{Tab}}}");
    }

    // Emits the ReflectionTarget nested class: one member per unique (Kind, Payload,
    // Modifier[, ParamCount]) combination — Get/Set MemberSpecs for the same property/field
    // share one declared member, so de-duplicate by member name (same reasoning as
    // EmitFields). Not sealed: a sealed type with a protected member is legal but triggers
    // CS0628 ("new protected member declared in sealed type"); the protected members here are
    // genuine test data; not usually meant to be overridden, so the warning would be noise.
    private static void EmitNestedTypes(StringBuilder sb)
    {
        sb.AppendLine($"{Tab}// Members crossed across payload (int/string), access modifier, and — for");
        sb.AppendLine($"{Tab}// methods — parameter count, so boxing cost, BindingFlags cost, and args-array");
        sb.AppendLine($"{Tab}// cost can each be isolated on their own axis.");
        sb.AppendLine($"{Tab}private class ReflectionTarget");
        sb.AppendLine($"{Tab}{{");

        var emitted = new HashSet<string>();
        foreach (MemberSpec m in s_members)
        {
            string member = ReflectedMemberName(m);
            if (!emitted.Add(member))
                continue;

            string modifier = ModifierKeyword(m.Modifier);
            string type = TypeName(m.Payload);

            switch (m.Kind)
            {
                case Kind.Method:
                    sb.AppendLine($"{Tab}{Tab}{modifier} {type} {member}({MethodParams(m)}) => {MethodBodyExpr(m)};");
                    break;

                case Kind.Property:
                {
                    string init = m.Payload == Payload.String ? " = \"seed\";" : "";
                    sb.AppendLine($"{Tab}{Tab}{modifier} {type} {member} {{ get; set; }}{init}");
                    break;
                }

                case Kind.Field:
                {
                    string init = m.Payload == Payload.String ? " = \"seed\"" : "";
                    sb.AppendLine($"{Tab}{Tab}{modifier} {type} {member}{init};");
                    break;
                }
            }
        }

        sb.AppendLine($"{Tab}}}");
        sb.AppendLine();
    }

    // One named method per case, matching BenchmarkCase.Run's Func<Stopwatch, double> shape
    // exactly, so CreateCases() references it as a plain method group (no lambda).
    private static void EmitCaseMethods(StringBuilder sb)
    {
        foreach (MemberSpec m in s_members)
        {
            foreach (Strategy strategy in StrategiesFor(m))
            {
                sb.AppendLine();
                sb.AppendLine($"{Tab}private static double {MethodName(m, strategy)}(Stopwatch stopwatch)");
                sb.AppendLine($"{Tab}{{");
                foreach (string line in CaseBody(m, strategy))
                    sb.AppendLine(line.Length == 0 ? "" : $"{Tab}{Tab}{line}");
                sb.AppendLine($"{Tab}}}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Case bodies
    // -------------------------------------------------------------------------

    private static string[] CaseBody(MemberSpec m, Strategy strategy)
    {
        switch (m.Op)
        {
            case Op.Invoke: return InvokeBody(m, strategy);
            case Op.Get:    return GetBody(m, strategy);
            case Op.Set:    return SetBody(m, strategy);
            default: throw new NotImplementedException();
        }
    }

    // Each body performs a SINGLE pass and brackets it with stopwatch.Start()/Stop()
    // (BenchmarkBase.Measure drives the repeat count), matching the loop benchmarks'
    // convention. Set bodies read the member back AFTER Stop() purely so the return value
    // keeps the write alive for s_sink — that read-back is deliberately untimed.

    private static string[] InvokeBody(MemberSpec m, Strategy strategy)
    {
        string member = ReflectedMemberName(m);
        string resultType = TypeName(m.Payload);
        string returnExpr = m.Payload == Payload.Int ? "result" : "result.Length";

        switch (strategy)
        {
            case Strategy.Direct:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = ({resultType})s_target.{member}({DirectArgsExpr(m)});",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionWorst:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = ({resultType})s_target.GetType().GetMethod(\"{member}\", {BindingFlagsField(m.Modifier)}).Invoke(s_target, {ArgsExpr(m, strategy)});",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionCached:
            case Strategy.ReflectionCachedNull:
            case Strategy.ReflectionCachedArray:
            case Strategy.ReflectionCachedArrayEmpty:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = ({resultType}){CachedInfoField(m)}.Invoke(s_target, {ArgsExpr(m, strategy)});",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            default: throw new NotImplementedException();
        }
    }

    private static string[] GetBody(MemberSpec m, Strategy strategy)
    {
        string member = ReflectedMemberName(m);
        string accessExpr = $"s_target.{member}";
        string resultType = TypeName(m.Payload);
        string returnExpr = m.Payload == Payload.Int ? "result" : "result.Length";
        string infoCall = InfoCallName(m.Kind);

        switch (strategy)
        {
            case Strategy.Direct:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = {accessExpr};",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionWorst:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = ({resultType})s_target.GetType().{infoCall}(\"{member}\", {BindingFlagsField(m.Modifier)}).GetValue(s_target);",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionCached:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{resultType} result = ({resultType}){CachedInfoField(m)}.GetValue(s_target);",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            default: throw new NotImplementedException($"Get has no {strategy} case.");
        }
    }

    private static string[] SetBody(MemberSpec m, Strategy strategy)
    {
        string member = ReflectedMemberName(m);
        string accessExpr = $"s_target.{member}";
        string arg = ArgLocal(m.Payload);
        // The post-Stop() return value only needs to keep the write "alive" for s_sink; it does
        // NOT need to read back through the target — a write to a member of s_target (reachable
        // via a static field) is never proven dead by a real JIT even without a read-back, and
        // reading back via accessExpr would need direct access that Private/Protected members
        // don't have. Returning the already-known arg value sidesteps that entirely.
        string returnExpr = m.Payload == Payload.Int ? arg : $"{arg}.Length";
        string infoCall = InfoCallName(m.Kind);

        switch (strategy)
        {
            case Strategy.Direct:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{accessExpr} = {arg};",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionWorst:
                return new[]
                {
                    "stopwatch.Start();",
                    $"s_target.GetType().{infoCall}(\"{member}\", {BindingFlagsField(m.Modifier)}).SetValue(s_target, {arg});",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            case Strategy.ReflectionCached:
                return new[]
                {
                    "stopwatch.Start();",
                    $"{CachedInfoField(m)}.SetValue(s_target, {arg});",
                    "stopwatch.Stop();",
                    $"return {returnExpr};",
                };

            default: throw new NotImplementedException($"Set has no {strategy} case.");
        }
    }

    // Args expression for the "direct" strategy's plain call site, e.g. "" / "s_intArg" /
    // "s_intArg, s_intArg" — the same constant repeated ParamCount times (functional
    // correctness of the values is irrelevant; only the reflection overhead is measured).
    private static string DirectArgsExpr(MemberSpec m)
    {
        string arg = ArgLocal(m.Payload);
        var items = new StringBuilder();
        for (int i = 0; i < m.ParamCount; i++)
        {
            if (i > 0) items.Append(", ");
            items.Append(arg);
        }
        return items.ToString();
    }

    // Args expression Invoke receives.
    //   - reflectionCachedNull always passes literal null (0-param methods only — see
    //     StrategiesFor; Invoke would throw TargetParameterCountException for a method that
    //     actually has parameters).
    //   - reflectionCachedArray reuses a cached, project-owned array field for the method's
    //     shape (see EmitFields): s_args0Int for 0-param methods (one field regardless of
    //     payload — an empty array has no payload-dependent contents), s_args1Int/s_args2Int/
    //     etc. for 1/2-param ones.
    //   - reflectionCachedArrayEmpty (0-param methods only) uses the BCL's own shared
    //     Array.Empty&lt;object&gt;() singleton instead — the same idea as reflectionCachedArray's
    //     0-param case, but reusing the runtime's cached empty array rather than a project field.
    //   - Every other strategy (reflectionWorst, reflectionCached) allocates a fresh object[]
    //     every call — including a fresh, empty "new object[0]" for 0-param methods, not null;
    //     that's what distinguishes them from reflectionCachedNull.
    private static string ArgsExpr(MemberSpec m, Strategy strategy)
    {
        if (strategy == Strategy.ReflectionCachedNull)
            return "null"; // only ever requested for 0-param methods (see StrategiesFor)

        if (strategy == Strategy.ReflectionCachedArrayEmpty)
            return "Array.Empty<object>()"; // only ever requested for 0-param methods (see StrategiesFor)

        if (strategy == Strategy.ReflectionCachedArray)
        {
            // s_args0Int, not CachedArgsArrayField(0, payload) — there is only one 0-param
            // field (no separate Int/String variant; see EmitFields), so paramCount 0 is
            // special-cased here rather than going through the normal per-shape naming.
            return m.ParamCount == 0
                ? "s_args0Int"
                : CachedArgsArrayField(m.ParamCount, m.Payload);
        }

        if (m.ParamCount == 0)
            return "new object[0]";

        string arg = ArgLocal(m.Payload);
        var items = new StringBuilder();
        for (int i = 0; i < m.ParamCount; i++)
        {
            if (i > 0) items.Append(", ");
            items.Append(arg);
        }
        return $"new object[] {{ {items} }}";
    }

    private static string CachedArgsArrayField(int paramCount, Payload payload)
    {
        return $"s_args{paramCount}{(payload == Payload.Int ? "Int" : "String")}";
    }

    // -------------------------------------------------------------------------
    // ReflectionTarget member bodies
    // -------------------------------------------------------------------------

    private static string MethodParams(MemberSpec m)
    {
        string type = TypeName(m.Payload);
        var parts = new List<string>();
        for (int i = 0; i < m.ParamCount; i++)
            parts.Add($"{type} p{i}");
        return string.Join(", ", parts);
    }

    // Trivial bodies — the point is the reflection call shape, not the computation. 1-param
    // reads its argument (so it isn't provably unused); 2-param combines both.
    private static string MethodBodyExpr(MemberSpec m)
    {
        if (m.Payload == Payload.Int)
        {
            switch (m.ParamCount)
            {
                case 0: return "IntFieldPrivate";
                case 1: return "p0 + IntFieldPrivate";
                case 2: return "p0 + p1";
            }
        }
        else
        {
            return "StringFieldPrivate"; // Don't allocate!
        }
        throw new NotImplementedException($"No method body for param count {m.ParamCount}.");
    }

    // -------------------------------------------------------------------------
    // Naming
    // -------------------------------------------------------------------------

    // The actual C# member name on ReflectionTarget that the reflection strategies look up
    // by name and the direct strategy references unqualified.
    private static string ReflectedMemberName(MemberSpec m)
    {
        string payload = m.Payload == Payload.Int ? "Int" : "String";
        string modifier = ModifierPascal(m.Modifier);
        switch (m.Kind)
        {
            case Kind.Method:   return $"Method{m.ParamCount}{payload}{modifier}";
            case Kind.Property: return $"{payload}Property{modifier}";
            case Kind.Field:    return $"{payload}Field{modifier}";
            default: throw new NotImplementedException();
        }
    }

    // Name of the static field holding the once-resolved MethodInfo/PropertyInfo/FieldInfo
    // that the cached strategies reuse across every call (see EmitFields).
    private static string CachedInfoField(MemberSpec m)
    {
        string name = ReflectedMemberName(m);
        return "s_" + char.ToLowerInvariant(name[0]) + name.Substring(1) + "Info";
    }

    private static string InfoTypeName(Kind kind)
    {
        switch (kind)
        {
            case Kind.Method:   return "MethodInfo";
            case Kind.Property: return "PropertyInfo";
            case Kind.Field:    return "FieldInfo";
            default: throw new NotImplementedException();
        }
    }

    private static string InfoCallName(Kind kind)
    {
        switch (kind)
        {
            case Kind.Method:   return "GetMethod";
            case Kind.Property: return "GetProperty";
            case Kind.Field:    return "GetField";
            default: throw new NotImplementedException();
        }
    }

    // Reflection has no separate BindingFlags value for protected/internal vs. private —
    // GetMethod/GetProperty/GetField only distinguish Public from everything else.
    private static string BindingFlagsField(Modifier modifier)
    {
        return modifier == Modifier.Public ? "s_publicFlags" : "s_nonPublicFlags";
    }

    private static string ModifierKeyword(Modifier modifier)
    {
        switch (modifier)
        {
            case Modifier.Private:   return "private";
            case Modifier.Protected: return "protected";
            case Modifier.Public:    return "public";
            case Modifier.Internal:  return "internal";
            default: throw new NotImplementedException();
        }
    }

    private static string ModifierPascal(Modifier modifier)
    {
        switch (modifier)
        {
            case Modifier.Private:   return "Private";
            case Modifier.Protected: return "Protected";
            case Modifier.Public:    return "Public";
            case Modifier.Internal:  return "Internal";
            default: throw new NotImplementedException();
        }
    }

    private static string PayloadKey(Payload payload) => payload == Payload.Int ? "int" : "string";

    private static string ArgLocal(Payload payload) => payload == Payload.Int ? "s_intArg" : "s_stringArg";

    private static string TypeName(Payload payload) => payload == Payload.Int ? "int" : "string";

    private static string OpName(Op op)
    {
        switch (op)
        {
            case Op.Invoke: return "Invoke";
            case Op.Get:    return "Get";
            case Op.Set:    return "Set";
            default: throw new NotImplementedException();
        }
    }

    private static string StrategyName(Strategy strategy)
    {
        switch (strategy)
        {
            case Strategy.Direct:                     return "direct";
            case Strategy.ReflectionWorst:             return "reflectionWorst";
            case Strategy.ReflectionCached:            return "reflectionCached";
            case Strategy.ReflectionCachedNull:        return "reflectionCachedNull";
            case Strategy.ReflectionCachedArray:       return "reflectionCachedArray";
            case Strategy.ReflectionCachedArrayEmpty:  return "reflectionCachedArrayEmpty";
            default: throw new NotImplementedException();
        }
    }

    // Case name: {type}_{workload}_{strategy}, split into the Type/Workload/Strategy CSV
    // columns by BenchmarkCsvWriter.SplitTestCase. No size segment (Size stays blank) — this
    // isn't a size-swept benchmark.
    private static string CaseName(MemberSpec m, Strategy strategy)
    {
        return $"{m.TypeKey}_{OpName(m.Op)}_{StrategyName(strategy)}";
    }

    // Name of the emitted method backing one (MemberSpec, Strategy) case — referenced by
    // CreateCases() as a method group, e.g. "Run_method0intpublic_Invoke_Direct".
    private static string MethodName(MemberSpec m, Strategy strategy)
    {
        return $"Run_{m.TypeKey}_{OpName(m.Op)}_{Capitalize(StrategyName(strategy))}";
    }

    private static string Capitalize(string s) => char.ToUpperInvariant(s[0]) + s.Substring(1);
}
