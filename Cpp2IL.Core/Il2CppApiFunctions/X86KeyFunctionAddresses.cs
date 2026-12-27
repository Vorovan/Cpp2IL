using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using Iced.Intel;

namespace Cpp2IL.Core.Il2CppApiFunctions;

public class X86KeyFunctionAddresses : BaseKeyFunctionAddresses
{
    // Corlib methods which assign a reference to a field and so are followed by a write barrier. Several,
    // because any one of them can be stripped, and because agreement between them rules out a false match.
    private static readonly (string Namespace, string Type, string Method)[] WriteBarrierAnchors =
    [
        ("System.Threading.Tasks", "Task`1", "GetAwaiter"),
        ("System.Threading.Tasks", "Task", "GetAwaiter"),
        ("System.Threading", "ExecutionContext", "get_LogicalCallContext"),
        ("System.Threading", "CancellationTokenSource", "get_Token"),
        ("System", "BadImageFormatException", "get_Message"),
    ];

    // Corlib methods which test an object against an interface, with the as operator or with a cast, and so call IsInst with
    // the object and the class of the interface. Several of them, because agreement between them rules out a false match.
    private static readonly (string Namespace, string Type, string Method)[] TypeTestAnchors =
    [
        ("System.Collections", "Comparer", "Compare"), // a as IComparable
        ("System", "Convert", "ChangeType"), // value as IConvertible
        ("System", "Convert", "ToInt32"), // ((IConvertible)value).ToInt32(provider)
        ("System", "Convert", "ToString"),
        ("System", "Convert", "GetTypeCode"),
    ];

    private InstructionList? _cachedDisassembledBytes;

    private InstructionList DisassembleTextSection()
    {
        if (_cachedDisassembledBytes == null)
        {
            var binary = _appContext.Binary;
            var toDisasm = binary.GetEntirePrimaryExecutableSection();
            _cachedDisassembledBytes = X86Utils.Disassemble(toDisasm, binary.GetVirtualAddressOfPrimaryExecutableSection(), binary.is32Bit);
        }

        return _cachedDisassembledBytes;
    }

    public override void Find(ApplicationAnalysisContext applicationAnalysisContext)
    {
        base.Find(applicationAnalysisContext);

        _cachedDisassembledBytes = null; //Clean up once we're done finding everything
    }

    protected override IEnumerable<ulong> FindAllThunkFunctions(ulong addr, uint maxBytesBack = 0, params ulong[] addressesToIgnore)
    {
        //Disassemble .text
        var allInstructions = DisassembleTextSection();

        //Find all jumps to the target address
        var matchingJmps = allInstructions.Where(i => i.Mnemonic is Mnemonic.Jmp or Mnemonic.Call && i.NearBranchTarget == addr).ToList();

        foreach (var matchingJmp in matchingJmps)
        {
            if (addressesToIgnore.Contains(matchingJmp.IP)) continue;

            //Find this instruction in the raw file
            var binary = _appContext.Binary;
            var offsetInPe = (ulong)binary.MapVirtualAddressToRaw(matchingJmp.IP);
            if (offsetInPe == 0 || offsetInPe == (ulong)(binary.RawLength - 1))
                continue;

            //get next and previous bytes
            var previousByte = binary.GetByteAtRawAddress(offsetInPe - 1);
            var nextByte = binary.GetByteAtRawAddress(offsetInPe + (ulong)matchingJmp.Length);

            //Double-cc = thunk
            if (previousByte == 0xCC && nextByte == 0xCC)
            {
                yield return matchingJmp.IP;
                continue;
            }

            if (nextByte == 0xCC && maxBytesBack > 0)
            {
                for (ulong backtrack = 1; backtrack < maxBytesBack && offsetInPe - backtrack > 0; backtrack++)
                {
                    if (addressesToIgnore.Contains(matchingJmp.IP - (backtrack - 1)))
                        //Move to next jmp
                        break;

                    if (binary.GetByteAtRawAddress(offsetInPe - backtrack) == 0xCC)
                    {
                        yield return matchingJmp.IP - (backtrack - 1);
                        break;
                    }
                }
            }
        }
    }

    protected override ulong GetObjectIsInstFromSystemType()
    {
        // Type.IsInstanceOfType used to be an icall that ends in a call to IsInst, but it has been managed code for a long time now
        // (it asks IsAssignableFrom about the object's type), and the last call it makes is Object.GetType. What the compiled code
        // of the game does is a better guide: wherever an object is tested against an interface the class is handed to IsInst.
        Logger.Verbose("\tLooking for il2cpp::vm::Object::IsInst via the corlib methods which cast to an interface...");

        var votes = new Dictionary<ulong, int>();

        foreach (var (@namespace, typeName, methodName) in TypeTestAnchors)
        {
            var methods = ReflectionCache.GetType(typeName, @namespace)?.Methods?.Where(m => m.Name == methodName && m.MethodPointer != 0);

            if (methods == null)
                continue;

            foreach (var method in methods)
            {
                var body = X86Utils.GetMethodBodyAtVirtAddressNew(method.MethodPointer, false, _appContext);

                foreach (var target in FindTypeTestCalls(body).Select(call => ResolveTrampoline(call)).Distinct())
                    votes[target] = (votes.TryGetValue(target, out var count) ? count : 0) + 1;
            }
        }

        foreach (var vote in votes.OrderByDescending(v => v.Value))
        {
            if (vote.Value < 2)
                break;

            if (!LooksLikeIsInst(vote.Key))
                continue;

            Logger.VerboseNewline($"Found at 0x{vote.Key:X} (called by {vote.Value} of the checked methods)");
            return vote.Key;
        }

        Logger.VerboseNewline("Not found. Trying System.Type::IsInstanceOfType...");
        return GetObjectIsInstFromIsInstanceOfTypeIcall();
    }

