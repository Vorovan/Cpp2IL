using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;

namespace Cpp2IL.Core.InstructionSets;

/// <summary>
/// Puts the body of a small native helper back into the method that calls it, so that it reads like the checks and accesses the
/// compiler usually writes out in place.
/// </summary>
/// <remarks>
/// The runtime has a number of tiny functions that the compiler calls when it does not want to repeat the code: a null check, a read
/// or a write of an array element with its bounds check. Seen from the caller they are calls to nothing in particular. All of them are
/// of one shape: a test, a conditional jump to a cold stub that throws, the work, and a return (or a tail call into the write barrier).
/// Only that shape is expanded, and only when everything in it is understood.
/// </remarks>
internal static class X86HelperInliner
{
    private const int MaxInstructions = 40;

    /// <summary>Addresses for the instructions that come from somewhere else. No code of the game is up here.</summary>
    private const ulong SyntheticBase = 0xFFFF_0000_0000_0000;

    /// <param name="Hot">The instructions that run when the checks pass, without the frame set up and taken down around them and without the exit.</param>
    /// <param name="Cold">The function each cold stub calls, keyed by the address the jump to the stub goes to.</param>
    /// <param name="TailCall">The function the helper goes on into instead of returning, or 0.</param>
    internal sealed record Helper(List<Instruction> Hot, Dictionary<ulong, ulong> Cold, ulong TailCall);

    /// <summary>The body with the calls to inlinable helpers replaced by what the helpers do.</summary>
    public static List<Instruction> Expand(ApplicationAnalysisContext appContext, List<Instruction> body)
    {
        if (appContext.Binary.is32Bit)
            return body;

        List<Instruction>? result = null;
        var stubs = new List<Instruction>();
        var synthetic = SyntheticBase;

        for (var i = 0; i < body.Count; i++)
        {
            var instruction = body[i];
            var helper = instruction.Mnemonic == Mnemonic.Call && instruction.Op0Kind == OpKind.NearBranch64 && i + 1 < body.Count
                ? GetHelper(appContext, instruction.NearBranchTarget)
                : null;

            if (helper == null)
            {
                result?.Add(instruction);
                continue;
            }

            result ??= body.Take(i).ToList();

            // whatever jumped to the call now has to land on the first thing that takes its place
            var first = true;
            var stubAddresses = new Dictionary<ulong, ulong>();

            foreach (var (target, thrower) in helper.Cold)
            {
                stubAddresses[target] = synthetic;
                stubs.Add(Call(synthetic++, thrower));
                // not the int3 that follows such a call in the game: what is behind it must not be reached from it, or the stubs make a chain
                // in which every one of them is a place where all that came before comes together
                stubs.Add(Instruction.Create(Code.Retnq).At(synthetic++));
            }

            foreach (var inlined in helper.Hot)
            {
                var copy = inlined;
                copy.IP = first ? instruction.IP : synthetic++;

                if (copy.FlowControl == FlowControl.ConditionalBranch)
                    copy.NearBranch64 = stubAddresses[inlined.NearBranchTarget];

                result.Add(copy);
                first = false;
            }

            if (helper.TailCall != 0)
                result.Add(Call(first ? instruction.IP : synthetic++, helper.TailCall));
            else if (first)
                result.Add(Instruction.Create(Code.Nopd).At(instruction.IP));
        }

        if (result == null)
            return body;

        // the stubs go behind the method, where the compiler puts its own; the method must not run into them
        if (result[^1].FlowControl is not (FlowControl.Return or FlowControl.UnconditionalBranch))
            result.Add(Instruction.Create(Code.Retnq).At(synthetic++));

        result.AddRange(stubs);
        return result;
    }

    private static Instruction At(this Instruction instruction, ulong address)
    {
        instruction.IP = address;
        return instruction;
    }

    private static Instruction Call(ulong address, ulong target) => Instruction.CreateBranch(Code.Call_rel32_64, target).At(address);

    public static Helper? GetHelper(ApplicationAnalysisContext appContext, ulong address)
    {
        if (appContext.MethodsByAddress.ContainsKey(address))
            return null;

        address = X86InstructionSet.ResolveThunkTarget(appContext, address) ?? address;

        return appContext.InlinableHelpersByAddress.GetOrAdd(address, static (a, app) => Read(app, a), appContext);
    }

