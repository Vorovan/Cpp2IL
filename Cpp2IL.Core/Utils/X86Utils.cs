using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;
using LibCpp2IL;

namespace Cpp2IL.Core.Utils;

public static class X86Utils
{
    private static readonly Regex UpscaleRegex = new Regex("(?:^|([^a-zA-Z]))e([a-z]{2})", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, string> CachedUpscaledRegisters = new();
    private static readonly ConcurrentDictionary<Register, string> CachedX86RegNamesNew = new();

    public static unsafe InstructionList Disassemble(ReadOnlySpan<byte> bytes, ulong methodBase, bool is32Bit)
    {
        fixed (byte* ptr = bytes)
        {
            var codeReader = new MemoryCodeReader(ptr, bytes.Length);
            var decoder = Decoder.Create(is32Bit ? 32 : 64, codeReader);
            decoder.IP = methodBase;
            var endRip = decoder.IP + (uint)bytes.Length;

            InstructionList instructions = [];
            while (decoder.IP < endRip)
                instructions.Add(decoder.Decode());

            return instructions;
        }
    }

    public static unsafe InstructionList Iterate(ReadOnlySpan<byte> bytes, ulong methodBase, bool is32Bit)
    {
        fixed (byte* ptr = bytes)
        {
            var codeReader = new MemoryCodeReader(ptr, bytes.Length);
            var decoder = Decoder.Create(is32Bit ? 32 : 64, codeReader);
            decoder.IP = methodBase;

            InstructionList instructions = [];

            decoder.Decode(out var instruction);
            while (!instruction.IsInvalid)
            {
                instructions.Add(instruction);
                decoder.Decode(out instruction);
            }

            return instructions;
        }
    }

    public static IEnumerable<Instruction> Iterate(MethodAnalysisContext context)
    {
        return Iterate(context.RawBytes.AsSpan(), context.UnderlyingPointer, context.AppContext.Binary.is32Bit);
    }

    public static BinarySlice GetRawManagedOrCaCacheGenMethodBody(ulong ptr, bool isCaGen, ApplicationAnalysisContext appContext)
    {
        var binary = appContext.Binary;
        var rawAddr = binary.MapVirtualAddressToRaw(ptr, false);

        if (rawAddr <= 0)
            return BinarySlice.Empty;

        var virtStartNextFunc = appContext.GetAddressOfNextFunctionStart(ptr);

        if (virtStartNextFunc == 0 || (isCaGen && virtStartNextFunc - ptr > 50000))
        {
            GetMethodBodyAtVirtAddressNew(ptr, false, appContext, out var ret);
            return ret;
        }

        var ra2 = binary.MapVirtualAddressToRaw(virtStartNextFunc, false);

        if (ra2 <= 0)
        {
            //Don't have a known end point => fall back
            GetMethodBodyAtVirtAddressNew(ptr, false, appContext, out var ret);
            return ret;
        }

        var startOfNextFunc = (int)ra2;

        if (startOfNextFunc < rawAddr)
        {
            Logger.WarnNewline($"StartOfNextFunc returned va 0x{virtStartNextFunc:X}, raw address 0x{startOfNextFunc:X}, for raw address 0x{rawAddr:X}. It should be more than raw address. Falling back to manual, slow, decompiler-based approach.");
            GetMethodBodyAtVirtAddressNew(ptr, false, appContext, out var ret);
            return ret;
        }

        var rawBinary = binary.GetRawBinaryContent();

        var lastPos = startOfNextFunc - 1;

        if (lastPos >= rawBinary.Length)
        {
            Logger.WarnNewline($"StartOfNextFunc returned va 0x{virtStartNextFunc:X}, raw address 0x{startOfNextFunc:X}, for raw address 0x{rawAddr:X}. LastPos should be less than the raw array length. Falling back to manual, slow, decompiler-based approach.");
            GetMethodBodyAtVirtAddressNew(ptr, false, appContext, out var ret);
            return ret;
        }

        while (rawBinary[lastPos] == 0xCC && lastPos > rawAddr)
            lastPos--;

        var span = rawBinary.Slice((int)rawAddr, (int)(lastPos - rawAddr + 1));

        var imageBase = ptr - binary.GetRva(ptr);

        if (TryFindJumpTableStart(span, ptr, virtStartNextFunc, imageBase, binary.is32Bit, out var startIndex, out var jumpTableElements))
        {
            // TODO: Figure out what to do with jumpTableElements, how do we handle returning it from this function?
            // we might need to return the address it was found at in TryFindJumpTableStart function too
            // Should clean up the way we handle the bytes array too
            /*
            foreach (var element in jumpTableElements)
                //Logger.InfoNewline($"Jump table element: 0x{element:x8}.");
            */
            return new BinarySlice(binary, (int)rawAddr, startIndex);
        }

        var region = rawBinary.Slice((int)rawAddr, startOfNextFunc - (int)rawAddr);

        return new BinarySlice(binary, (int)rawAddr, KeepLastInstructionWhole(region, span.Length, ptr, binary.is32Bit));
    }

    /// <summary>
    /// Functions are padded with <c>int3</c>, which is 0xCC, and 0xCC is also the last byte of <c>eb cc</c>, a jump back by 0x34 bytes that can end a loop.
    /// Taking the padding off then leaves that instruction one byte short. This gives the length of the function that keeps its last instruction whole.
    /// </summary>
    /// <param name="region">The bytes from the start of the function to the start of the next one, padding included.</param>
    /// <param name="length">The length of the function without the padding.</param>
    internal static unsafe int KeepLastInstructionWhole(ReadOnlySpan<byte> region, int length, ulong methodPtr, bool is32Bit)
    {
        // a return is by far the most common end, and it is complete as it is
        if (length >= region.Length || length <= 0 || region[length - 1] == 0xC3)
            return length;

        fixed (byte* ptr = region)
        {
            var decoder = Decoder.Create(is32Bit ? 32 : 64, new MemoryCodeReader(ptr, region.Length));
            decoder.IP = methodPtr;

            var limit = methodPtr + (ulong)length;

            while (decoder.IP < limit)
            {
                decoder.Decode(out var instruction);

                // not code all the way to the end; whatever is there, it is not an instruction that the padding cut short
                if (instruction.IsInvalid)
                    return length;
            }

            // past the length only when the last instruction goes on into the bytes that were taken off
            return (int)(decoder.IP - methodPtr);
        }
    }

    /// <summary>
    /// Finds where the jump table that the compiler leaves behind the code of a function begins, if there is one.
    /// A table is a run of 32-bit offsets from the image base, each of them pointing into the function, and it starts where an instruction would.
    /// </summary>
    /// <remarks>
    /// An offset that points into the function is not always an entry of a table.
    /// The instruction that reads a table, <c>mov eax, [r12+rax*4+offset]</c>, has the offset of the table in it, and cutting the function there loses
    /// everything after that instruction, which for a function that has more code behind its <c>switch</c> is most of the function. That offset is in the
    /// middle of an instruction. An instruction can also start with bytes that read as an offset, <c>je +0x9b</c> is 0x009b840f, and then the code goes on
    /// after it. What is left at the end of the function after an entry is another entry, or the zeroes of the table of indices that goes with
    /// the table, or nothing at all.
    /// </remarks>
    internal static bool TryFindJumpTableStart(ReadOnlySpan<byte> methodBytes, ulong methodPtr, ulong nextMethodPtr, ulong imageBase, bool is32Bit, out int startIndex, out List<ulong> jumpTableElements)
    {
        startIndex = 0;
        jumpTableElements = [];

        bool PointsIntoFunction(uint entry)
        {
            var address = entry + imageBase;
            return address > methodPtr && address < nextMethodPtr;
        }

        HashSet<int>? instructionStarts = null;
        var decodedUpTo = 0;

        // entries are 4-byte aligned in the image, so look at the offsets that are
        for (var i = (int)((4 - methodPtr % 4) % 4); i + 4 <= methodBytes.Length; i += 4)
        {
            if (!PointsIntoFunction(methodBytes.ReadUInt(i)))
                continue;

            // where the code that comes before is made of instructions, a table starts between two of them.
            // Past what can be decoded there is nothing to compare with.
            instructionStarts ??= FindInstructionStarts(methodBytes, methodPtr, is32Bit, out decodedUpTo);

            if (i <= decodedUpTo && !instructionStarts.Contains(i))
                continue;

            var followedByAnEntry = i + 8 <= methodBytes.Length && PointsIntoFunction(methodBytes.ReadUInt(i + 4));

            if (!followedByAnEntry && !IsPadding(methodBytes[(i + 4)..]))
                continue;

            startIndex = i;

            for (var j = i; j + 4 <= methodBytes.Length && PointsIntoFunction(methodBytes.ReadUInt(j)); j += 4)
                jumpTableElements.Add(methodBytes.ReadUInt(j));

            return true;
        }

        return false;
    }

    private static bool IsPadding(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            if (b is not (0x00 or 0xCC))
                return false;

        return true;
    }

    /// <summary>
    /// The offsets in the bytes at which an instruction starts, up to the first thing that is not an instruction, where decoding stops.
    /// That offset is one at which an instruction would start, so it is in the set as well.
    /// </summary>
    private static unsafe HashSet<int> FindInstructionStarts(ReadOnlySpan<byte> bytes, ulong methodPtr, bool is32Bit, out int decodedUpTo)
    {
        var starts = new HashSet<int>();

        fixed (byte* ptr = bytes)
        {
            var decoder = Decoder.Create(is32Bit ? 32 : 64, new MemoryCodeReader(ptr, bytes.Length));
            decoder.IP = methodPtr;

            while (true)
            {
                var offset = (int)(decoder.IP - methodPtr);
                starts.Add(offset);
                decoder.Decode(out var instruction);

                if (instruction.IsInvalid)
                {
                    decodedUpTo = offset;
                    return starts;
                }
            }
        }
    }

    public static InstructionList GetMethodBodyAtVirtAddressNew(ulong addr, bool peek, ApplicationAnalysisContext appContext, int peekLength = DefaultPeekLength) => GetMethodBodyAtVirtAddressNew(addr, peek, appContext, out _, peekLength);

    public const int DefaultPeekLength = 50;

    public static InstructionList GetMethodBodyAtVirtAddressNew(ulong addr, bool peek, ApplicationAnalysisContext appContext, out BinarySlice rawBytes, int peekLength = DefaultPeekLength)
    {
        var binary = appContext.Binary;
        var ret = new InstructionList();
        var rawAddr = binary.MapVirtualAddressToRaw(addr);

        if (rawAddr < 0 || rawAddr >= binary.RawLength)
        {
            Logger.ErrorNewline($"Invalid call to GetMethodBodyAtVirtAddressNew, virt addr {addr} resolves to raw {rawAddr} which is out of bounds");
            rawBytes = BinarySlice.Empty;
            return ret;
        }

        var functionStart = addr;
        var functionLength = 0;
        var rawBinary = binary.GetRawBinaryContent();
        var startOfNextFunc = appContext.GetAddressOfNextFunctionStart(addr);
        var startOffset = (int)rawAddr;
        var con = true;

        while (con)
        {
            if (addr >= startOfNextFunc)
                break;

            functionLength++;

            ret = Disassemble(rawBinary.Slice(startOffset, functionLength), functionStart, binary.is32Bit);

            if (ret.All(i => i.Mnemonic != Mnemonic.INVALID) && ret.Any(i => i.Code == Code.Int3))
                con = false;

            if (peek && functionLength > peekLength)
                con = false;
            else if (functionLength > 50000)
                con = false; // Sanity breakout.

            addr++;
            if (startOffset + functionLength >= rawBinary.Length)
                con = false;
        }

        rawBytes = new BinarySlice(binary, startOffset, functionLength);

        return ret;
    }

    public static string UpscaleRegisters(string replaceIn)
    {
        if (CachedUpscaledRegisters.TryGetValue(replaceIn, out var reg))
            return reg;

        if (replaceIn.Length < 2) return replaceIn;

        //Special case the few 8-bit register: "al" => "rax" etc
        if (replaceIn == "al")
            return "rax";
        if (replaceIn == "bl")
            return "rbx";
        if (replaceIn == "dl")
            return "rdx";
        if (replaceIn == "ax")
            return "rax";
        if (replaceIn == "cx" || replaceIn == "cl")
            return "rcx";

        //R9d, etc.
        if (replaceIn[0] == 'r' && replaceIn[^1] == 'd')
            return replaceIn.Substring(0, replaceIn.Length - 1);

        var ret = UpscaleRegex.Replace(replaceIn, "$1r$2");
        CachedUpscaledRegisters.TryAdd(replaceIn, ret);

        return ret;
    }

    public static string GetFloatingRegister(string original)
    {
        switch (original)
        {
            case "rcx":
                return "xmm0";
            case "rdx":
                return "xmm1";
            case "r8":
                return "xmm2";
            case "r9":
                return "xmm3";
            default:
                return original;
        }
    }

    public static string GetRegisterName(Register register)
    {
        if (register == Register.None) return "";

        if (!CachedX86RegNamesNew.TryGetValue(register, out var ret))
        {
            if (!register.IsVectorRegister())
                ret = register.GetFullRegister().ToString().ToLowerInvariant();
            else
                ret = UpscaleRegisters(register.ToString().ToLower());

            CachedX86RegNamesNew[register] = ret;
        }

        return ret;
    }

    private sealed unsafe class MemoryCodeReader(byte* ptr, int length) : CodeReader
    {
        private int _position;

        public override int ReadByte()
        {
            if (_position >= length)
                return -1;

            return ptr[_position++];
        }
    }
}
