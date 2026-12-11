using System;
using System.Collections.Generic;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils.AsmResolver;
using LibCpp2IL;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Tunables for the <c>dll_il_recovery</c> pipeline. Kept in one place so the CLI, the Core API and
/// tests set them through a single surface.
/// </summary>
public static class IlRecoveryOptions
{
    /// <summary>
    /// Bodies over this size were skipped outright by the upstream hard 30 KB cap, which leaves whole
    /// UI / gameplay methods as stubs. Raising it only costs analysis time. -1 disables the cap.
    /// </summary>
    public static int MaxMethodSizeBytes = 500_000;

    /// <summary>
    /// The stack-size fixpoint overwrote a merge block's incoming size whenever a predecessor disagreed,
    /// then walked on and re-propagated it, so any loop through that merge never settled (methods died with
    /// "Stack state not settling" no matter how high the cap went). Keeping the first value makes the walk
    /// terminate; the conflict is reported as a method warning.
    /// </summary>
    public static bool KeepFirstMergeState = true;

    /// <summary>
    /// Give-up threshold of the block-stack fixpoint (upstream 500 000 blocks visited).
    /// -1 disables the cap.
    /// </summary>
    public static int MaxBlockVisitCount = 5_000_000;

    /// <summary>
    /// IL2CPP keeps references and structs in size-typed locals/registers, so a local whose inferred
    /// type came out as int/pointer gets retyped to the type its use sites demand (call arguments,
    /// field owners, returns). Cuts the “Expected Obj, but got I4/I” stack mismatches in the output.
    /// </summary>
    public static bool RetypeLocalsFromUseSites = true;

    /// <summary>
    /// A load through a size-typed local is a pointer dereference in IL2CPP terms: emit
    /// <c>ldind.ref</c> / <c>ldobj T</c> when the use site demands a type.
    /// </summary>
    public static bool DereferencePointerLoads = true;

    /// <summary>
    /// Let AsmResolver compute MaxStack on build, which validates the stack map. Off by default:
    /// ISIL→CIL stack imbalance survives in some methods and the build then throws.
    /// </summary>
    public static bool ComputeMaxStack = true;

    /// <summary>
    /// ldfld/stfld and instance calls on a struct need the address of the owner, not a copy of it. Cpp2IL
    /// loses the address-of on the ISIL side, so the generator emitted a plain ldloc: the validator then
    /// reports "Expected native int or pointer, but got VT" for every such field write and struct call.
    /// </summary>
    public static bool StructOwnerAddresses = true;

    /// <summary>
    /// Locals the type analysis could not resolve are declared as <c>object</c>, and IL2CPP code puts
    /// numbers and structs in those slots and reads them back for arithmetic. That is what decompilers
    /// answer "Expected Obj, but got I4" and "Unknown result type" for: box on the store, unbox.any /
    /// castclass on the load.
    /// </summary>
    public static bool InsertPlaceholderConversions = true;

    /// <summary>
    /// Also treat locals the type analysis resolved to exactly <c>System.Object</c> as placeholder slots.
    /// Measured neutral on a Unity 6 x64 corpus (type-mismatch comments 25 200 → 25 205 on the A/B subset),
    /// and a bridge into a genuinely object-typed slot is a fabricated cast, so this stays off by default.
    /// </summary>
    public static bool TreatObjectAsPlaceholder = false;

    /// <summary>
    /// Also retype size-typed locals to value types. Off by default: a local initialized from a constant
    /// zero becomes e.g. <c>DateTime x = (DateTime)0;</c>, which is worse than the int it replaces.
    /// </summary>
    public static bool RetypeToValueTypes = false;
}

/// <summary>
/// Type-shape predicates shared by the recovery passes.
/// </summary>
public static class IlRecoveryTypes
{
    /// <summary>
    /// True when the type only carries a size (native int, integer, pointer), which is what IL2CPP
    /// hands to a register-typed value - i.e. a guess, not a managed type.
    /// </summary>
    public static bool IsSizeTyped(TypeAnalysisContext? type) =>
        type is not null
        && (type is PointerTypeAnalysisContext
            || type.FullName is "System.IntPtr" or "System.UIntPtr"
            or "System.Int32" or "System.UInt32"
            or "System.Int64" or "System.UInt64"
            or "System.Int16" or "System.UInt16"
            or "System.Byte" or "System.SByte");

    /// <summary>
    /// True when the type can be carried by a CLR local / stack slot directly.
    /// </summary>
    public static bool IsIlLocalType(TypeAnalysisContext? type) =>
        type is not null
        && type.FullName != "System.Void"
        && type is not ByRefTypeAnalysisContext
        && type is not PinnedTypeAnalysisContext
        && type is not CustomModifierTypeAnalysisContext
        && !IsSizeTyped(type);

