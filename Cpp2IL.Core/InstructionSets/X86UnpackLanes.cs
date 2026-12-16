using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Utils;
using Iced.Intel;

namespace Cpp2IL.Core.InstructionSets;

/// <summary>
/// Follows the SIMD "unpack" idiom - movd, punpcklbw and punpcklwd against a zeroed register, cvtdq2ps - which is
/// how MSVC turns adjacent bytes into the components of a Vector2Int or Vector3.
///
/// ISIL has no lanes, a register is one value, so lifting one instruction at a time keeps only the lowest lane and
/// every .y after it is lost. This walks the method ahead of the lifting and works out which bytes end up in which
/// lane, so that the lifter can read each byte on its own, carry the upper lanes in registers of their own, and
/// split a vector store into one store per lane.
///
/// Straight-line only: everything is forgotten at a branch target. A lane is either certainly known or not claimed
/// at all, and whatever is not claimed is lifted as before.
/// </summary>
internal sealed class X86UnpackLanes
{
    /// <summary>What the lifter has to do differently at one instruction.</summary>
    internal sealed class Step
    {
        /// <summary>Bytes of the source memory operand to read on their own, ahead of the instruction.</summary>
        public List<(ISIL.Register Into, int Offset)> ByteLoads { get; } = [];

        /// <summary>Lifted in place of the instruction, where the usual lifting would lose the lanes.</summary>
        public (ISIL.OpCode OpCode, ISIL.IOperand[] Operands)? Instead { get; set; }

        /// <summary>Lanes above the lowest that a cvtdq2ps converts.</summary>
        public List<(ISIL.Register Into, ISIL.IOperand From)> LaneConverts { get; } = [];

        /// <summary>Lanes above the lowest that a vector store writes, by their offset from the lowest one.</summary>
        public List<(int Offset, ISIL.IOperand Value)> LaneStores { get; } = [];
    }

    private enum Layout
    {
        Bytes, // four bytes in the low dword, everything above them zero
        Words, // those bytes widened to 16 bits each, everything above them zero
        Dwords // four 32-bit lanes; the lowest is the register's own value, so only 1 to 3 are tracked
    }

    private sealed record Content(Layout Layout, ISIL.IOperand?[] Parts);

    private static readonly ISIL.IOperand Zero = new ISIL.Immediate(0);

    // what a call does not preserve on Windows x64
    private static readonly string[] VolatileRegisters =
        ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11", "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5"];

    private readonly Dictionary<string, Content> _registers = [];
    private readonly Dictionary<string, (ulong IP, int Offset)> _bytes = [];
    private readonly HashSet<string> _requiredBytes = [];
    private readonly HashSet<Register> _stackBases = [Register.RSP];
    private readonly Dictionary<ulong, Step> _steps = [];
    private readonly InstructionInfoFactory _info = new();

    public static Dictionary<ulong, Step> Analyze(IReadOnlyList<Instruction> body)
    {
        var tracker = new X86UnpackLanes();

        // nothing to do without the idiom, and a jump table could enter a sequence halfway through
        if (!body.Any(i => i.Mnemonic == Mnemonic.Punpcklbw && i.Op1Kind == OpKind.Register)
            || body.Any(i => i.Mnemonic == Mnemonic.Jmp && i.Op0Kind == OpKind.Register))
            return tracker._steps;

        var branchTargets = new HashSet<ulong>(body
            .Where(i => i.Op0Kind is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64)
            .Select(i => i.NearBranchTarget));

        // the stack analyser turns a frame pointer's slots into stack slots as well
        foreach (var copy in body.Where(i => i is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Register, Op1Kind: OpKind.Register, Op1Register: Register.RSP }))
            tracker._stackBases.Add(copy.Op0Register);

        foreach (var instruction in body)
        {
            if (branchTargets.Contains(instruction.IP))
                tracker._registers.Clear();

            tracker.Visit(instruction);

            // nothing falls through from here, so whatever comes next is entered from somewhere else
            if (instruction.FlowControl is FlowControl.UnconditionalBranch or FlowControl.IndirectBranch
                or FlowControl.Return or FlowControl.Interrupt or FlowControl.Exception)
                tracker._registers.Clear();
        }

