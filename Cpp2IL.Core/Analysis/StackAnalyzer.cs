using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public class StackAnalyzer
{
    [DebuggerDisplay("Size = {Size}")]
    private class StackState
    {
        public int Size;
        public StackState Copy() => new() { Size = this.Size };
    }

    private Dictionary<Block, StackState> _inComingState = [];
    private Dictionary<Block, StackState> _outGoingState = [];
    private Dictionary<Instruction, StackState> _instructionState = [];

    /// <summary>
    /// Blocks whose predecessors demand different stack sizes. The first value seen is kept.
    /// </summary>
    private readonly HashSet<Block> _conflictingMerges = [];

    /// <summary>
    /// Max allowed count of blocks to visit (-1 for no limit). Forwards to
    /// <see cref="IlRecoveryOptions.MaxBlockVisitCount"/>; raised well over the upstream 500 000 so deep
    /// state-machine loops converge instead of being dropped.
    /// </summary>
    public static int MaxBlockVisitCount
    {
        get => IlRecoveryOptions.MaxBlockVisitCount;
        set => IlRecoveryOptions.MaxBlockVisitCount = value;
    }

    public static void Analyze(MethodAnalysisContext method)
    {
        var analyzer = new StackAnalyzer();

        var graph = method.ControlFlowGraph!;
        graph.RemoveUnreachableBlocks(); // Without this indirect jumps (in try catch i think) cause some weird stuff

        analyzer._inComingState = new Dictionary<Block, StackState> { { graph.EntryBlock, new StackState() } };

        analyzer.TraverseGraph(graph.EntryBlock);

        if (analyzer._conflictingMerges.Count > 0)
            method.AddWarning($"Stack size conflict at {analyzer._conflictingMerges.Count} merge block(s); the first incoming value was kept, the output could be wrong!");

        // The exit block has no outgoing state if it was never reached (e.g. every path loops or
        // throws). That's fine - just skip the end-of-method stack balance check in that case.
        if (analyzer._outGoingState.TryGetValue(graph.ExitBlock, out var outDelta) && outDelta.Size != 0)
        {
            var outText = outDelta.Size < 0 ? "-" + (-outDelta.Size).ToString("X") : outDelta.Size.ToString("X");
            method.AddWarning($"Method ends with non empty stack ({outText}), the output could be wrong!");
        }

        analyzer.ResolveFrameAliases(graph);
        analyzer.CorrectOffsets(graph);
        ReplaceStackWithRegisters(method);

        graph.RemoveNops();
        graph.RemoveEmptyBlocks();
    }

    // consider mov [reg], [stack pointer]
    // now we need to handle [reg] as if it were a stack pointer, forever.
    //
    // A register that is made to point into the frame at the start, by a copy of the stack pointer or by lea rbp, [rsp-0xB8]
    // as compilers do to address the locals of a large frame, is one for as long as nothing else is put in it. The
    // register is of the caller to begin with, so it is saved first and put back at the end, which is no reason to
    // stop following it.
    private void ResolveFrameAliases(ISILControlFlowGraph graph)
    {
        var aliases = new Dictionary<string, int>();
        var definitions = new HashSet<Instruction>();
        var saved = new Dictionary<string, int>();

        foreach (var instruction in graph.EntryBlock.Successors.SelectMany(b => b.Instructions))
        {
            if (!_instructionState.TryGetValue(instruction, out var atInstruction))
                continue;

            if (TryGetFrameSetup(instruction, atInstruction.Size, out var aliasName, out var setupOffset))
            {
                aliases[aliasName] = setupOffset;
                definitions.Add(instruction);
                continue;
            }

            switch (instruction)
            {
                // The address of a slot, in a register which is not the frame pointer by name. Only of a register that has
                // been saved: it is the caller's, which nothing in this method has a use of the value of, and so is for this
                // method to use as it likes. Any other has what its parameter was before it is made to point at the frame,
                // and that is what the accesses ahead of that are of.
                case { OpCode: OpCode.Move, Operands: [Register destination, AddressOf { Target: StackOffset addressed }] }
                    when saved.ContainsKey(destination.Name):
                    aliases[destination.Name] = atInstruction.Size + addressed.Offset;
                    definitions.Add(instruction);
                    break;

                case { OpCode: OpCode.Move, Operands: [StackOffset slot, Register source] }:
                    if (!saved.ContainsKey(source.Name))
                        saved[source.Name] = atInstruction.Size + slot.Offset;
                    break;
            }
        }

        if (aliases.Count == 0)
            return;

        // Following a register that gets reassigned would need flow analysis, so stop trusting it entirely
        foreach (var block in graph.Blocks)
        {
            var isEpilogueBlock = block.BlockType is BlockType.Return or BlockType.TailCall;

            foreach (var instruction in block.Instructions)
            {
                if (instruction.Destination is not Register written || IsDefinition(instruction))
                    continue;

                // the caller's value, back: popped in an epilogue, or loaded from where it was saved
                if (instruction is { OpCode: OpCode.Move, Operands: [_, StackOffset restored] }
                    && (isEpilogueBlock
                        || saved.TryGetValue(written.Name, out var savedSlot)
                        && _instructionState.TryGetValue(instruction, out var atRestore) && atRestore.Size + restored.Offset == savedSlot))
                    continue;

                aliases.Remove(written.Name);
            }
        }

        if (aliases.Count == 0)
            return;

        foreach (var block in graph.Blocks)
        {
            // once a register has been given back its old value, it points at the frame no longer
            var activeAliases = new Dictionary<string, int>(aliases);

            foreach (var instruction in block.Instructions)
            {
                if (!_instructionState.TryGetValue(instruction, out var state))
                    continue;

                // the address of something in the frame, worked out from the register
                if (instruction is { OpCode: OpCode.Add or OpCode.Subtract, Operands: [Register { Name: not null } target, Register { Name: var aliased }, Immediate displacement] }
                    && !target.Name.StartsWith("TEMP", StringComparison.Ordinal) && activeAliases.TryGetValue(aliased, out var aliasedOffset))
                {
                    var addressed = aliasedOffset + (instruction.OpCode == OpCode.Add ? displacement.Value : -displacement.Value);

                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(target, new AddressOf(new StackOffset((int)(addressed - state.Size))));
                    continue;
                }

                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];
                    var isAddressOf = op is AddressOf { Target: MemoryOperand };
                    var maybeMem = op switch
                    {
                        MemoryOperand direct => direct,
                        AddressOf { Target: MemoryOperand addressed } => addressed,
                        _ => (MemoryOperand?)null
                    };

                    if (maybeMem is not { Index: null, Scale: 0, Base: Register frameBase } memory)
                        continue;

                    if (!activeAliases.TryGetValue(frameBase.Name, out var frameOffset))
                        continue;

                    var stackOffset = new StackOffset((int)(frameOffset + memory.Addend - state.Size));
                    instruction.SetOperand(i, isAddressOf ? new AddressOf(stackOffset) : stackOffset);
                }

                if (instruction.Destination is Register written && !IsDefinition(instruction))
                    activeAliases.Remove(written.Name);
            }
        }

        return;

        bool IsDefinition(Instruction instruction) =>
            definitions.Contains(instruction)
            || _instructionState.TryGetValue(instruction, out var state) && TryGetFrameSetup(instruction, state.Size, out _, out _);
    }

    private static bool TryGetFrameSetup(Instruction instruction, int currentStackSize, out string aliasName, out int frameOffset)
    {
        aliasName = "";
        frameOffset = 0;

        switch (instruction)
        {
            case { OpCode: OpCode.Move, Operands: [Register destination, Register { Name: "rsp" or "esp" or "SP" }] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize;
                return true;
            case { OpCode: OpCode.Move, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, AddressOf { Target: StackOffset slot }] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize + slot.Offset;
                return true;
            case { OpCode: OpCode.Add, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, Register { Name: "rsp" or "esp" or "SP" }, Immediate delta] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize + (int)delta.Value;
                return true;
            case { OpCode: OpCode.Subtract, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, Register { Name: "rsp" or "esp" or "SP" }, Immediate delta] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize - (int)delta.Value;
                return true;
            default:
                return false;
        }
    }

    private void CorrectOffsets(ISILControlFlowGraph graph)
    {
        foreach (var block in graph.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is { OpCode: OpCode.ShiftStack })
                {
                    // Nop the shift stack instruction
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                    continue;
                }

                int? state = null;

                // Correct offset for stack operands.
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];

                    var slot = op switch
                    {
                        StackOffset direct => direct,
                        AddressOf { Target: StackOffset addressed } => addressed,
                        _ => (StackOffset?)null
                    };

                    if (slot is { } offset)
                    {
                        // This can only be done before modifying any of the instruction operands,
                        // as doing so will make the dictionary lookup impossible.
                        state ??= _instructionState[instruction].Size;

                        var actual = new StackOffset(state.Value + offset.Offset);
                        instruction.SetOperand(i, op is AddressOf ? new AddressOf(actual) : actual);
                    }
                }
            }
        }
    }

    private void TraverseGraph(Block initialBlock)
    {
        // A stack, i.e. depth-first like the original walk, so the recorded per-instruction states keep
        // the same order for graphs that converge.
        var worklist = new Stack<Block>();
        worklist.Push(initialBlock);
        var totalVisits = 0;

        while (worklist.Count > 0)
        {
            var block = worklist.Pop();

            var incomingState = _inComingState[block];
            var currentState = incomingState.Copy();

            foreach (var instruction in block.Instructions)
            {
                _instructionState[instruction] = currentState;

                if (instruction.OpCode == OpCode.ShiftStack)
                {
                    var offset = (int)((Immediate)instruction.Operands[0]).Value;
                    currentState = currentState.Copy();
                    currentState.Size += offset;
                }
                else if (block.Instructions[^1] == instruction && block.BlockType == BlockType.TailCall)
                {
                    currentState = currentState.Copy();
                    currentState.Size = 0;
                }
            }

            if (block.BlockType == BlockType.TailCall)
                currentState.Size = 0;

            _outGoingState[block] = currentState;

            if (MaxBlockVisitCount != -1 && ++totalVisits > MaxBlockVisitCount)
                throw new DecompilerException($"Stack state not settling! ({totalVisits} blocks already visited)");

            foreach (var successor in block.Successors)
            {
                if (_inComingState.TryGetValue(successor, out var existingState))
                {
                    if (existingState.Size == currentState.Size)
                        continue;

                    if (IlRecoveryOptions.KeepFirstMergeState)
                    {
                        // Two predecessors demand different stack sizes. Overwriting the value and walking
                        // on re-propagates it around the loop forever, so keep the first one and report it.
                        _conflictingMerges.Add(successor);
                        continue;
                    }
                }

                // Set incoming delta and add to queue
                _inComingState[successor] = currentState.Copy();
                worklist.Push(successor);
            }
        }
    }

    private static void ReplaceStackWithRegisters(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        foreach (var instruction in block.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is StackOffset offset)
                    instruction.SetOperand(i, new Register(null, NameForSlot(offset)));

                if (operand is AddressOf { Target: StackOffset addressed })
                    instruction.SetOperand(i, new AddressOf(new Register(null, NameForSlot(addressed))));
            }
        }

        // Replace params
        for (var i = 0; i < method.ParameterOperands.Count; i++)
        {
            var parameter = method.ParameterOperands[i];

            if (parameter is StackOffset offset)
                method.ParameterOperands[i] = new Register(null, NameForSlot(offset));
        }
    }

    private static string NameForSlot(StackOffset offset) => offset.Offset < 0 ? $"stack_-{-offset.Offset:X}" : $"stack_{offset.Offset:X}";

    /// <summary>
    /// The offset of the stack slot a register stands for, once <see cref="Analyze"/> has replaced slots with registers.
    /// </summary>
    internal static bool TryGetSlotOffset(Register register, out int offset)
    {
        offset = 0;

        if (register.Name is not { } name || !name.StartsWith("stack_", StringComparison.Ordinal))
            return false;

        var negative = name.Length > 6 && name[6] == '-';

        if (!int.TryParse(name.Substring(negative ? 7 : 6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out offset))
            return false;

        offset = negative ? -offset : offset;
        return true;
    }
}