    private ulong GetObjectIsInstFromIsInstanceOfTypeIcall()
    {
        var typeIsInstanceOfType = ReflectionCache.GetType("Type", "System")?.Methods?.FirstOrDefault(m => m.Name == "IsInstanceOfType");
        if (typeIsInstanceOfType == null)
        {
            Logger.VerboseNewline("Type or method not found, aborting.");
            return 0;
        }

        //IsInstanceOfType is a very simple ICall, that looks like this:
        //  Il2CppClass* klass = vm::Class::FromIl2CppType(type->type.type);
        //  return il2cpp::vm::Object::IsInst(obj, klass) != NULL;
        //The last call is to Object::IsInst

        Logger.Verbose($"IsInstanceOfType found at 0x{typeIsInstanceOfType.MethodPointer:X}...");
        var instructions = X86Utils.GetMethodBodyAtVirtAddressNew(typeIsInstanceOfType.MethodPointer, true, _appContext);

        var lastCall = instructions.LastOrDefault(i => i.Mnemonic == Mnemonic.Call);

        if (lastCall.Mnemonic == Mnemonic.INVALID)
        {
            Logger.VerboseNewline("Method does not match expected signature. Aborting.");
            return 0;
        }

        if (!LooksLikeIsInst(ResolveTrampoline(lastCall.NearBranchTarget)))
        {
            Logger.VerboseNewline($"The last call, to 0x{lastCall.NearBranchTarget:X}, is not IsInst. Aborting.");
            return 0;
        }

        Logger.VerboseNewline($"Success. IsInst found at 0x{lastCall.NearBranchTarget:X}");
        return lastCall.NearBranchTarget;
    }