        return tracker._steps;
    }

    private void Visit(in Instruction instruction)
    {
        if (instruction.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
        {
            foreach (var register in VolatileRegisters)
                _registers.Remove(register);
            return;
        }

        // worked out from the state before the write, which the destination may be part of
        var result = Transfer(instruction);

        foreach (var used in _info.GetInfo(instruction).GetUsedRegisters())
        {
            if (used.Access is OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)
                _registers.Remove(KeyOf(used.Register));
        }

        if (result != null)
            _registers[KeyOf(instruction.Op0Register)] = result;
    }

    /// <summary>What the destination register holds after the instruction, null when it is not something tracked.</summary>
    private Content? Transfer(in Instruction instruction)
    {
        var toRegister = instruction.OpCount > 0 && instruction.Op0Kind == OpKind.Register;
        var fromRegister = instruction.OpCount > 1 && instruction.Op1Kind == OpKind.Register;

        switch (instruction.Mnemonic)
        {
            case Mnemonic.Xor or Mnemonic.Xorps or Mnemonic.Xorpd or Mnemonic.Pxor
                when toRegister && fromRegister && instruction.Op0Register == instruction.Op1Register && instruction.Op0Register.GetSize() >= 4:
                return new Content(Layout.Bytes, [Zero, Zero, Zero, Zero]);

            case Mnemonic.Movzx when toRegister && instruction.Op0Register.GetSize() >= 4:
            {
                if (instruction.Op1Kind == OpKind.Memory)
                    return Load(instruction, instruction.MemorySize.GetSize());

                if (Get(instruction.Op1Register) is not { Layout: Layout.Bytes, Parts: var parts })
                    return null;

                if (instruction.Op1Register.GetSize() == 2)
                    return new Content(Layout.Bytes, [parts[0], parts[1], Zero, Zero]);

                var high = instruction.Op1Register is Register.AH or Register.BH or Register.CH or Register.DH;
                return new Content(Layout.Bytes, [parts[high ? 1 : 0], Zero, Zero, Zero]);
            }

            case Mnemonic.Mov or Mnemonic.Movd or Mnemonic.Movq when toRegister && instruction.Op0Register.GetSize() >= 4:
            {
                if (instruction.Op1Kind == OpKind.Memory)
                    return instruction.MemorySize.GetSize() == 4 ? Load(instruction, 4) : null;

                if (!fromRegister || Get(instruction.Op1Register) is not { } source)
                    return null;

                if (source.Layout == Layout.Bytes)
                    return source;

                // only a movq carries more than the lowest lane
                if (instruction.Mnemonic != Mnemonic.Movq)
                    return null;

                if (instruction.Op0Register.IsVectorRegister())
                    return source.Layout == Layout.Words ? source : new Content(Layout.Dwords, [null, source.Parts[1], Zero, Zero]);

                // two lanes into one general register: a Vector2 or Vector2Int in the making
                if (source.Layout == Layout.Dwords && source.Parts[1] is { } upper && !IsZero(upper))
                    StepAt(instruction.IP).Instead = (ISIL.OpCode.Pack, [Operand(instruction.Op0Register), Operand(instruction.Op1Register), upper]);

                return null;
            }

            case Mnemonic.Movaps or Mnemonic.Movups or Mnemonic.Movapd or Mnemonic.Movupd or Mnemonic.Movdqa or Mnemonic.Movdqu:
                if (instruction.Op0Kind == OpKind.Memory)
                    Store(instruction, 4);
                return toRegister && fromRegister ? Get(instruction.Op1Register) : null;

            case Mnemonic.Movq or Mnemonic.Movsd when instruction.Op0Kind == OpKind.Memory:
                Store(instruction, 2);
                return null;

            case Mnemonic.Movsd or Mnemonic.Movss when toRegister && fromRegister:
            {
                // the low lane (movss) or the low two (movsd) move over, the rest of the destination stays
                var from = AsDwords(Get(instruction.Op1Register));
                var kept = AsDwords(Get(instruction.Op0Register));
                return new Content(Layout.Dwords, [null, instruction.Mnemonic == Mnemonic.Movsd ? from[1] : kept[1], kept[2], kept[3]]);
            }

            case Mnemonic.Punpcklbw when fromRegister:
            {
                if (!IsAllZero(Get(instruction.Op1Register)) || Get(instruction.Op0Register) is not { Layout: Layout.Bytes } bytes)
                    return null;

                Require(bytes.Parts);
                StepAt(instruction.IP).Instead = (ISIL.OpCode.Move, [Operand(instruction.Op0Register), bytes.Parts[0]!]);
                return new Content(Layout.Words, bytes.Parts);
            }

            case Mnemonic.Punpcklwd when fromRegister:
            {
                if (!IsAllZero(Get(instruction.Op1Register)) || Get(instruction.Op0Register) is not { Layout: Layout.Words } words)
                    return null;

                // the lowest lane is already the register's value
                StepAt(instruction.IP).Instead = (ISIL.OpCode.Nop, []);
                return new Content(Layout.Dwords, [null, words.Parts[1], words.Parts[2], words.Parts[3]]);
            }

            case Mnemonic.Cvtdq2ps when fromRegister:
            {
                if (Get(instruction.Op1Register) is not { } source)
                    return null;

                var lanes = AsDwords(source);
                var converted = new ISIL.IOperand?[4];

                for (var lane = 1; lane < 4; lane++)
                {
                    if (lanes[lane] is not { } value)
                        continue;

                    if (IsZero(value))
                    {
                        converted[lane] = new ISIL.FloatLiteral(0);
                        continue;
                    }

                    var into = new ISIL.Register(null, $"lane_{instruction.IP}_{lane}");
                    StepAt(instruction.IP).LaneConverts.Add((into, value));
                    converted[lane] = into;
                }

                return new Content(Layout.Dwords, converted);
            }

            default:
                return null;
        }
    }

    private Content? Load(in Instruction instruction, int size)
    {
        // a stack slot is a single value to the stack analyser, so its bytes cannot be picked apart
        if (size is not (1 or 2 or 4) || _stackBases.Contains(instruction.MemoryBase))
            return null;

        var parts = new ISIL.IOperand?[] { Zero, Zero, Zero, Zero };

        for (var i = 0; i < size; i++)
        {
            var into = new ISIL.Register(null, $"byte_{instruction.IP}_{i}");
            _bytes[into.Name] = (instruction.IP, i);
            parts[i] = into;
        }

        return new Content(Layout.Bytes, parts);
    }

    // a byte is only worth reading on its own once an unpack has actually spread it into a lane
    private void Require(ISIL.IOperand?[] parts)
    {
        foreach (var part in parts)
        {
            if (part is ISIL.Register register && _requiredBytes.Add(register.Name))
            {
                var (ip, offset) = _bytes[register.Name];
                StepAt(ip).ByteLoads.Add((register, offset));
            }
        }
    }

    private void Store(in Instruction instruction, int lanes)
    {
        if (instruction.Op1Kind != OpKind.Register || Get(instruction.Op1Register) is not { Layout: Layout.Dwords, Parts: var parts })
            return;

        if (parts.Skip(1).Take(lanes - 1).Any(part => part is null))
            return;

        for (var lane = 1; lane < lanes; lane++)
            StepAt(instruction.IP).LaneStores.Add((4 * lane, parts[lane]!));
    }

    // a register read as four 32-bit lanes, the lowest one aside
    private static ISIL.IOperand?[] AsDwords(Content? content) => content switch
    {
        null => new ISIL.IOperand?[4],
        { Layout: Layout.Dwords } => content.Parts,
        // words two and three make up the second lane, which is one value only while word three is zero
        { Layout: Layout.Words } => [null, IsZero(content.Parts[3]) ? content.Parts[2] : null, Zero, Zero],
        _ => [null, Zero, Zero, Zero]
    };

    private static bool IsZero(ISIL.IOperand? part) => part is ISIL.Immediate { Value: 0 } or ISIL.FloatLiteral { Value: 0 };

    private static bool IsAllZero(Content? content) => content is { Layout: Layout.Bytes or Layout.Words } && content.Parts.All(IsZero);

    private Content? Get(Register register) => _registers.TryGetValue(KeyOf(register), out var content) ? content : null;

    private Step StepAt(ulong ip)
    {
        if (!_steps.TryGetValue(ip, out var step))
            _steps[ip] = step = new Step();

        return step;
    }

    private static ISIL.Register Operand(Register register) => new(null, KeyOf(register));

    // the lifter's name for the register; a ymm write ends what was known about its xmm half
    private static string KeyOf(Register register) => register.IsVectorRegister() ? "xmm" + register.GetNumber() : X86Utils.GetRegisterName(register);
}
