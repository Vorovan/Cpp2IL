using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

// Turns the raw Il2CppArray layout (header, then length, then inline elements) back into array ops
public static class ArrayRecovery
{
    private static readonly HashSet<string> ArrayNewFunctions =
    [
        "SzArrayNew",
        "il2cpp_vm_array_new_specific",
        "il2cpp_array_new_specific",
    ];

    // Il2CppArray is {Il2CppObject obj; void* bounds; il2cpp_array_size_t max_length;} then the elements, on all versions(?)
    private static long LengthOffset(int pointerSize) => 3L * pointerSize;
    private static long ElementsOffset(int pointerSize) => 4L * pointerSize;

    public static void Run(MethodAnalysisContext method)
    {
        var (hasStructArrayMem, hasNewArr) = RecoverAccesses(method);
        if (hasStructArrayMem)
            RecoverStructElementAddresses(method);
        if (hasNewArr)
            GroupInitialisers(method.ControlFlowGraph!);
    }

    private static (bool HasStructArrayMem, bool HasNewArr) RecoverAccesses(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var definitions = SingleDefinitions(method.ControlFlowGraph!);
        var hasStructArrayMem = false;
        var hasNewArr = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
        foreach (var instruction in block.Instructions)
        {
            RecoverAllocation(instruction);
            if (instruction.OpCode == OpCode.NewArr)
                hasNewArr = true;

            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                if (instruction.Operands[i] is not MemoryOperand memory || ArrayAsBase(memory, pointerSize) is not { } asBase)
                    continue;

                memory = asBase;

                if (memory.Base is not LocalVariable { Type: SzArrayTypeAnalysisContext arrayType } array)
                    continue;

                if (memory.Index == null && memory.Scale == 0 && memory.Addend == LengthOffset(pointerSize))
                {
                    instruction.SetOperand(i, new ArrayLength(array));
                    continue;
                }

                if (ElementIndex(memory, arrayType, pointerSize) is { } index)
                {
                    instruction.SetOperand(i, new ArrayAccess(array, index));
                    continue;
                }

                if (arrayType.ElementType.IsValueType && ElementSize(arrayType.ElementType, pointerSize) == 0)
                    hasStructArrayMem = true;

                // An access at an element's exact start that carries a value narrower than the element is
                // that element's first field - the packed stores in this game write .x and .y that way. A
                // value of the element type is the element itself, so the value's type has to say so first.
                // i == 0 rather than a reference check: MemoryOperand is a struct, so two copies of it never
                // compare equal by reference
                if (i == 0 && memory.Index == null && memory.Scale == 0
                    && ElementStartFieldStore(instruction, memory, array, arrayType, pointerSize, definitions)
                        is { } startAccess)
                {
                    instruction.SetOperand(i, startAccess);
                    continue;
                }

                // An offset landing inside an element rather than at its start is a field of that element.
                // Reference-sized elements leave no room for one, and an exact start is already an
                // ArrayAccess above, so this is the struct case the two paths between them miss.
                if (memory.Index == null && memory.Scale == 0
                    && ElementFieldAccess(memory, array, arrayType, pointerSize) is { } fieldAccess)
                    instruction.SetOperand(i, fieldAccess);
            }
        }