    /// <summary>
    /// Combine two demands for one local: keep the shared type, else the more derived one, else object.
    /// </summary>
    public static TypeAnalysisContext Merge(TypeAnalysisContext a, TypeAnalysisContext b)
    {
        if (Equals(a, b))
            return a;

        var systemTypes = a.AppContext.SystemTypes;

        if (a.IsValueType != b.IsValueType)
            return systemTypes.SystemObjectType;

        if (DerivesFrom(a, b))
            return a;
        if (DerivesFrom(b, a))
            return b;

        return systemTypes.SystemObjectType;
    }

    private static bool DerivesFrom(TypeAnalysisContext type, TypeAnalysisContext candidate)
    {
        var current = type.BaseType;

        for (var depth = 0; depth < 32 && current != null; depth++)
        {
            if (Equals(current, candidate))
                return true;

            current = current.BaseType;
        }

        return false;
    }
}

/// <summary>
/// Retypes size-typed (int / pointer) ISIL locals to the managed type their use sites demand, and keeps
/// the matching CIL local signature in sync. Locals with any arithmetic, index, address-of, array or
/// memory use keep their size type, so the pass never turns a real integer into a reference.
/// </summary>
public sealed class LocalRetyper(MethodAnalysisContext method)
{
    private readonly HashSet<LocalVariable> _sizeOnlyLocals = CollectSizeOnlyLocals(method);
    private readonly Dictionary<LocalVariable, TypeAnalysisContext> _demanded = [];
    private Dictionary<LocalVariable, CilLocalVariable>? _locals;

    /// <summary>The ISIL→CIL local map, available once the generator has built it.</summary>
    public void BindLocals(Dictionary<LocalVariable, CilLocalVariable> locals) => _locals = locals;

    /// <summary>Core library types, so the generator can push a placeholder of the right shape.</summary>
    public SystemTypesContext SystemTypes => method.AppContext.SystemTypes;

    /// <summary>The parsed image, so the generator can say what a constant address actually holds.</summary>
    public Il2CppBinary Binary => method.AppContext.Binary;

    /// <summary>The application context, for the metadata tables the generator's diagnostics ask about.</summary>
    public Model.Contexts.ApplicationAnalysisContext AppContext => method.AppContext;

    /// <summary>
    /// Called at every use site that carries a managed type, with the operand loaded there.
    /// </summary>
    public void Apply(LocalVariable? local, TypeAnalysisContext? demandedType)
    {
        if (local is null || demandedType is null)
            return;

        if (!IlRecoveryOptions.RetypeLocalsFromUseSites)
            return;

        // ldarg.0 / ldarg take their type from the signature, so retyping the local changes nothing
        if (local.IsThis)
            return;
        if (_sizeOnlyLocals.Contains(local))
            return;

        // Only size-typed locals are guesses; a local already typed as e.g. a struct stays as it is.
        // Untyped locals are not retyped here: they reach the generator as memory bases, where no use
        // site hint exists, and that measured as a no-op on a Unity 6 x64 corpus.
        if (!IlRecoveryTypes.IsSizeTyped(local.Type))
            return;

        if (!IlRecoveryTypes.IsIlLocalType(demandedType))
            return;

        if (demandedType.IsValueType && !IlRecoveryOptions.RetypeToValueTypes)
            return;

        var merged = _demanded.TryGetValue(local, out var existing)
            ? IlRecoveryTypes.Merge(existing, demandedType)
            : demandedType;

        TypeSignature signature;

        try
        {
            signature = merged.ToTypeSignature();
        }
        catch (Exception)
        {
            // No managed counterpart for the type: leave the local exactly as analysis typed it
            return;
        }

        _demanded[local] = merged;
        local.Type = merged;

        if (_locals is not null && _locals.TryGetValue(local, out var cilLocal))
            cilLocal.VariableType = signature;
    }

    /// <summary>
    /// Conversions to emit when a value is stored into / loaded from a slot the analysis left untyped.
    /// Both are no-ops for typed slots, so they never touch code whose types were resolved.
    /// </summary>
    public void EmitStoreBridge(LocalVariable local, TypeAnalysisContext? storedType, ModuleDefinition module,
        CilInstructionCollection instructions)
    {
        if (!IlRecoveryOptions.InsertPlaceholderConversions || storedType is null)
            return;

        // Only the untyped slots (declared object) need a bridge; a typed slot knows what it holds
        if (!IsPlaceholderSlot(local))
            return;

        if (!storedType.IsValueType || storedType.FullName == "System.Void")
            return;

        if (ImportTarget(storedType, module) is not { } boxedType)
            return;

        instructions.Add(new CilInstruction(CilOpCodes.Box, boxedType));
    }

