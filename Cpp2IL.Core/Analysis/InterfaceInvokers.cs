using System.Collections.Generic;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Recognises the functions that a generic interface call goes through when the compiler does not write the lookup out in place:
/// <c>Invoker(slot, interface, obj, arguments...)</c>, which finds the method in the vtable of the object and passes the call on to it.
/// </summary>
internal static class InterfaceInvokers
{
    private const int MaxInstructions = 80;

    /// <summary>
    /// How many arguments, besides the object, the invoker at the address passes on, or null when it is not an invoker.
    /// </summary>
    public static int? ArgumentCount(ApplicationAnalysisContext appContext, ulong address)
    {
        var count = appContext.InterfaceInvokerArgumentsByAddress.GetOrAdd(address, static (a, app) => Read(app, a), appContext);
        return count < 0 ? null : count;
    }

    private static int Read(ApplicationAnalysisContext appContext, ulong address)
    {
        var binary = appContext.Binary;

        if (binary.is32Bit || appContext.MethodsByAddress.ContainsKey(address) || !binary.TryMapVirtualAddressToRaw(address, out var raw) || raw <= 0)
            return -1;

        var content = binary.GetRawBinaryContent();
        var length = System.Math.Min(MaxInstructions * 15, content.Length - (int)raw);

        if (length <= 0)
            return -1;

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(content.Slice((int)raw, length).ToArray()));
        decoder.IP = address;

        var classOfObject = false;
        var slotFromFirstArgument = false;
        var comparesInterface = false;
        var jumpsThroughEntry = false;
        var methodInfoRegister = Register.None;
        var readsFirstArgument = false;
        var holdsObject = new HashSet<Register> { Register.R8 };

        for (var i = 0; i < MaxInstructions; i++)
        {
            decoder.Decode(out var instruction);

            if (instruction.IsInvalid || instruction.Mnemonic == Mnemonic.Int3)
                break;

            // mov r11, [r8]: the class of the object, which is the third argument, though it may have been moved out of r8 first
            if (instruction is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Register, Op1Kind: OpKind.Register }
                && holdsObject.Contains(instruction.Op1Register))
                holdsObject.Add(instruction.Op0Register);

            classOfObject |= instruction is { Mnemonic: Mnemonic.Mov, Op1Kind: OpKind.Memory, MemoryIndex: Register.None }
                             && holdsObject.Contains(instruction.MemoryBase) && instruction.MemoryDisplacement64 == 0;

            // movzx r8d, cx: the slot is the first argument
            slotFromFirstArgument |= instruction is { Mnemonic: Mnemonic.Movzx, Op1Kind: OpKind.Register, Op1Register: Register.CX };

            // cmp [table+i*8], rdx: the interface is the second
            comparesInterface |= instruction is { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Memory, Op1Kind: OpKind.Register, Op1Register: Register.RDX };

            // jmp [rax], or call [rax] when the invoker has its own copy of a large struct argument to keep on the stack meanwhile
            jumpsThroughEntry |= instruction is { Mnemonic: Mnemonic.Jmp or Mnemonic.Call, Op0Kind: OpKind.Memory, MemoryBase: Register.RAX, MemoryIndex: Register.None }
                                 && instruction.MemoryDisplacement64 == 0;

            // mov r8, [rax+8]: the MethodInfo of the method, passed behind the arguments; which register says how many there are
            if (instruction is { Mnemonic: Mnemonic.Mov, Op0Kind: OpKind.Register, Op1Kind: OpKind.Memory, MemoryBase: Register.RAX, MemoryIndex: Register.None }
                && instruction.MemoryDisplacement64 == 8)
                methodInfoRegister = instruction.Op0Register;

            // mov rbx, r9 or movaps xmm6, xmm3: the argument is taken out of the fourth position before the lookup
            readsFirstArgument |= instruction.Op1Kind == OpKind.Register
                                  && instruction.Op1Register.GetFullRegister() is Register.R9 or Register.ZMM3;
        }

        if (!classOfObject || !slotFromFirstArgument || !comparesInterface || !jumpsThroughEntry)
            return -1;

        return methodInfoRegister switch
        {
            Register.RDX => 0,
            Register.R8 when readsFirstArgument => 1,
            _ => -1
        };
    }
}