        return (hasStructArrayMem, hasNewArr);
    }

    // With elements of a single byte, the index and the array are both just registers that are added up, and which of the two the
    // instruction has as its base is up to the compiler: movzx eax, byte ptr [rdx+rcx+20h] reads element rdx of the array in rcx.
    private static MemoryOperand? ArrayAsBase(MemoryOperand memory, int pointerSize)
    {
        if (memory.Base is LocalVariable { Type: SzArrayTypeAnalysisContext })
            return memory;

        if (memory is not { Scale: 1, Base: LocalVariable index, Index: LocalVariable { Type: SzArrayTypeAnalysisContext arrayType } array }
            || ElementSize(arrayType.ElementType, pointerSize) != 1)
            return null;

        var swapped = memory;
        swapped.Base = array;
        swapped.Index = index;
        return swapped;
    }

    // Group initializers after an array allocation together so ILSpy decompiles them better
    private static void GroupInitialisers(ISILControlFlowGraph cfg)
    {
        var movedAny = false;

        foreach (var block in cfg.Blocks.ToList())
        {
            foreach (var allocation in block.Instructions.ToList())
            {
                if (allocation.OpCode != OpCode.NewArr || allocation.Operands[0] is not LocalVariable array)
                    continue;

                var stores = new List<(Block Block, Instruction Instruction)>();
                var capturedLocals = new HashSet<LocalVariable>();
                var capturedMemory = false;
                if (allocation.Operands[2] is LocalVariable lenLocal)
                    capturedLocals.Add(lenLocal);
                else if (allocation.Operands[2] is FieldReference or MemoryOperand or ArrayAccess or ArrayLength)
                    capturedMemory = true;

                var current = block;
                var index = current.Instructions.IndexOf(allocation) + 1;

                while (true)
                {
                    if (index >= current.Instructions.Count)
                    {
                        // only a straight-line run can be regrouped without changing what runs when
                        if (current.Successors.Count != 1 || current.Successors[0].Predecessors.Count != 1)
                            break;

                        current = current.Successors[0];
                        index = 0;
                        continue;
                    }

                    var instruction = current.Instructions[index];

                    if (IsElementStore(instruction, array))
                    {
                        stores.Add((current, instruction));
                        var storedValue = instruction.Operands[1];
                        if (storedValue is FieldReference or MemoryOperand or ArrayAccess or ArrayLength)
                            capturedMemory = true;
                        foreach (var used in Instruction.EnumerateOperandLocals(storedValue))
                            capturedLocals.Add(used);
                        index++;
                        continue;
                    }

                    if (!ReadsArray(instruction, array))
                    {
                        // hoisting past a write to length, array, or any already captured value would change semantics
                        if (instruction.Destination is LocalVariable written
                            && (ReferenceEquals(written, array) || capturedLocals.Contains(written)))
                            break;

                        if (capturedMemory && MayMutateMemory(instruction))
                            break;

                        index++;
                        continue;
                    }

                    // Found the first read. Move the allocation and its stores immediately in front, so the whole array is built in one chain with the elements already computed.
                    if (stores.Count > 1)
                    {
                        foreach (var (storeBlock, store) in stores)
                            storeBlock.Instructions.Remove(store);

                        block.Instructions.Remove(allocation);

                        var moved = new List<Instruction> { allocation };
                        moved.AddRange(stores.Select(s => s.Instruction));

                        current.Instructions.InsertRange(current.Instructions.IndexOf(instruction), moved);
                        movedAny = true;
                    }

                    break;
                }
            }
        }

        // Emptying a block out entirely leaves branches pointing at nothing to jump to
        if (movedAny)
            cfg.RemoveEmptyBlocks();
    }

    private static bool IsElementStore(Instruction instruction, LocalVariable array) =>
        instruction.OpCode == OpCode.Move && instruction.Operands[0] is ArrayAccess { Index: Immediate } stored
                                          && ReferenceEquals(stored.Array, array)
                                          && !ReadsArray(instruction, array);

    private static bool ReadsArray(Instruction instruction, LocalVariable array)
    {
        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            // what a Move writes is not read by it, but a member of an element written in place does touch the array
            if (i == 0 && instruction.OpCode == OpCode.Move && instruction.Operands[i] is not MemoryOperand { Base: ArrayAccess })
                continue;

            var reads = instruction.Operands[i] switch
            {
                MemoryOperand { Base: ArrayAccess element } => ReferenceEquals(element.Array, array),
                AddressOf { Target: ArrayAccess addressedElement } => ReferenceEquals(addressedElement.Array, array),
                LocalVariable local => ReferenceEquals(local, array),
                ArrayAccess access => ReferenceEquals(access.Array, array),
                ArrayLength length => ReferenceEquals(length.Array, array),
                MemoryOperand memory => ReferenceEquals(memory.Base, array) || ReferenceEquals(memory.Index, array),
                AddressOf { Target: LocalVariable addressed } => ReferenceEquals(addressed, array),
                _ => false
            };

            if (reads)
                return true;
        }

        return false;
    }

    private static bool MayMutateMemory(Instruction instruction) =>
        instruction.OpCode is OpCode.Call or OpCode.CallVoid or OpCode.IndirectCall or OpCode.IndirectJump
        || (instruction.OpCode == OpCode.Move && instruction.Operands.Count > 0 && instruction.Operands[0] is FieldReference or MemoryOperand or ArrayAccess)
        || instruction.Operands.Any(o => o is AddressOf);

    private static void RecoverAllocation(Instruction instruction)
    {
        // Call "SzArrayNew", result, typeof(T[]), length, ...
        if (!instruction.IsCall || instruction.Operands is not [StringLiteral { Value: var name }, LocalVariable result, TypeAnalysisContext rawType, { } length, ..]
            || !ArrayNewFunctions.Contains(name))
            return;

        var type = rawType is RuntimeClassTypeAnalysisContext rc ? rc.RepresentedType : rawType;
        if (type is not SzArrayTypeAnalysisContext)
            return;

        instruction.OpCode = OpCode.NewArr;
        instruction.SetOperands(result, type, length);

        if (result.Type is not SzArrayTypeAnalysisContext)
            result.Type = type;
    }

    private static IOperand? ElementIndex(MemoryOperand memory, SzArrayTypeAnalysisContext arrayType, int pointerSize)
    {
        var elementSize = ElementSize(arrayType.ElementType, pointerSize);
        var offset = memory.Addend - ElementsOffset(pointerSize);

        if (offset < 0 || elementSize == 0 || offset % elementSize != 0)
            return null;

        if (memory.Index == null)
            return memory.Scale == 0 ? new Immediate(offset / elementSize) : null;

        return memory.Scale == elementSize && offset == 0 ? memory.Index : null;
    }

    private static IOperand? ElementStartFieldStore(Instruction instruction, MemoryOperand memory, LocalVariable array,
        SzArrayTypeAnalysisContext arrayType, int pointerSize, Dictionary<LocalVariable, Instruction?> definitions)
    {
        // the caller only reaches this for operand 0, so a Move here is the store form: [memory] <- value
        if (instruction is not { OpCode: OpCode.Move, Operands: [_, LocalVariable valueTypeLocal] })
            return null;

        var elementType = arrayType.ElementType;
        var elementSize = MetadataElementSize(elementType, pointerSize);

        if (elementSize <= 0)
            return null;

        // any element's first field sits at header + index * stride, not only at the first element's
        var delta = memory.Addend - ElementsOffset(pointerSize);

        if (delta < 0 || delta % elementSize != 0)
            return null;

        // the width of a converted value travels with the conversion, not with the local it lands in
        var valueType = valueTypeLocal.Type
                        ?? (definitions.TryGetValue(valueTypeLocal, out var producing)
                            && producing is { OpCode: OpCode.Convert, Operands.Count: > 2 }
                                ? producing.Operands[2] as TypeAnalysisContext
                                : null);

        // narrower than the element means it cannot be the element, so it has to be the field at offset zero
        return valueType is null || TypeSizes.UnboxedSize(valueType, pointerSize) >= elementSize
            ? null
            : new MemoryOperand(new ArrayAccess(array, new Immediate(delta / elementSize)), null, 0, 0);
    }

    // [array + header + i*stride + fieldOffset] names a field of element i, which no single array op
    // expresses - the generator reaches the element address and loads the field off it.
    private static IOperand? ElementFieldAccess(MemoryOperand memory, LocalVariable array,
        SzArrayTypeAnalysisContext arrayType, int pointerSize)
    {
        var elementType = arrayType.ElementType;

        if (!elementType.IsValueType)
            return null;

        var elementSize = MetadataElementSize(elementType, pointerSize);

        if (elementSize <= 0)
            return null;

        var delta = memory.Addend - ElementsOffset(pointerSize);

        if (delta < 0)
            return null;

        var remainder = delta % elementSize;

        if (remainder == 0)
            return null;

        return new MemoryOperand(new ArrayAccess(array, new Immediate(delta / elementSize)), null, remainder, 0);
    }

    private static long ElementSize(TypeAnalysisContext elementType, int pointerSize) =>
        elementType.IsEnumType ? 0
        : AnalysisHelpers.PrimitiveSizeAndAlignment(elementType, pointerSize)?.Size ?? 0;

    // Recovers &array[i] over struct arrays. Struct elements are never loaded outright, the compiler
    // computes their address via lea chains and calls through it. We solve the index as a linear function
    // of a local and demand an exact hit on the metadata stride, so a real load can't match by accident.
    private static void RecoverStructElementAddresses(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var cfg = method.ControlFlowGraph!;

        var definitions = SingleDefinitions(cfg);
        var uses = CollectUses(cfg);

        foreach (var block in cfg.Blocks)
        foreach (var instruction in block.Instructions)
        {
            if (instruction.IsCall)
            {
                for (var i = 1; i < instruction.Operands.Count; i++)
                {
                    if (MatchElementAddress(instruction.Operands[i], pointerSize, definitions) is { } inlined)
                        instruction.SetOperand(i, inlined);
                }

                continue;
            }

            // a Move from memory could be a load or a lifted lea, and only the uses tell them apart
            if (instruction is not { OpCode: OpCode.Move, Operands: [LocalVariable destination, MemoryOperand] })
                continue;

            if (definitions.TryGetValue(destination, out var single) && single == null)
                continue;

            if (!uses.TryGetValue(destination, out var destinationUses) || destinationUses.Count == 0)
                continue;

            if (MatchElementAddress(instruction.Operands[1], pointerSize, definitions) is not { Target: ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: var elemType } } } address)
                continue;

            // guard against rewriting a real load of field 0 of a struct element into &arr[i]
            if (!destinationUses.All(u => ExpectsElementAddress(u.Instruction, u.OperandIndex, destination, elemType)))
                continue;

            instruction.SetOperand(1, address);
        }
    }

    private static AddressOf? MatchElementAddress(IOperand operand, int pointerSize, Dictionary<LocalVariable, Instruction?> definitions)
    {
        if (operand is not MemoryOperand memory
            || memory.Base is not LocalVariable { Type: SzArrayTypeAnalysisContext arrayType } array)
            return null;

        var elementType = arrayType.ElementType;
        if (!elementType.IsValueType || ElementSize(elementType, pointerSize) != 0)
            return null;

        var elementSize = MetadataElementSize(elementType, pointerSize);
        if (elementSize <= 0)
            return null;

        return StructElementIndex(memory, array, elementSize, pointerSize, definitions) is { } index
            ? new AddressOf(new ArrayAccess(array, index))
            : null;
    }

    private static bool ExpectsElementAddress(Instruction instruction, int operandIndex, LocalVariable local, TypeAnalysisContext elementType)
    {
        if (IsMemoryBase(instruction.Operands[operandIndex], local))
            return true;

        if (!instruction.IsCall || instruction.Operands[0] is not MethodAnalysisContext called)
            return false;

        var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;
        if (!called.IsStatic && operandIndex == firstArg)
            return ReferenceEquals(called.DeclaringType, elementType);

        var paramIndex = operandIndex - firstArg - (called.IsStatic ? 0 : 1);
        if (paramIndex < 0 || paramIndex >= called.Parameters.Count)
            return false;

        return called.Parameters[paramIndex].ParameterType is ByRefTypeAnalysisContext { ElementType: var byRefElem }
            && ReferenceEquals(byRefElem, elementType);
    }

    private static bool IsMemoryBase(IOperand operand, LocalVariable local)
        => operand is MemoryOperand { Base: LocalVariable baseLocal } && ReferenceEquals(baseLocal, local);

    private static long MetadataElementSize(TypeAnalysisContext elementType, int pointerSize)
        => TypeSizes.UnboxedSize(elementType, pointerSize);

    private static IOperand? StructElementIndex(MemoryOperand memory, LocalVariable array, long elementSize, int pointerSize,
        Dictionary<LocalVariable, Instruction?> definitions)
    {
        var indexAffine = memory.Index is LocalVariable indexLocal
            ? ScaleBy(Evaluate(indexLocal, definitions, 0), Math.Max(memory.Scale, 1))
            : new Affine(null, 0, 0);

        if (Sum(indexAffine, new Affine(null, 0, memory.Addend)) is not { } address)
            return null;

        if (ReferenceEquals(address.Root, array))
            return null;

        var offset = address.Offset - ElementsOffset(pointerSize);

        if (address.Root != null)
            return address.Multiplier == elementSize && offset == 0 ? address.Root : null;

        return offset >= 0 && offset % elementSize == 0 ? new Immediate(offset / elementSize) : null;
    }

    // value = Multiplier * Root + Offset (a null Root means it's just a constant)
    private readonly record struct Affine(LocalVariable? Root, long Multiplier, long Offset);

    private static Affine? Evaluate(IOperand operand, Dictionary<LocalVariable, Instruction?> definitions, int depth)
    {
        if (depth > 8)
            return null;

        switch (operand)
        {
            case Immediate { Value: var value }:
                return new Affine(null, 0, value);

            case LocalVariable local:
            {
                if (!definitions.TryGetValue(local, out var definition) || definition == null)
                    return new Affine(local, 1, 0);

                return definition switch
                {
                    { OpCode: OpCode.Move, Operands: [_, MemoryOperand lea] } => EvaluateLea(lea, definitions, depth + 1),
                    { OpCode: OpCode.Move, Operands: [_, var source] } => Evaluate(source, definitions, depth + 1),
                    { OpCode: OpCode.Add, Operands: [_, var left, var right] } => Sum(Evaluate(left, definitions, depth + 1), Evaluate(right, definitions, depth + 1)),
                    { OpCode: OpCode.Subtract, Operands: [_, var left, var right] } => Sum(Evaluate(left, definitions, depth + 1), ScaleBy(Evaluate(right, definitions, depth + 1), -1)),
                    { OpCode: OpCode.ShiftLeft, Operands: [_, var left, Immediate { Value: >= 0 and < 32 } shift] } => ScaleBy(Evaluate(left, definitions, depth + 1), 1L << (int)shift.Value),
                    { OpCode: OpCode.Multiply, Operands: [_, var left, Immediate factor] } => ScaleBy(Evaluate(left, definitions, depth + 1), factor.Value),
                    _ => new Affine(local, 1, 0)
                };
            }

            default:
                return null;
        }
    }

    private static Affine? EvaluateLea(MemoryOperand lea, Dictionary<LocalVariable, Instruction?> definitions, int depth)
    {
        var result = (Affine?)new Affine(null, 0, lea.Addend);

        if (lea.Base != null)
            result = Sum(result, Evaluate(lea.Base, definitions, depth));

        if (lea.Index != null)
            result = Sum(result, ScaleBy(Evaluate(lea.Index, definitions, depth), Math.Max(lea.Scale, 1)));

        return result;
    }

    private static Affine? Sum(Affine? left, Affine? right)
    {
        if (left is not { } l || right is not { } r)
            return null;

        if (l.Root != null && r.Root != null && !ReferenceEquals(l.Root, r.Root))
            return null;

        return new Affine(l.Root ?? r.Root, l.Multiplier + r.Multiplier, l.Offset + r.Offset);
    }

    private static Affine? ScaleBy(Affine? value, long factor)
        => value is { } affine ? new Affine(affine.Root, affine.Multiplier * factor, affine.Offset * factor) : null;

    // null means the local has more than one definition
    private static Dictionary<LocalVariable, Instruction?> SingleDefinitions(ISILControlFlowGraph cfg)
    {
        var definitions = new Dictionary<LocalVariable, Instruction?>();

        foreach (var block in cfg.Blocks)
        foreach (var instruction in block.Instructions)
            if (instruction.Destination is LocalVariable destination)
                definitions[destination] = definitions.ContainsKey(destination) ? null : instruction;

        return definitions;
    }

    private static Dictionary<LocalVariable, List<(Instruction Instruction, int OperandIndex)>> CollectUses(ISILControlFlowGraph cfg)
    {
        var uses = new Dictionary<LocalVariable, List<(Instruction, int)>>();

        foreach (var block in cfg.Blocks)
        foreach (var instruction in block.Instructions)
        {
            var destIndex = instruction.Destination is LocalVariable ? instruction.DestinationOperandIndex : -1;
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                if (i == destIndex)
                    continue;

                var operand = instruction.Operands[i];

                foreach (var local in Instruction.EnumerateOperandLocals(operand))
                {
                    if (!uses.TryGetValue(local, out var sites))
                        uses[local] = sites = [];
                    sites.Add((instruction, i));
                }
            }
        }

        return uses;
    }
}
