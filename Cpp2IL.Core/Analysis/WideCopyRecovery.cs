using System;
using System.Collections.Generic;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// A compiler copies a struct, or a run of fields side by side, in as few moves as it can: a movq takes the x and
/// y of a Vector3 together and a movups all four floats of a Quaternion. Field resolution only knows the member
/// that starts at the offset, so the load of the pair reads as its first member alone and the copy ends up as
/// "this.position = (Vector3)other.x". Once types are known, a copy like that is written for what it is: the
/// whole struct when both sides are one, or else a copy of each member the bytes are made up of. Nothing is
/// changed unless both sides agree on those members, as a copy of bytes that one side calls a float and the
/// other an int would have to be a conversion.
/// </summary>
internal static class WideCopyRecovery
{
    // One member of the bytes copied: how far into them it starts, how wide it is, and the fields that lead to it
    private readonly record struct Member(int Offset, int Size, List<FieldAnalysisContext> Path)
    {
        public TypeAnalysisContext Type => Path[^1].FieldType;
    }

    public static void Run(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                if (Rewrite(block.Instructions[i]) is not { } replacement)
                    continue;

                block.Instructions.RemoveAt(i);
                block.Instructions.InsertRange(i, replacement);
                i += replacement.Count - 1;
            }
        }
    }

    private static List<Instruction>? Rewrite(Instruction move)
    {
        if (move is not { OpCode: OpCode.Move, AccessWidth: >= 8 and var width, Operands: [var destination, var source] })
            return null;

        if (!TryLocate(destination, width, out var to, out var toOffset) || !TryLocate(source, width, out var from, out var fromOffset))
            return null;

        // Moving members one at a time only is the same as moving them together if one does not overwrite the other
        if (ReferenceEquals(to, from) && toOffset != fromOffset && Math.Abs(toOffset - fromOffset) < width)
            return null;

        if (AsWhole(destination, to, toOffset, width) is { } wholeTo
            && AsWhole(source, from, fromOffset, width) is { } wholeFrom
            && wholeTo.Type.FullName == wholeFrom.Type.FullName)
        {
            // Both sides were whole to begin with, so the copy was fine as it stood
            return ReferenceEquals(wholeTo.Operand, destination) && ReferenceEquals(wholeFrom.Operand, source)
                ? null
                : [Copy(move, wholeTo.Operand, wholeFrom.Operand, width)];
        }

        if (MembersOf(to, toOffset, width) is not { } targets || MembersOf(from, fromOffset, width) is not { } origins
            || targets.Count != origins.Count)
            return null;

        var copies = new List<Instruction>(targets.Count);

        for (var i = 0; i < targets.Count; i++)
        {
            var (target, origin) = (targets[i], origins[i]);

            if (target.Offset != origin.Offset || target.Size != origin.Size || target.Type.FullName != origin.Type.FullName)
                return null;

            copies.Add(Copy(move, Narrow(to, toOffset, target), Narrow(from, fromOffset, origin), target.Size));
        }

        return copies;
    }

    // Where in an object an operand with this access width starts: the object it is reached from and how far into it
    private static bool TryLocate(IOperand operand, int width, out LocalVariable owner, out long offset)
    {
        owner = null!;
        offset = 0;

        switch (operand)
        {
            case FieldReference { Local: { } local } field when field.Width == width && field.Field.Offset == field.Offset:
                owner = local;
                offset = field.Offset;
                break;

            case MemoryOperand { Base: LocalVariable local, Index: null, Scale: 0, Addend: >= 0 } memory when memory.Width == width:
                owner = local;
                offset = memory.Addend;
                break;

            default:
                return false;
        }

        // layouts of generic types are worked out separately and a pointer to one is not the one that is meant
        return owner.Type switch
        {
            // the static fields of a type, which are laid out one after the other in the block its class points to
            StaticFieldStorageTypeAnalysisContext storage => storage.OwnerType is { IsGenericInstance: false, GenericParameters.Count: 0 },
            { IsGenericInstance: false } type => type is not (WrappedTypeAnalysisContext or GenericParameterTypeAnalysisContext)
                                                 && type.GenericParameters.Count == 0,
            _ => false
        };
    }

    // The operand as one value of a struct that is exactly as wide as the access, if it can be
    private static (IOperand Operand, TypeAnalysisContext Type)? AsWhole(IOperand operand, LocalVariable owner, long offset, int width)
    {
        // a field that is as wide as the access is what it copies, whatever it holds
        if (operand is FieldReference named)
            return SizeOf(named.Field.FieldType) == width ? (operand, named.Field.FieldType) : OwnerAsWhole(owner, offset, width);

        if (IlGenerator.ResolveFieldPath(owner.Type, offset, width) is { Count: 1 } path && path[0].FieldType.IsValueType && !IsGeneric(path[0].FieldType)
            && SizeOf(path[0].FieldType) == width)
            return (new FieldReference(path[0], owner, (int)offset) { Width = width }, path[0].FieldType);

        return OwnerAsWhole(owner, offset, width);
    }

    // A struct read or written from its start by an access as wide as the struct is the struct itself
    private static (IOperand Operand, TypeAnalysisContext Type)? OwnerAsWhole(LocalVariable owner, long offset, int width) =>
        offset == 0 && !owner.IsThis
        && owner.Type is { IsValueType: true, IsEnumType: false } type
        && TypeSizes.ScalarSize(type) == 0 && TypeSizes.UnboxedSize(type, type.AppContext.Binary.PointerSizeBytes) == width
            ? (owner, type)
            : null;

    private static long SizeOf(TypeAnalysisContext type) =>
        TypeSizes.ScalarSize(type) is var scalar and not 0 ? scalar : TypeSizes.UnboxedSize(type, type.AppContext.Binary.PointerSizeBytes);

    // The members, one after the other, that make up the bytes. Null if some of them are not members of a single size
    private static List<Member>? MembersOf(LocalVariable owner, long offset, int width)
    {
        var members = new List<Member>();

        for (var position = 0; position < width;)
        {
            if (MemberAt(owner.Type, offset + position, position) is not { } member || position + member.Size > width)
                return null;

            members.Add(member);
            position += member.Size;
        }

        return members;
    }

    private static Member? MemberAt(TypeAnalysisContext? type, long offset, int position)
    {
        foreach (var size in (ReadOnlySpan<int>)[4, 8, 2, 1])
        {
            var path = type is StaticFieldStorageTypeAnalysisContext storage
                ? IlGenerator.ResolveStaticFieldPath(storage.OwnerType, offset, size)
                : IlGenerator.ResolveFieldPath(type, offset, size);

            // a member of a generic struct is of a type its definition does not name, so it cannot be told which it is
            if (path is { Count: > 0 } && TypeSizes.ScalarSize(path[^1].FieldType) == size
                && !path.Exists(field => IsGeneric(field.FieldType) || IsGeneric(field.DeclaringType)))
                return new Member(position, size, path);
        }

        return null;
    }

    private static bool IsGeneric(TypeAnalysisContext? type) =>
        type is null or GenericParameterTypeAnalysisContext || type.IsGenericInstance || type.GenericParameters.Count > 0;

    // What field resolution would have made of an access of just this member: the field itself when it is one step
    // from the object, and otherwise a memory operand the generator walks down to the member from the offset
    private static IOperand Narrow(LocalVariable owner, long offset, Member member) =>
        member.Path.Count == 1
            ? new FieldReference(member.Path[0], owner, (int)(offset + member.Offset)) { Width = member.Size }
            : new MemoryOperand(owner, null, offset + member.Offset) { Width = member.Size };

    private static Instruction Copy(Instruction original, IOperand destination, IOperand source, int width) =>
        new(original.Index, OpCode.Move, destination, source) { AccessWidth = width };
}
