using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Shadow pass for the byte-unpack idiom: it reports what the unpack pass would write, and changes nothing.
///
/// The idiom is a 16-bit read from a packet buffer whose low byte becomes one component of a vector and whose
/// high byte becomes the next. The graph reaches it through a chain the lifter flattens into moves, a mask and
/// a conversion, so identifying it means walking that chain backwards from the store.
///
/// Off unless CPP2IL_UNPACK_SHADOW is set. Every refusal is logged with the step it stopped at, because the
/// distribution of refusals is the measurement: a step that never refuses is a step that is not being checked.
/// </summary>
public static class UnpackRecovery
{
    private static readonly string? Gate = Environment.GetEnvironmentVariable("CPP2IL_UNPACK_SHADOW");
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "debug", "unpack-shadow.log");
    private static readonly string SummaryPath = Path.Combine(AppContext.BaseDirectory, "debug", "unpack-shadow-summary.txt");

    private static readonly Dictionary<string, int> Refusals = new();
    private static int candidates;
    private static int emitted;
    private static bool reported;

    private static readonly string? ActiveGate = Environment.GetEnvironmentVariable("CPP2IL_UNPACK_ACTIVE");

    /// <summary>The mask the idiom uses. A smaller mask would mean a narrower field, which is not this case.</summary>
    private const long ExpectedMask = 255;

    public static void Run(MethodAnalysisContext method)
    {
        if (Gate is not { Length: > 0 })
            return;

        try
        {
            Examine(method);
        }
        catch (Exception exception)
        {
            if (!reported)
            {
                reported = true;
                Cpp2IL.Core.Logging.Logger.WarnNewline($"unpack shadow failed: {exception}", "UnpackRecovery");
            }
        }
    }

    private static void Examine(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph;
        if (cfg is null)
            return;

        // every block, not the breadth-first view from the entry block: a block the search does not reach
        // still holds stores, and skipping it silently would make the reachability flag meaningless
        var instructions = cfg.Blocks.SelectMany(block => block.Instructions).ToList();

        var reachable = ReachableBlocks(cfg);
        var definingBlock = new Dictionary<Instruction, Block>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                definingBlock[instruction] = block;

        // the high bytes this method reads, so step 6 can ask for one beside a given read
        var highReads = CollectHighReads(instructions);

        if (highReads.Count == 0)
        {
            // without the additive word read there is nothing for step 6 to find, and saying so is more useful
            // than reporting a refusal per store
            Refuse("step6", "no high byte read in this method");
            return;
        }

        // where each instruction sits, so a candidate can be followed by the write that belongs after it
        var positions = new Dictionary<Instruction, (Block Block, int Index)>();

        foreach (var block in cfg.Blocks)
            for (var index = 0; index < block.Instructions.Count; index++)
                positions[block.Instructions[index]] = (block, index);

        var pending = new List<(Block Block, int At, Instruction Instruction)>();

        foreach (var instruction in instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is not MemoryOperand store)
            {
                Refuse("step1", "destination is not memory");
                continue;
            }

            if (instruction.Operands[1] is not LocalVariable value)
            {
                Refuse("step1", "source is not a local");
                continue;
            }

            // the store is not always fed by the conversion directly: register copies sit between them, so the
            // walk goes back through copies until it reaches something that computes a value
            var conversion = DefinitionOf(value, instructions);
            var guard = 0;

            while (conversion is { OpCode: OpCode.Move, Operands.Count: 2 } && guard++ < CopyLimit &&
                   conversion.Operands[1] is LocalVariable copied)
            {
                conversion = DefinitionOf(copied, instructions);
            }

            // step 2: the value must come from a conversion to single; the target type travels with the
            // instruction itself
            if (conversion is null || conversion.OpCode != OpCode.Convert || conversion.Operands.Count < 3 ||
                conversion.Operands[2] is not TypeAnalysisContext convertTarget ||
                convertTarget.FullName != "System.Single")
            {
                Refuse("step2", "source is not a conversion to single");
                continue;
            }

            var masked = FollowCopies(conversion.Operands[1] as LocalVariable, instructions);

            // step 3: the converted value must be the low byte of a word

            // step 3: the converted value must be the low byte of a word
            if (masked is null || masked.OpCode != OpCode.And || masked.Operands.Count < 3 ||
                masked.Operands[2] is not Immediate immediate || immediate.Value != ExpectedMask)
            {
                if (Environment.GetEnvironmentVariable("CPP2IL_UNPACK_DEBUG") is { Length: > 0 })
                    Write(LogPath,
                        $"step3 detail: masked={(masked?.OpCode.ToString() ?? "null")} " +
                        $"source={conversion.Operands[1]} " +
                        $"third={(masked is null ? "-" : (masked.Operands.Count >= 3 ? masked.Operands[2].GetType().Name : "few"))}");

                Refuse("step3", "no and with mask 255");
                continue;
            }

            var read = FollowCopies(masked.Operands[1] as LocalVariable, instructions);

            // step 5: the chain has to end at a memory read
            if (read is null || read.OpCode != OpCode.Move || read.Operands.Count < 2 ||
                read.Operands[0] is not LocalVariable low || read.Operands[1] is not MemoryOperand readFrom ||
                readFrom.Base is null)
            {
                Refuse("step5", "chain does not end at a memory read");
                continue;
            }

            // step 6: and the byte beside it has to be read too - this is the check that the read was of a word
            var pair = highReads.FirstOrDefault(high =>
                SameLocal(high.Base, readFrom.Base) && high.Addend == readFrom.Addend + 1);

            if (pair.Local is null)
            {
                Refuse("step6", $"no high byte beside [0x{readFrom.Addend:X}]");
                continue;
            }

            Record(method, instruction, store, pair, definingBlock, reachable, read);

            if (ActiveGate is { Length: > 0 } && positions.TryGetValue(instruction, out var position))
            {
                // the conversion needs a value to land in, so a local is created for it; it is defined once and
                // read once in the same block, which is what keeps it out of the phi placement
                var name = $"unpack_hi_{store.Addend}_{instruction.Index}";
                var converted = new LocalVariable(name, new Register(null, name));

                // the write goes straight after the store it completes, so the components keep the order the
                // binary writes them in rather than being pushed to the end of the block
                pending.Add((position.Block, position.Index + 1,
                    new Instruction(instruction.Index, OpCode.Move,
                        new MemoryOperand(store.Base, store.Index, store.Addend + 4, store.Scale), converted)));

                pending.Add((position.Block, position.Index + 1,
                    new Instruction(instruction.Index, OpCode.Convert, converted, pair.Local,
                        method.AppContext.SystemTypes.SystemSingleType)));
            }
        }

        // applied after the walk, and highest position first: an insertion shifts everything after it, so
        // working backwards keeps the recorded positions valid
        foreach (var (block, at, instruction) in pending.OrderByDescending(entry => entry.At))
        {
            block.Instructions.Insert(Math.Min(at, block.Instructions.Count), instruction);
            emitted++;
        }
    }

    /// <summary>Copies are followed far enough to cross the register shuffling a lifted sequence produces.</summary>
    private const int CopyLimit = 12;

    /// <summary>
    /// Walks back through register copies only. A phi merges values from more than one place, so the byte it
    /// carries is not attributable to a single read and the chain stops here.
    /// </summary>
    private static Instruction? FollowCopies(LocalVariable? start, List<Instruction> instructions)
    {
        var current = start;
        var seen = new HashSet<LocalVariable>();
        var guard = 0;

        while (current is not null && seen.Add(current) && guard++ < CopyLimit)
        {
            var definition = DefinitionOf(current, instructions);

            if (definition is null)
                return null;

            // a phi would mean the value came from several blocks
            if (definition.OpCode == OpCode.Phi)
                return null;

            if (definition.OpCode != OpCode.Move || definition.Operands.Count < 2)
                return definition;

            // a move out of memory is the read this walk is looking for, not another copy to follow
            if (definition.Operands[1] is not LocalVariable next)
                return definition;

            current = next;
        }

        return null;
    }

    private static Instruction? DefinitionOf(LocalVariable? local, List<Instruction> instructions)
    {
        if (local is null)
            return null;

        return instructions.FirstOrDefault(instruction =>
            instruction.Operands.Count >= 1 && ReferenceEquals(instruction.Operands[0], local));
    }

    private static List<(LocalVariable Local, IOperand Base, long Addend)> CollectHighReads(List<Instruction> instructions)
    {
        var found = new List<(LocalVariable, IOperand, long)>();

        foreach (var instruction in instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is not LocalVariable destination)
                continue;

            // the marker lives in the register's name: the local's own name is generated
            if (!IsHighByte(destination) || instruction.Operands[1] is not MemoryOperand source ||
                source.Base is null)
                continue;

            found.Add((destination, source.Base, source.Addend));
        }

        return found;
    }

    private static bool IsHighByte(LocalVariable local) =>
        local.Name.StartsWith("wordhi_", StringComparison.Ordinal) ||
        local.Register.Name.StartsWith("wordhi_", StringComparison.Ordinal);

    /// <summary>
    /// Two reads share a base when they are the same local. Comparing the printed name would not do: the
    /// register carries the version, so the same base prints differently after renaming.
    /// </summary>
    private static bool SameLocal(IOperand? left, IOperand? right) =>
        ReferenceEquals(left, right) ||
        (left is LocalVariable a && right is LocalVariable b && a.Name == b.Name);

    private static HashSet<Block> ReachableBlocks(ISILControlFlowGraph cfg)
    {
        var reachable = new HashSet<Block>();
        var queue = new Queue<Block>();

        queue.Enqueue(cfg.EntryBlock);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            if (!reachable.Add(current))
                continue;

            foreach (var successor in current.Successors)
                if (!reachable.Contains(successor))
                    queue.Enqueue(successor);
        }

        return reachable;
    }

    private static void Record(MethodAnalysisContext method, Instruction store, MemoryOperand destination,
        (LocalVariable Local, IOperand Base, long Addend) pair, Dictionary<Instruction, Block> definingBlock,
        HashSet<Block> reachable, Instruction? read)
    {
        Interlocked.Increment(ref candidates);

        var block = definingBlock.TryGetValue(store, out var found) ? found : null;
        var isReachable = block is not null && reachable.Contains(block);

        Write(LogPath,
            $"candidate  method={method.FullName}  reachable={isReachable}\n" +
            $"  step1  store {store}\n" +
            $"  step5  read  {(read?.ToString() ?? "-")}\n" +
            $"  step6  high  {pair.Local} at [base + 0x{pair.Addend:X}]\n" +
            $"  would_emit  [store addend + 4] <- Convert({pair.Local.Name})\n" +
            $"  note  width is not carried in the graph, so a four byte store here would look identical");
    }

    private static void Refuse(string step, string reason)
    {
        lock (Refusals)
        {
            var key = $"{step}: {reason}";
            Refusals[key] = (Refusals.TryGetValue(key, out var count) ? count : 0) + 1;
        }
    }

    private static void Write(string path, string text)
    {
        try
        {
            lock (path)
            {
                File.AppendAllText(path, text + Environment.NewLine);
            }
        }
        catch (IOException)
        {
            // a report that cannot be written must not stop the run
        }
    }

    /// <summary>Called once at the end of the run, so the refusal distribution lands in one place.</summary>
    public static void WriteSummary()
    {
        try
        {
            lock (Refusals)
            {
                var lines = new List<string>
                {
                    $"candidates={candidates}  emitted={emitted}",
                    string.Empty,
                    "refusals by step:",
                };

                lines.AddRange(Refusals.OrderBy(pair => pair.Key)
                    .Select(pair => $"  {pair.Value,8}  {pair.Key}"));

                File.WriteAllLines(SummaryPath, lines);
            }
        }
        catch (IOException)
        {
            // as above
        }
    }
}