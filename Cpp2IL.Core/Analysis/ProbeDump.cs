using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Diagnostic snapshot of the analysed graph, so a change can be measured before it is merged rather than
/// after. Off unless CPP2IL_SSA_DUMP is set, and an I/O problem is reported to the log instead of being
/// allowed to break the analysis - a probe that crashes the run would be worse than no probe.
/// </summary>
public static class ProbeDump
{
    private static readonly string? Root = Environment.GetEnvironmentVariable("CPP2IL_SSA_DUMP");
    private static readonly int Limit = ParseLimit(Environment.GetEnvironmentVariable("CPP2IL_SSA_DUMP_LIMIT"));
    private static readonly string DumpDirectory = Path.Combine(AppContext.BaseDirectory, "debug", "ssa_dumps");
    private static readonly string SummaryPath = Path.Combine(DumpDirectory, "summary.csv");

    private static int dumpsWritten;
    private static bool limitReported;
    private static bool fallbackReported;
    private static readonly object WriteLock = new();

    /// <summary>The header states what each column means and why the timing column is comparable.</summary>
    private const string SummaryHeader =
        "method,instructions,locals,blocks,blocks_preds_gt_1,back_edges,wordhi_def_not_dominating,time_ms\n" +
        "// time_ms is wall-clock around the method's analysis including probe overhead; the overhead cancels\n" +
        "// when comparing two builds, so a rise between them is the change under test and not the probe.\n";

    public static bool Enabled => Root is { Length: > 0 };

    private static int ParseLimit(string? value)
    {
        if (value is null)
            return 200;

        return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : 0; // 0 or negative means no limit
    }

    /// <summary>
    /// Candidacy is decided once, at the pre-DCE point: DCE can remove the very instruction the marker sits
    /// on, so a method that was not a candidate then must not be dumped afterwards.
    /// </summary>
    public static bool Capture(MethodAnalysisContext method, string phase)
    {
        if (!Enabled)
            return false;

        try
        {
            // the decision is made once, at the first phase, so a method consumes one slot of the limit rather
            // than one per snapshot
            if (phase == "pre-dce")
            {
                method.ProbeDumpAllowed = IsCandidate(method.ControlFlowGraph) && WithinLimit();
            }

            if (!method.ProbeDumpAllowed)
                return false;

            Write(Path.Combine(DumpDirectory, MethodFileName(method) + "." + phase + ".txt"),
                BuildDump(method, phase));

            return true;
        }
        catch (Exception exception)
        {
            ReportOnce(exception);
            return false;
        }
    }

    private static bool WithinLimit()
    {
        if (Limit <= 0)
            return true;

        if (Interlocked.Increment(ref dumpsWritten) > Limit)
        {
            if (!Volatile.Read(ref limitReported))
            {
                Interlocked.Exchange(ref limitReported, true);
                Cpp2IL.Core.Logging.Logger.WarnNewline(
                    $"limit reached ({Limit}), dumps stopped, summary continues", "ProbeDump");
            }

            return false;
        }

        return true;
    }

    /// <summary>Every method contributes a row, candidate or not - the summary is the measurement, not the dump.</summary>
    public static void Summarise(MethodAnalysisContext method, string phase, long timeMilliseconds)
    {
        if (!Enabled)
            return;

        try
        {
            var cfg = method.ControlFlowGraph;
            if (cfg is null)
                return;

            WriteSummaryLine(string.Join(",",
                Csv(method.FullName),
                cfg.Instructions.Count,
                method.Locals.Count,
                cfg.Blocks.Count,
                cfg.Blocks.Count(b => b.Predecessors.Count > 1),
                CountBackEdges(cfg),
                CountUndominatedWordhiStores(method, cfg),
                timeMilliseconds));
        }
        catch (Exception exception)
        {
            ReportOnce(exception);
        }
    }

    /// <summary>
    /// Piece 3's safety criterion: a value may only be read where its definition dominates the read. Counting
    /// the exceptions is what turns a silent skip into something a reviewer can look at.
    /// </summary>
    private static int CountUndominatedWordhiStores(MethodAnalysisContext method, ISILControlFlowGraph cfg)
    {
        var dominators = new DominatorInfo(cfg);
        var definitions = new Dictionary<LocalVariable, Block>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.Destination is LocalVariable destination
                    && destination.Name.StartsWith("wordhi_", StringComparison.Ordinal))
                    definitions[destination] = block;