    public void EmitLoadBridge(LocalVariable local, TypeAnalysisContext? demandedType, ModuleDefinition module,
        CilInstructionCollection instructions)
    {
        if (!IlRecoveryOptions.InsertPlaceholderConversions || demandedType is null)
            return;

        if (!IsPlaceholderSlot(local))
            return;

        // The load bridge takes a value out of the slot, so anything unbox.any / castclass can target is
        // usable here - integers included, which is exactly what arithmetic on those slots demands.
        if (demandedType.FullName == "System.Void" || demandedType is ByRefTypeAnalysisContext)
            return;

        // Numbers and structs live boxed in those slots, so the load has to unbox them back
        if (ImportTarget(demandedType, module) is not { } bridgeType)
            return;

        if (demandedType.IsValueType)
            instructions.Add(new CilInstruction(CilOpCodes.Unbox_Any, bridgeType));
        else if (demandedType.FullName != "System.Object")
            instructions.Add(new CilInstruction(CilOpCodes.Castclass, bridgeType));
    }

    /// <summary>
    /// A slot that stands for "some managed value of unknown shape": nothing resolved (declared object),
    /// or resolved to nothing more specific than object. Never <c>this</c>: its type comes from the signature.
    /// </summary>
    private static bool IsPlaceholderSlot(LocalVariable local) =>
        !local.IsThis
        && (local.Type is null
            || (IlRecoveryOptions.TreatObjectAsPlaceholder && local.Type.FullName == "System.Object"));

    /// <summary>
    /// Managed token for a bridge conversion, or null when the context has no managed counterpart. The
    /// generator's own conversions assume the type was populated, so a bridge that cannot resolve its
    /// type is skipped rather than taking the whole method body down.
    /// </summary>
    private static ITypeDefOrRef? ImportTarget(TypeAnalysisContext type, ModuleDefinition module)
    {
        try
        {
            return type.ToTypeSignature().ToTypeDefOrRef();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static HashSet<LocalVariable> CollectSizeOnlyLocals(MethodAnalysisContext method)
    {
        var blocked = new HashSet<LocalVariable>();

        void MarkInt(IOperand? operand)
        {
            if (operand is LocalVariable local)
                blocked.Add(local);
        }

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            var operands = instruction.Operands;

            switch (instruction.OpCode)
            {
                case OpCode.Add:
                case OpCode.Subtract:
                case OpCode.Multiply:
                case OpCode.Divide:
                case OpCode.Modulo:
                case OpCode.ShiftLeft:
                case OpCode.ShiftRight:
                case OpCode.And:
                case OpCode.Or:
                case OpCode.Xor:
                case OpCode.CheckEqual:
                case OpCode.CheckNotEqual:
                case OpCode.CheckGreater:
                case OpCode.CheckLess:
                case OpCode.CheckGreaterOrEqual:
                case OpCode.CheckLessOrEqual:
                    if (operands.Count >= 3)
                    {
                        MarkInt(operands[0]);
                        MarkInt(operands[1]);
                        MarkInt(operands[2]);
                    }

                    break;

                case OpCode.Not:
                case OpCode.Negate:
                    if (operands.Count >= 2)
                    {
                        MarkInt(operands[0]);
                        MarkInt(operands[1]);
                    }

                    break;

                case OpCode.ConditionalJump:
                    if (operands.Count >= 2)
                        MarkInt(operands[1]);
                    break;

                case OpCode.NewArr:
                    if (operands.Count >= 3)
                        MarkInt(operands[2]);
                    break;

                case OpCode.Move:
                    // A copy into a size-typed local makes the source a size-typed value too
                    if (operands is [LocalVariable { Type: { } destinationType }, var source]
                        && IlRecoveryTypes.IsSizeTyped(destinationType))
                        MarkInt(source);
                    break;

                case OpCode.Phi:
                    if (operands.FirstOrDefault() is LocalVariable { Type: { } phiType }
                        && IlRecoveryTypes.IsSizeTyped(phiType))
                        foreach (var input in operands.Skip(1))
                            MarkInt(input);
                    break;
            }

            foreach (var operand in operands)
                BlockStructuralUse(operand, blocked);
        }

        return blocked;
    }

    private static void BlockStructuralUse(IOperand operand, HashSet<LocalVariable> blocked)
    {
        switch (operand)
        {
            // ldloca / ldelema keep an address; flipping the local's type would move the type to the referent
            case AddressOf addressOf:
                BlockStructuralUse(addressOf.Target, blocked);
                if (addressOf.Target is LocalVariable addressed)
                    blocked.Add(addressed);
                break;

            // ldelem / stelem need an array-typed local, which analysis already provides
            case ArrayAccess arrayAccess:
                blocked.Add(arrayAccess.Array);
                BlockStructuralUse(arrayAccess.Index, blocked);
                break;

            case ArrayLength arrayLength:
                blocked.Add(arrayLength.Array);
                break;

            // Loads and stores through a pointer are emitted from the pointer type, not retyped
            case MemoryOperand memory:
                if (memory.Base is LocalVariable baseLocal)
                    blocked.Add(baseLocal);
                if (memory.Index is LocalVariable indexLocal)
                    blocked.Add(indexLocal);
                break;
        }
    }
}