    /// <summary>
    /// The targets of the calls in <paramref name="body"/> whose result is tested for null straight after, which is what is done
    /// with the answer of a cast or an as operator.
    /// </summary>
    private static IEnumerable<ulong> FindTypeTestCalls(InstructionList body)
    {
        for (var i = 0; i < body.Count; i++)
        {
            var call = body[i];

            if (call.Mnemonic != Mnemonic.Call || call.Op0Kind != OpKind.NearBranch64)
                continue;

            // call, then test rax, rax; a reload of the class for the next test may come between them
            for (var j = i + 1; j < body.Count && j <= i + 3; j++)
            {
                var next = body[j];

                if (next.FlowControl != FlowControl.Next)
                    break;

                if (next.Mnemonic == Mnemonic.Test && next.Op0Kind == OpKind.Register && next.Op1Kind == OpKind.Register
                    && next.Op0Register == next.Op1Register && next.Op0Register is Register.RAX or Register.EAX)
                {
                    yield return call.NearBranchTarget;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// IsInst(obj, klass) answers null for a null object without further ado, and otherwise reads the class out of the object.
    /// The functions that only look like it at a glance (Object.GetType, which also loads from the first argument) don't test.
    /// </summary>
    private bool LooksLikeIsInst(ulong address)
    {
        var body = X86Utils.GetMethodBodyAtVirtAddressNew(address, true, _appContext);
        var tested = false;

        foreach (var instruction in body)
        {
            if (instruction.FlowControl is FlowControl.Call or FlowControl.Return or FlowControl.IndirectCall)
                return false;

            if (instruction.Mnemonic == Mnemonic.Test && instruction.Op0Kind == OpKind.Register && instruction.Op1Kind == OpKind.Register && instruction.Op0Register == instruction.Op1Register)
                tested = true;
            else if (tested && instruction.Mnemonic == Mnemonic.Mov && instruction.Op0Kind == OpKind.Register && instruction.Op1Kind == OpKind.Memory
                     && instruction.MemoryDisplacement64 == 0 && instruction.MemoryIndex == Register.None && instruction.MemoryBase != Register.None && instruction.MemoryBase != Register.RSP)
                return true;
        }

        return false;
    }

    public override ulong ResolveTrampoline(ulong address) => X86InstructionSet.ResolveThunkTarget(_appContext, address) ?? address;

    protected override ulong FindInlineMetadataInitializer(ulong initializer)
    {
        // The initializer that follows its work with a memory barrier is a function that calls the work and has nothing else to do:
        //   sub rsp, 28h / call work / lock or [rsp], 0 / add rsp, 28h / ret
        // and the variant that hands the value back is then a trampoline to that work.
        var body = X86Utils.GetMethodBodyAtVirtAddressNew(initializer, true, _appContext);

        for (var i = 0; i + 1 < body.Count; i++)
        {
            if (body[i].Mnemonic != Mnemonic.Call || body[i].Op0Kind != OpKind.NearBranch64)
                continue;

            if (body[i + 1].Mnemonic != Mnemonic.Or || body[i + 1].Op0Kind != OpKind.Memory)
                return 0;

            var work = body[i].NearBranchTarget;

            return FindAllThunkFunctions(work, 0, initializer)
                .Select(thunk => (thunk, count: GetCallerCount(thunk)))
                .OrderByDescending(pair => pair.count)
                .FirstOrDefault().thunk;
        }

        return 0;
    }

    protected override ulong GetWriteBarrier()
    {
        Logger.Verbose("\tLooking for Il2CppCodeGenWriteBarrier via corlib reference-field stores...");

        var votes = new Dictionary<ulong, int>();

        foreach (var (@namespace, typeName, methodName) in WriteBarrierAnchors)
        {
            var method = ReflectionCache.GetType(typeName, @namespace)?.Methods?.FirstOrDefault(m => m.Name == methodName);

            if (method == null || method.MethodPointer == 0)
                continue;

            var body = X86Utils.GetMethodBodyAtVirtAddressNew(method.MethodPointer, false, _appContext);

            foreach (var target in FindWriteBarrierCalls(body).Distinct())
                votes[target] = (votes.TryGetValue(target, out var count) ? count : 0) + 1;
        }

        var best = 0ul;
        var bestVotes = 0;

        foreach (var vote in votes)
        {
            if (vote.Value <= bestVotes)
                continue;

            best = vote.Key;
            bestVotes = vote.Value;
        }

        if (best == 0)
        {
            Logger.VerboseNewline("Not found. Write barriers disabled?");
            return 0;
        }

        Logger.VerboseNewline($"Found at 0x{best:X} (found in {bestVotes} of {WriteBarrierAnchors.Length} checked methods)");

        return best;
    }

    /// <summary>
    /// Returns the target of every call in <paramref name="body"/> which is preceded by both a 64-bit store
    /// into some slot and an <c>lea rcx</c> of that same slot - that is, Il2CppCodeGenWriteBarrier(&amp;slot, value)
    /// immediately following the store it guards. The two setup instructions appear in either order.
    /// </summary>
    private static IEnumerable<ulong> FindWriteBarrierCalls(InstructionList body)
    {
        const int window = 6;

        for (var i = 0; i < body.Count; i++)
        {
            var call = body[i];

            if (call.Mnemonic != Mnemonic.Call || call.Op0Kind != OpKind.NearBranch64)
                continue;

            if (IsPrecededByGuardedStore(body, i, window))
                yield return call.NearBranchTarget;
        }
    }

    private static bool IsPrecededByGuardedStore(InstructionList body, int callIndex, int window)
    {
        var start = callIndex - window < 0 ? 0 : callIndex - window;

        for (var i = start; i < callIndex; i++)
        {
            var lea = body[i];

            if (lea.Mnemonic != Mnemonic.Lea || lea.Op0Register != Register.RCX || lea.MemoryBase == Register.None)
                continue;

            for (var j = start; j < callIndex; j++)
            {
                var store = body[j];

                if (store.Mnemonic != Mnemonic.Mov || store.Op0Kind != OpKind.Memory || store.Op1Kind != OpKind.Register)
                    continue;

                if (store.MemorySize is not (MemorySize.UInt64 or MemorySize.Int64))
                    continue;

                if (store.MemoryBase == lea.MemoryBase && store.MemoryIndex == lea.MemoryIndex
                    && store.MemoryDisplacement64 == lea.MemoryDisplacement64)
                    return true;
            }
        }

        return false;
    }

    protected override ulong FindFunctionThisIsAThunkOf(ulong thunkPtr, bool prioritiseCall = false)
    {
        var instructions = X86Utils.GetMethodBodyAtVirtAddressNew(thunkPtr, true, _appContext);

        var target = prioritiseCall ? Mnemonic.Call : Mnemonic.Jmp;
        var matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);

        if (matchingCall.Mnemonic == Mnemonic.INVALID)
        {
            target = target == Mnemonic.Call ? Mnemonic.Jmp : Mnemonic.Call;
            matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);
        }

        return matchingCall.Mnemonic != Mnemonic.INVALID ? matchingCall.NearBranchTarget : 0;
    }
    
    protected override ulong FindFirstCallTargetInMethod(ulong methodVa)
    {
        var disasm = X86Utils.GetMethodBodyAtVirtAddressNew(methodVa, false, _appContext);
        return disasm.FirstOrDefault(i => i.Mnemonic == Mnemonic.Call).NearBranchTarget;
    }

    protected override int GetCallerCount(ulong toWhere)
    {
        //Disassemble .text
        var allInstructions = DisassembleTextSection();

        //Find all jumps to the target address
        return allInstructions.Count(i => i.Mnemonic == Mnemonic.Jmp || i.Mnemonic == Mnemonic.Call && i.NearBranchTarget == toWhere);
    }
}