        if (definitions.Count == 0)
            return 0;

        var offending = 0;

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                foreach (var operand in instruction.Operands)
                    if (operand is LocalVariable used && definitions.TryGetValue(used, out var definedIn)
                        && !dominators.Dominates(definedIn, block))
                        offending++;

        return offending;
    }

    private static long CountBackEdges(ISILControlFlowGraph cfg)
    {
        // a back edge is one whose target dominates its source - the same DominatorInfo Piece 3 relies on
        var dominators = new DominatorInfo(cfg);

        return cfg.Blocks.Sum(block => block.Successors.Count(successor => dominators.Dominates(successor, block)));
    }

    private static bool IsCandidate(ISILControlFlowGraph? cfg) =>
        cfg?.Instructions.Any(instruction =>
            instruction.ToString().IndexOf("punpckl", StringComparison.OrdinalIgnoreCase) >= 0) == true;

    private static string BuildDump(MethodAnalysisContext method, string phase)
    {
        var cfg = method.ControlFlowGraph!;
        var dominators = new DominatorInfo(cfg);
        var builder = new StringBuilder();

        builder.AppendLine($"# {method.FullName} phase={phase}");
        builder.AppendLine($"# instructions={cfg.Instructions.Count} locals={method.Locals.Count} blocks={cfg.Blocks.Count}");

        var index = 0;

        foreach (var block in cfg.Blocks)
        {
            var number = index++;
            builder.AppendLine($"BLOCK #{number} preds={block.Predecessors.Count} succs={block.Successors.Count}" +
                               (block.Successors.Any(s => dominators.Dominates(s, block)) ? " (has back edge out)" : string.Empty));

            foreach (var instruction in block.Instructions)
                builder.AppendLine($"  #{number} {instruction.Index} {instruction.OpCode} | {string.Join(", ", instruction.Operands)}");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Sanitised with the same helper the output formats use, then suffixed with a short hash of the original
    /// name: two names can collapse onto the same characters, and a hash keeps the mapping one-to-one without
    /// any shared state, which matters because bodies are filled in parallel.
    /// </summary>
    private static string MethodFileName(MethodAnalysisContext method)
    {
        var name = method.FullName;
        using var sha1 = SHA1.Create();
        var hash = BitConverter.ToString(sha1.ComputeHash(Encoding.UTF8.GetBytes(name)), 0, 4).Replace("-", string.Empty);

        return $"{MiscUtils.CleanPathElement(name)}-{hash}";
    }

    private static string Csv(string value) => value.Contains(',') ? $"\"{value}\"" : value;

    private static void WriteSummaryLine(string line)
    {
        lock (WriteLock)
        {
            Directory.CreateDirectory(DumpDirectory);

            if (!File.Exists(SummaryPath))
                File.WriteAllText(SummaryPath, SummaryHeader);

            File.AppendAllText(SummaryPath, line + Environment.NewLine);
        }
    }

    private static void Write(string path, string content)
    {
        lock (WriteLock)
        {
            Directory.CreateDirectory(DumpDirectory);
            File.WriteAllText(path, content);
        }
    }

    private static void ReportOnce(Exception exception) =>
        Cpp2IL.Core.Logging.Logger.WarnNewline($"probe dump disabled after an I/O problem: {exception.Message}", "ProbeDump");

    /// <summary>Called once the corpus has been walked, so an empty candidate set is never mistaken for a broken marker.</summary>
    public static void ReportIfNoCandidates()
    {
        if (Enabled && !fallbackReported && Volatile.Read(ref dumpsWritten) == 0)
        {
            Interlocked.Exchange(ref fallbackReported, true);
            Cpp2IL.Core.Logging.Logger.WarnNewline(
                "marker filter empty - no method contained \"punpckl\"; the name-based fallback has to decide whether the marker broke",
                "ProbeDump");
        }
    }
}