    private static Helper? Read(ApplicationAnalysisContext appContext, ulong address)
    {
        if (appContext.MethodsByAddress.ContainsKey(address))
            return null;

        var keyFunctions = appContext.GetOrCreateKeyFunctionAddresses();

        if (keyFunctions.TryGetKeyFunctionName(address, out _) || Decode(appContext, address) is not { } code)
            return null;

        // the work ends at the first return or jump away; the stubs that throw are behind it
        var exit = code.FindIndex(i => i.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch);

        if (exit < 0)
            return null;

        ulong tailCall = 0;

        if (code[exit].FlowControl == FlowControl.UnconditionalBranch)
        {
            tailCall = code[exit].NearBranchTarget;

            if (!keyFunctions.TryGetKeyFunctionName(tailCall, out _))
                return null;
        }

        var cold = new Dictionary<ulong, ulong>();
        var hot = new List<Instruction>();
        var frame = 0L;

        for (var i = 0; i < exit; i++)
        {
            var instruction = code[i];

            // the helper's own frame: it is only there for the call to the thrower, and the work does not use it
            if (instruction.Mnemonic is Mnemonic.Sub or Mnemonic.Add && instruction.Op0Kind == OpKind.Register
                                                                   && instruction.Op0Register == Register.RSP
                                                                   && instruction.Op1Kind is OpKind.Immediate8to64 or OpKind.Immediate32to64)
            {
                var amount = (long)instruction.GetImmediate(1);
                frame += instruction.Mnemonic == Mnemonic.Sub ? amount : -amount;
                continue;
            }

            if (instruction.FlowControl == FlowControl.ConditionalBranch)
            {
                var thrower = ThrowerAt(appContext, code, exit, instruction.NearBranchTarget);

                if (thrower == 0)
                    return null;

                cold[instruction.NearBranchTarget] = thrower;
            }
            else if (!IsPlain(instruction))
                return null;

            hot.Add(instruction);
        }

        return frame == 0 && cold.Count > 0 ? new Helper(hot, cold, tailCall) : null;
    }

    /// <summary>The function the stub at the target calls, if it is a stub that does nothing but throw.</summary>
    private static ulong ThrowerAt(ApplicationAnalysisContext appContext, List<Instruction> code, int exit, ulong target)
    {
        var index = code.FindIndex(exit + 1, i => i.IP == target);

        if (index < 0 || code[index] is not { Mnemonic: Mnemonic.Call, Op0Kind: OpKind.NearBranch64 } call)
            return 0;

        return ThrowHelperRecovery.GetThrownException(appContext, call.NearBranchTarget) != null ? call.NearBranchTarget : 0;
    }

    /// <summary>Whether this only moves or computes values, without touching the stack or anything that is relative to where it is.</summary>
    private static bool IsPlain(in Instruction instruction)
    {
        if (instruction.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movsxd or Mnemonic.Lea
            or Mnemonic.Test or Mnemonic.Cmp or Mnemonic.Add or Mnemonic.Sub or Mnemonic.Imul or Mnemonic.Shl or Mnemonic.Shr or Mnemonic.Sar
            or Mnemonic.And or Mnemonic.Or or Mnemonic.Xor or Mnemonic.Movups or Mnemonic.Movaps or Mnemonic.Movdqu or Mnemonic.Movdqa
            or Mnemonic.Movss or Mnemonic.Movsd or Mnemonic.Movq or Mnemonic.Movd))
            return false;

        for (var operand = 0; operand < instruction.OpCount; operand++)
            if (instruction.GetOpKind(operand) == OpKind.Register && instruction.GetOpRegister(operand).GetFullRegister() is Register.RSP or Register.RBP)
                return false;

        return instruction.MemoryBase is not (Register.RSP or Register.RBP or Register.RIP);
    }

    /// <summary>The instructions of a small function, up to the last one that anything in it can get to.</summary>
    private static List<Instruction>? Decode(ApplicationAnalysisContext appContext, ulong address)
    {
        var binary = appContext.Binary;

        if (!binary.TryMapVirtualAddressToRaw(address, out var raw) || raw <= 0)
            return null;

        var content = binary.GetRawBinaryContent();
        var length = System.Math.Min(MaxInstructions * 15, content.Length - (int)raw);

        if (length <= 0)
            return null;

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(content.Slice((int)raw, length).ToArray()));
        decoder.IP = address;

        var code = new List<Instruction>();
        var furthest = address;

        while (code.Count < MaxInstructions)
        {
            decoder.Decode(out var instruction);

            if (instruction.IsInvalid || instruction.FlowControl is FlowControl.IndirectBranch or FlowControl.IndirectCall)
                return null;

            code.Add(instruction);

            if (instruction.FlowControl == FlowControl.ConditionalBranch)
            {
                if (instruction.NearBranchTarget <= instruction.IP)
                    return null;

                furthest = System.Math.Max(furthest, instruction.NearBranchTarget);
            }

            // a return, a jump away or the breakpoint behind a call that does not return
            if (instruction.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.Interrupt && instruction.NextIP > furthest)
                return code;
        }

        return null;
    }
}
