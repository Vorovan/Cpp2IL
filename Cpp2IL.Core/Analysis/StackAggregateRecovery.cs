using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using LibCpp2IL.PE;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Puts back together the values the compiler assembles in stack memory a part at a time:
/// eight bytes read back from two four-byte slots, which is a Vector2Int on its way into a register, and a struct
/// too large for a register, filled in field by field and passed to a call by address.
///
/// To the rest of the analysis every stack slot is a variable of its own, so without this everything but the first
/// slot is lost. <see cref="Run"/> marks each such value with <see cref="OpCode.Pack"/> before SSA, so the parts
/// are ordinary reads of their slots, and <see cref="Lower"/> turns it into field stores once types are known.
/// </summary>
public static class StackAggregateRecovery
{
    public static void Run(MethodAnalysisContext method)
    {
        // by-value structs go by address only in the Windows x64 convention
        var composeArguments = method.AppContext.Binary is PE { is32Bit: false };
        var composed = 0;

        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];

                if (instruction is { OpCode: OpCode.Move, AccessWidth: 8, Operands: [Register destination, Register source] }
                    && !StackAnalyzer.TryGetSlotOffset(destination, out _) && StackAnalyzer.TryGetSlotOffset(source, out var slot))
                {
                    if (TryFindSlotWrite(block, i, slot, 4, out var low) && TryFindSlotWrite(block, i, slot + 4, 4, out var high))
                    {
                        instruction.OpCode = OpCode.Pack;
                        instruction.SetOperands(destination, low, high);
                    }
                }
                else if (instruction is { OpCode: OpCode.Move, AccessWidth: > 0 and < 8, Operands: [Register part, Register slice] }
                         && !StackAnalyzer.TryGetSlotOffset(part, out _) && StackAnalyzer.TryGetSlotOffset(slice, out var sliceSlot)
                         && TryFindSpilledPart(block, i, sliceSlot, instruction.AccessWidth, out var spilled, out var delta))
                {
                    instruction.OpCode = OpCode.Part;
                    instruction.SetOperands(part, spilled, new Immediate(delta), new Immediate(instruction.AccessWidth), slice);
                }
                else if (composeArguments && instruction.IsCall)
                    i += ComposeArguments(method, block, i, ref composed);
            }
        }
    }

    // returns how many instructions were inserted ahead of the call
    private static int ComposeArguments(MethodAnalysisContext method, Block block, int index, ref int composed)
    {
        var call = block.Instructions[index];

        if (call.Operands[0] is not Immediate target
            || !method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates) || candidates.Count == 0)
            return 0;

        // the call may stand for several methods that share one body; only what they agree on can be relied upon
        var callee = candidates[0];
        if (candidates.Any(c => c.IsStatic != callee.IsStatic || c.Parameters.Count != callee.Parameters.Count))
            return 0;

        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var firstParameter = (call.OpCode == OpCode.Call ? 2 : 1) + (callee.IsStatic ? 0 : 1);
        var inserted = 0;

        for (var p = 0; p < callee.Parameters.Count && firstParameter + p < call.Operands.Count; p++)
        {
            var type = callee.Parameters[p].ParameterType;

            if (!type.IsValueType || type.IsEnumType || TypeSizes.UnboxedSize(type, pointerSize) is 0 or 1 or 2 or 4 or 8
                || candidates.Any(c => c.Parameters[p].ParameterType.FullName != type.FullName)
                || call.Operands[firstParameter + p] is not Register argument
                || FindAddressTake(block, index + inserted, argument) is not { } taken
                || PrimitiveFields(type) is not { } fields)
                continue;

            var (addressTake, slot) = taken;
            var parts = new List<IOperand>();

            foreach (var (_, offset, size) in fields)
            {
                if (!TryFindSlotWrite(block, index + inserted, slot + (int)offset, (int)size, out var part))
                    break;

                parts.Add(part);
            }

            if (parts.Count != fields.Count)
                continue;

            var value = new Register(null, $"aggregate_{composed++}");
            block.Instructions.Insert(index + inserted, new Instruction(call.Index, OpCode.Pack, [value, type, .. parts]));
            inserted++;
            call.SetOperand(firstParameter + p, value);

            // left in place the lea would count as a write by the callee, hiding the parts from the Pack
            addressTake.OpCode = OpCode.Nop;
            addressTake.SetOperands();
        }

        return inserted;
    }

    // The lea that put a slot's address into an argument register, provided nothing else reads the register before the call
    private static (Instruction AddressTake, int Slot)? FindAddressTake(Block block, int index, Register argument)
    {
        // only registers a call destroys, so nothing can rely on the address afterwards
        if (argument.Name is not ("rcx" or "rdx" or "r8" or "r9"))
            return null;

        foreach (var (_, _, instruction) in Preceding(block, index))
        {
            if (LeavesTheMethod(instruction))
                return null;

            if (instruction.Destination is Register destination && destination.Name == argument.Name)
            {
                return instruction is { OpCode: OpCode.Move, Operands: [_, AddressOf { Target: Register addressed }] }
                       && StackAnalyzer.TryGetSlotOffset(addressed, out var slot)
                    ? (instruction, slot)
                    : null;
            }

            if (instruction.Sources.Any(source => Mentions(source, argument.Name)))
                return null;
        }

        return null;
    }

    private static bool LeavesTheMethod(Instruction instruction)
        => instruction.OpCode is OpCode.Call or OpCode.CallVoid or OpCode.IndirectCall or OpCode.IndirectJump;

    private static bool Mentions(IOperand operand, string register) => operand switch
    {
        Register direct => direct.Name == register,
        MemoryOperand memory => memory.Base is Register @base && @base.Name == register
                                || memory.Index is Register index && index.Name == register,
        _ => false
    };

    /// <summary>
    /// What [offset, offset + size) holds just ahead of the given instruction: the slot that was written to exactly
    /// those bytes, or, where a wider store of a known constant put them there, the constant. Neither if the latest
    /// write to any of those bytes is not one of these.
    /// </summary>
    private static bool TryFindSlotWrite(Block block, int index, int offset, int size, out IOperand part)
    {
        foreach (var (writeBlock, writeIndex, instruction) in Preceding(block, index))
        {
            // the callee may have written through an address it was handed
            if (LeavesTheMethod(instruction))
                break;

            if (instruction.Destination is not Register destination || !StackAnalyzer.TryGetSlotOffset(destination, out var start))
                continue;

            var width = instruction.AccessWidth > 0 ? instruction.AccessWidth : 8;

            if (start + width <= offset || start >= offset + size)
                continue;

            if (start == offset && width == size)
            {
                part = destination;
                return true;
            }

            // new Vector2Int(1, 0) is a single eight-byte store of 1: both parts are in it
            if (start <= offset && start + width >= offset + size && width <= 8
                && instruction is { OpCode: OpCode.Move, Operands: [_, var stored] }
                && ConstantOf(writeBlock, writeIndex, stored) is { } constant)
            {
                var slice = constant >> (8 * (offset - start));
                part = new Immediate(size >= 8 ? slice : slice & ((1L << (8 * size)) - 1));
                return true;
            }

            break;
        }

        part = default(Immediate);
        return false;
    }

    /// <summary>
    /// A part of a value the method spilled to the stack whole and reads back in pieces: the Vector2 a call returns in
    /// rax is stored to a slot, and its upper half is then loaded from the slot four bytes on. Every slot is a variable
    /// of its own to the rest of the analysis, so that load would see whatever the slot four bytes on held before.
    /// </summary>
    /// <param name="spilled">The register that was stored, which nothing has written to since</param>
    /// <param name="delta">How many bytes into the stored value the part begins</param>
    private static bool TryFindSpilledPart(Block block, int index, int offset, int size, out Register spilled, out int delta)
    {
        var rewritten = new HashSet<string>();

        foreach (var (_, _, instruction) in Preceding(block, index))
        {
            if (LeavesTheMethod(instruction))
                break;

            if (instruction.Destination is not Register destination)
                continue;

            if (!StackAnalyzer.TryGetSlotOffset(destination, out var start))
            {
                rewritten.Add(destination.Name);
                continue;
            }

            var width = instruction.AccessWidth > 0 ? instruction.AccessWidth : 8;

            if (start + width <= offset || start >= offset + size)
                continue;

            // a store that begins where the part does is the slot itself, which the analysis already follows
            if (start < offset && start + width >= offset + size && width <= 8
                && instruction is { OpCode: OpCode.Move, Operands: [_, Register { Name: not null } source] }
                && !StackAnalyzer.TryGetSlotOffset(source, out _) && !source.Name.StartsWith("xmm") && !rewritten.Contains(source.Name))
            {
                spilled = source;
                delta = offset - start;
                return true;
            }

            break;
        }

        spilled = default!;
        delta = 0;
        return false;
    }

    // The value of an operand just ahead of the instruction at the index, when it is a number the method put there
    private static long? ConstantOf(Block block, int index, IOperand operand)
    {
        if (operand is Immediate immediate)
            return immediate.Value;

        if (operand is not Register register)
            return null;

        foreach (var (_, _, instruction) in Preceding(block, index))
        {
            if (LeavesTheMethod(instruction))
                return null;

            if (instruction.Destination is Register destination && destination.Name == register.Name)
                return instruction is { OpCode: OpCode.Move, Operands: [_, Immediate value] } ? value.Value : null;
        }

        return null;
    }

    // Everything that certainly ran before the instruction at the index, latest first
    private static IEnumerable<(Block Block, int Index, Instruction Instruction)> Preceding(Block block, int index)
    {
        for (var hops = 0; hops < 16; hops++)
        {
            for (var i = index - 1; i >= 0; i--)
                yield return (block, i, block.Instructions[i]);

            if (block.Predecessors.Count != 1)
                yield break;

            block = block.Predecessors[0];
            index = block.Instructions.Count;
        }
    }

    // The instance fields of a struct made of nothing but primitives and references, in offset order
    private static List<(FieldAnalysisContext Field, long Offset, long Size)>? PrimitiveFields(TypeAnalysisContext type)
    {
        var fields = new List<(FieldAnalysisContext Field, long Offset, long Size)>();

        foreach (var field in type.Fields)
        {
            if (field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0)
                continue;

            var size = TypeSizes.ScalarSize(field.FieldType);

            if (size == 0)
                return null;

            fields.Add((field, field.Offset, size));
        }

        fields.Sort((a, b) => a.Offset.CompareTo(b.Offset));

        // overlapping fields are a union, which has no one way to be put together
        if (fields.Count == 0 || fields.Zip(fields.Skip(1), (a, b) => b.Offset < a.Offset + a.Size).Any(overlaps => overlaps))
            return null;

        return fields;
    }

    /// <summary>
    /// A <see cref="OpCode.Part"/> of a struct is a read of the member that lies there. False while the type of the
    /// whole is not known, or when it has no such member; <see cref="Lower"/> deals with what is left.
    /// </summary>
    public static bool TryResolvePart(Instruction instruction)
    {
        if (instruction.Operands is not [var part, LocalVariable { Type: { IsValueType: true } type } whole, Immediate offset, Immediate width, _]
            || MemberAt(type, offset.Value, width.Value) is not { } member)
            return false;

        instruction.OpCode = OpCode.Move;
        instruction.SetOperands(part, new FieldReference(member, whole, (int)offset.Value));
        return true;
    }

    // The field that is exactly the given bytes of a struct
    private static FieldAnalysisContext? MemberAt(TypeAnalysisContext type, long offset, long width)
    {
        // the layout of a generic struct is not in its metadata
        if (type.IsEnumType || type.IsGenericInstance || type.GenericParameters.Count > 0)
            return null;

        return type.Fields.FirstOrDefault(field => !field.IsStatic && (field.Attributes & FieldAttributes.Literal) == 0
                                                    && field.Offset == offset && TypeSizes.ScalarSize(field.FieldType) == width);
    }

    /// <summary>
    /// Turns each <see cref="OpCode.Pack"/> into stores to the fields of the value it builds. Where the value is not
    /// a struct the parts fit, only the low part is moved, as the load by itself would have done.
    /// </summary>
    public static void Lower(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var instruction = block.Instructions[i];

                // the whole is not a struct with a member there, so all there is to go by is the slot it was read from
                if (instruction is { OpCode: OpCode.Part, Operands: [var sliced, _, _, _, var slot] })
                {
                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(sliced, slot);
                    continue;
                }

                if (instruction.OpCode != OpCode.Pack)
                    continue;

                var typed = instruction.Operands[1] is TypeAnalysisContext;
                var parts = instruction.Operands.Skip(typed ? 2 : 1).ToList();

                if (instruction.Operands[0] is LocalVariable value
                    && (typed ? (TypeAnalysisContext)instruction.Operands[1] : value.Type) is { IsValueType: true } type
                    && PrimitiveFields(type) is { } fields && fields.Count == parts.Count
                    && (typed || fields is [(_, 0, 4), (_, 4, 4)]))
                {
                    value.Type ??= type;
                    block.Instructions.RemoveAt(i);

                    foreach (var ((field, offset, _), part) in fields.Zip(parts, (field, part) => (field, part)))
                        block.Instructions.Insert(i++, new Instruction(instruction.Index, OpCode.Move, new FieldReference(field, value, (int)offset), part));

                    i--;
                }
                else
                {
                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(instruction.Operands[0], parts[0]);
                }
            }
        }
    }
}
