using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Remove the null, bounds and type checks which are explicit in il2cpp but implicit in IL
public static class InjectedCheckRemover
{
    private const string NullReference = "System.NullReferenceException";
    private const string IndexOutOfRange = "System.IndexOutOfRangeException";
    private const string ArrayTypeMismatch = "System.ArrayTypeMismatchException";
    private const string InvalidCast = "System.InvalidCastException";

    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static void Run(ISILControlFlowGraph cfg)
    {
        var defOf = AnalysisHelpers.BuildDefMap(cfg);
        var removedAny = false;

        foreach (var block in cfg.Blocks)
        {
            if (block.BlockType != BlockType.TwoWay || block.Instructions.Count == 0)
                continue;

            var terminator = block.Instructions[^1];

            if (terminator.OpCode != OpCode.ConditionalJump)
                continue;

            if (terminator.Operands[0] is not Block jumpTarget
                || terminator.Operands[1] is not LocalVariable condition
                || !defOf.TryGetValue(condition, out var definition))
                continue;

            var fallThrough = block.Successors.FirstOrDefault(successor => !ReferenceEquals(successor, jumpTarget));

            // The check throws either when its condition holds (and the code that goes on is the fall through), or when
            // it does not (and the code that goes on is where the jump leads)
            bool throwsWhenTrue;
            Block thrower;
            string thrownType;

            if (GetInjectedThrowType(jumpTarget) is { } jumped)
                (throwsWhenTrue, thrower, thrownType) = (true, jumpTarget, jumped);
            else if (fallThrough != null && GetInjectedThrowType(fallThrough) is { } fell)
                (throwsWhenTrue, thrower, thrownType) = (false, fallThrough, fell);
            else
                continue;

            if (!IsInjectedCheck(definition, thrownType, throwsWhenTrue, defOf, out var typeTest))
                continue;

            if (throwsWhenTrue)
            {
                terminator.OpCode = OpCode.Nop;
                terminator.SetOperands();
            }
            else
            {
                terminator.OpCode = OpCode.Jump;
                terminator.SetOperands(jumpTarget);
            }

            // takes the phi operands which came along the edge with it
            cfg.RemoveEdge(block, thrower);
            block.CalculateBlockType();
            removedAny = true;

            // What a cast that is checked by hand is in IL is castclass, which does the check itself. The test of a
            // store into an array is not a cast at all, and the test that is left without a use is deleted.
            if (typeTest != null && thrownType == InvalidCast)
                typeTest.OpCode = OpCode.Castclass;
        }

        if (!removedAny)
            return;

        cfg.RemoveUnreachableBlocks();
        DeadCodeEliminator.Run(cfg);
    }

    private static bool IsInjectedCheck(Instruction definition, string thrownType, bool throwsWhenTrue, Dictionary<LocalVariable, Instruction> defOf, out Instruction? typeTest)
    {
        typeTest = null;

        switch (thrownType)
        {
            case NullReference:
                // x == 0 throws; x != 0 is what lets the code go on
                return definition.OpCode == (throwsWhenTrue ? OpCode.CheckEqual : OpCode.CheckNotEqual) && TestedAgainstZero(definition, out _);

            case IndexOutOfRange:
                return definition.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual;

            // The type test of a cast, or of a store into an array whose elements are of a type the value may not be, answers
            // null for what is not of the type
            case InvalidCast:
            case ArrayTypeMismatch:
                if (definition.OpCode != (throwsWhenTrue ? OpCode.CheckEqual : OpCode.CheckNotEqual) || !TestedAgainstZero(definition, out var tested))
                    return false;

                typeTest = FindTypeTest(tested, defOf);
                return typeTest != null;

            default:
                return false;
        }
    }

    // Whether a comparison is one with zero, which the lifter writes on either side, and what it compares with it
    private static bool TestedAgainstZero(Instruction comparison, out IOperand tested)
    {
        if (comparison.Operands[2] is Immediate { Value: 0 })
        {
            tested = comparison.Operands[1];
            return true;
        }

        tested = comparison.Operands[2];
        return comparison.Operands[1] is Immediate { Value: 0 };
    }

    // The type test the value is the answer of, with the copies of it looked through
    private static Instruction? FindTypeTest(IOperand value, Dictionary<LocalVariable, Instruction> defOf)
    {
        var visited = new HashSet<LocalVariable>();

        while (value is LocalVariable local && visited.Add(local) && defOf.TryGetValue(local, out var definition))
        {
            switch (definition)
            {
                case { OpCode: OpCode.Isinst }:
                    return definition;
                case { OpCode: OpCode.Move, Operands: [_, var source] }:
                    value = source;
                    continue;
            }

            break;
        }

        return null;
    }

    // The full name of the exception if this block does nothing but throw an injected check's exception, else null.
    private static string? GetInjectedThrowType(Block block)
    {
        string? thrown = null;

        // An exception that a helper makes and hands back to be raised, and the copies of it that are made on the way
        string? built = null;
        var holders = new HashSet<LocalVariable>();

        foreach (var instruction in block.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Nop or OpCode.Interrupt:
                case OpCode.Return when thrown != null:
                    continue;

                case OpCode.Throw when thrown == null && built == null
                    && instruction.Operands is [TypeAnalysisContext { FullName: NullReference or IndexOutOfRange or ArrayTypeMismatch or InvalidCast } exception]:
                    thrown = exception.FullName;
                    continue;

                case OpCode.Newobj when thrown == null && built == null
                    && instruction.Operands is [LocalVariable produced, TypeAnalysisContext { FullName: NullReference or IndexOutOfRange or ArrayTypeMismatch or InvalidCast } constructed]:
                    built = constructed.FullName;
                    holders.Add(produced);
                    continue;

                case OpCode.Move when built != null && instruction.Operands is [LocalVariable copy, LocalVariable original] && holders.Contains(original):
                    holders.Add(copy);
                    continue;

                // setting up the arguments of a call that is no longer there
                case OpCode.Move when instruction.Operands is [LocalVariable, _]:
                    continue;

                // The helper that makes the exception can be the one that throws it, jumped to as the last thing the method does,
                // and what it would return is then what is thrown
                case OpCode.Throw or OpCode.Return when thrown == null && built != null && instruction.Operands is [LocalVariable raised] && holders.Contains(raised):
                    thrown = built;
                    continue;

                default:
                    return null;
            }
        }

        return thrown;
    }
}
