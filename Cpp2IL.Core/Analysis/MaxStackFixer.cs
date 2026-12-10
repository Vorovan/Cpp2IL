using System;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// The recovery format turns off build-time max stack computation, which leaves <c>MaxStack = 0</c> in
/// every body. Decompilers read that literally: ILSpy answers with "Unknown result type (might be due to
/// invalid IL)" and then a cascade of bogus "Expected Obj, but got I4" mismatches over the whole method.
/// Computes the real depth, falling back to a branch-agnostic estimate for bodies whose recovered stack
/// does not balance.
/// </summary>
public static class MaxStackFixer
{
    public static void Fix(CilMethodBody body)
    {
        var estimate = Estimate(body);

        try
        {
            body.MaxStack = Math.Max(estimate, body.ComputeMaxStack());
        }
        catch (Exception)
        {
            // Genuinely imbalanced body: a generous bound is valid IL, 0 is not.
            body.MaxStack = Math.Max(body.MaxStack, estimate);
        }
    }

    private static int Estimate(CilMethodBody body)
    {
        var depth = 0;
        var max = 1;

        foreach (var instruction in body.Instructions)
        {
            var code = instruction.OpCode.Code;

            // leave / leave_s unwind out of the protected region and clear the stack
            if (code is CilCode.Leave or CilCode.Leave_S)
                depth = 0;

            depth += PushCount(instruction) - PopCount(instruction);

            if (depth < 0)
                depth = 0;

            if (depth > max)
                max = depth;
        }

        // Branch targets merge states, so a linear estimate needs slack to stay a valid upper bound
        return max + 8;
    }

    private static int PopCount(CilInstruction instruction) =>
        instruction.OpCode.StackBehaviourPop switch
        {
            CilStackBehaviour.Pop0 => 0,
            CilStackBehaviour.Pop1 => 1,
            CilStackBehaviour.PopI => 1,
            CilStackBehaviour.PopRef => 1,
            CilStackBehaviour.Pop1_Pop1 => 2,
            CilStackBehaviour.PopI_Pop1 => 2,
            CilStackBehaviour.PopI_PopI => 2,
            CilStackBehaviour.PopI_PopI8 => 2,
            CilStackBehaviour.PopI_PopR4 => 2,
            CilStackBehaviour.PopI_PopR8 => 2,
            CilStackBehaviour.PopRef_Pop1 => 2,
            CilStackBehaviour.PopRef_PopI => 2,
            CilStackBehaviour.PopI_PopI_PopI => 3,
            CilStackBehaviour.PopRef_PopI_PopI => 3,
            CilStackBehaviour.PopRef_PopI_PopI8 => 3,
            CilStackBehaviour.PopRef_PopI_PopR4 => 3,
            CilStackBehaviour.PopRef_PopI_PopR8 => 3,
            CilStackBehaviour.PopRef_PopI_PopRef => 3,
            CilStackBehaviour.PopRef_PopI_Pop1 => 3,
            CilStackBehaviour.PopAll => 0, // handled by the Leave special case
            CilStackBehaviour.VarPop => CallSiteDepth(instruction),
            _ => 1
        };

    private static int PushCount(CilInstruction instruction) =>
        instruction.OpCode.StackBehaviourPush switch
        {
            CilStackBehaviour.Push0 => 0,
            CilStackBehaviour.Push1_Push1 => 2,
            CilStackBehaviour.VarPush => ReturnsValue(instruction) ? 1 : 0,
            CilStackBehaviour.Push1 or CilStackBehaviour.PushI or CilStackBehaviour.PushI8
                or CilStackBehaviour.PushR4 or CilStackBehaviour.PushR8 or CilStackBehaviour.PushRef => 1,
            _ => 1
        };

    /// <summary>
    /// Stack slots a call consumes: the parameters, plus the instance for an instance call.
    /// </summary>
    private static int CallSiteDepth(CilInstruction instruction)
    {
        if (instruction.Operand is not IMethodDescriptor descriptor)
            return instruction.Operand is IFieldDescriptor { Signature: { } fieldSignature } && fieldSignature.HasThis ? 1 : 1;

        var signature = descriptor.Signature;

        if (signature is null)
            return 1;

        return signature.ParameterTypes.Count + (signature.HasThis ? 1 : 0);
    }

    private static bool ReturnsValue(CilInstruction instruction) =>
        instruction.Operand is IMethodDescriptor { Signature: { } signature }
        && signature.ReturnType.ElementType != ElementType.Void;
}
