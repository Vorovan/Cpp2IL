using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL;
using Cpp2IL.Core.Utils;
using Cpp2IL.Core.Utils.AsmResolver;

namespace Cpp2IL.Core;

public static class IlGenerator
{
    private const string HelpersNamespace = "Cpp2ILInjected";
    private const string HelpersTypeName = "Cpp2ILHelpers";
    private const string NoteIssueMethodName = "NoteDecompilerIssue";

    public static void InjectHelpersType(ApplicationAnalysisContext appContext)
    {
        var helpersType = appContext.InjectTypeIntoAllAssemblies(
            HelpersNamespace,
            HelpersTypeName,
            null,
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);

        helpersType.InjectMethodToAllAssemblies(
            NoteIssueMethodName,
            appContext.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            [appContext.SystemTypes.SystemStringType]);
    }

    public static void GenerateIl(MethodAnalysisContext context, MethodDefinition definition)
    {
        var assembly = context.DeclaringType!.DeclaringAssembly;
        var module = definition.DeclaringModule!;
        var factory = module.CorLibTypeFactory;

        var noteIssueContext = assembly
            .GetTypeByFullName($"{HelpersNamespace}.{HelpersTypeName}")?.Methods.FirstOrDefault(m => m.Name == NoteIssueMethodName);

        var writeLine = noteIssueContext != null
            ? noteIssueContext.ToMethodDescriptor()
            : factory.CorLibScope
                .CreateTypeReference("System", "Console")
                .CreateMemberReference("WriteLine", MethodSignature.CreateStatic(factory.Void, [factory.String]));

        // Change branch targets to instructions
        foreach (var instruction in context.ControlFlowGraph!.Blocks.SelectMany(block => block.Instructions))
        {
            if (instruction.Operands.Count > 0 && instruction.Operands[0] is Block target)
            {
                if (target.Instructions.Count > 0)
                    instruction.SetOperand(0, target.Instructions[0]);
            }
        }

        var body = new CilMethodBody()
        {
            InitializeLocals = true, // Without this ILSpy does: CompilerServices.Unsafe.SkipInit(out object obj);
            // The ISIL→CIL stack survives imbalance in some methods, so build-time computation would throw.
            // MaxStack is computed by MaxStackFixer at the end of this method instead.
            ComputeMaxStackOnBuild = false
        };

        definition.CilMethodBody = body;

        // Make sure context.Locals actually has all locals
        var existingLocals = new HashSet<LocalVariable>(context.Locals);
        var addLocalState = (existingLocals, context.Locals);
        foreach (var block in context.ControlFlowGraph.Blocks)
        {
            var blockInstructions = block.Instructions;
            for (var i = 0; i < blockInstructions.Count; i++)
            {
                blockInstructions[i].ForEachAllLocal(addLocalState, static (local, s) =>
                {
                    if (s.existingLocals.Add(local))
                        s.Locals.Add(local);
                });
            }
        }

        var retyper = new LocalRetyper(context);

        // Map ISIL locals to IL
        Dictionary<LocalVariable, CilLocalVariable> locals = [];
        foreach (var local in context.Locals)
        {
            TypeSignature ilType;

            // Use object if type couldn't be determined, or if it's void, which no locals sig can hold
            if (local.Type != null && local.Type != context.AppContext.SystemTypes.SystemVoidType)
                ilType = local.Type.ToTypeSignature();
            else
                ilType = module.CorLibTypeFactory.Object;

            var ilLocal = new CilLocalVariable(ilType);
            body.LocalVariables.Add(ilLocal);
            locals.Add(local, ilLocal);
        }

        // From here on, use sites may retype a size-typed local and keep its CIL signature in sync
        retyper.BindLocals(locals);

        /* foreach (var instruction in context.ControlFlowGraph!.Instructions)
        {
            body.Instructions.Add(CilOpCodes.Ldstr, instruction.ToString());
            body.Instructions.Add(CilOpCodes.Call, _importer!.ImportMethod(_writeLine!));
        }
        body.Instructions.Add(CilOpCodes.Ldstr, "-------------------------------------------------------------------------");
        body.Instructions.Add(CilOpCodes.Call, _importer!.ImportMethod(_writeLine!)); */

        // Generate IL
        Dictionary<Instruction, List<CilInstruction>> instructionMap = [];
        Dictionary<Block, CilInstruction> blockEntryMap = [];
        List<(CilInstruction BranchInstruction, Block TargetBlock)> pendingBlockBranchFixups = [];

        foreach (var block in context.ControlFlowGraph!.Blocks)
        {
            if (block == context.ControlFlowGraph.EntryBlock || block == context.ControlFlowGraph.ExitBlock)
                continue;

            if (block.Instructions.Count == 0)
                continue;

            foreach (var instruction in block.Instructions)
            {
                var generated = GenerateInstructions(instruction, context, definition, locals, writeLine, retyper);
                instructionMap.Add(instruction, generated);

                if (!blockEntryMap.ContainsKey(block) && generated.Count > 0)
                    blockEntryMap[block] = generated[0];
            }

            var lastInstruction = block.Instructions.Last();
            
            if (lastInstruction.OpCode == OpCode.ConditionalJump)
            {
                var trueTarget = TryResolveJumpTargetBlock(lastInstruction, context.ControlFlowGraph);
                var falseSuccessor = block.Successors.FirstOrDefault(s => s != trueTarget && s != context.ControlFlowGraph.ExitBlock)
                    ?? (trueTarget != null && trueTarget != context.ControlFlowGraph.ExitBlock && block.Successors.Contains(trueTarget) ? trueTarget : null);
                if (falseSuccessor == null) continue;
                var bridge = new CilInstruction(CilOpCodes.Br, new CilInstructionLabel());
                definition.CilMethodBody!.Instructions.Add(bridge);
                pendingBlockBranchFixups.Add((bridge, falseSuccessor));
            }

            else if (lastInstruction.OpCode != OpCode.Jump && lastInstruction.OpCode != OpCode.Return && lastInstruction.OpCode != OpCode.IndirectJump)
            {
                var successor = block.Successors.FirstOrDefault(s => s != context.ControlFlowGraph.ExitBlock);
                if (successor == null) continue;
                var bridge = new CilInstruction(CilOpCodes.Br, new CilInstructionLabel());
                definition.CilMethodBody!.Instructions.Add(bridge);
                pendingBlockBranchFixups.Add((bridge, successor));
            }
        }
        // Set IL branch targets
        foreach (var kvp in instructionMap)
        {
            var instruction = kvp.Key;
            var il = kvp.Value;

            if (instruction.OpCode == OpCode.Jump || instruction.OpCode == OpCode.ConditionalJump)
            {
                var ilBranch = il.First(i => i.OpCode == CilOpCodes.Br || i.OpCode == CilOpCodes.Brtrue);

                if (instruction.Operands[0] is Block targetBlock)
                {
                    context.AddWarning($"Branch target block not in cfg: {instruction} ({targetBlock})");
                    ilBranch.OpCode = CilOpCodes.Nop;
                    ilBranch.Operand = null;
                    continue;
                }

                var target = (Instruction)instruction.Operands[0];

                if (!instructionMap.ContainsKey(target))
                {
                    context.AddWarning($"Branch target not in ISIL to IL map: {instruction} --- {target}");
                    ilBranch.OpCode = CilOpCodes.Nop;
                    ilBranch.Operand = null;
                    continue;
                }

                ilBranch.Operand = new CilInstructionLabel(instructionMap[target][0]);
            }
        }
        
        foreach (var (branchInstruction, targetBlock) in pendingBlockBranchFixups)
        {
            var target = ResolveBlockEntryInstruction(targetBlock, blockEntryMap);
            if (target == null)
            {
                context.AddWarning($"Unable to resolve branch target block: {targetBlock}");
                branchInstruction.OpCode = CilOpCodes.Nop;
                branchInstruction.Operand = null;
                continue;
            }

            branchInstruction.Operand = new CilInstructionLabel(target);
        }

        // Add analysis warnings
        var instructions = body.Instructions;
        foreach (var warning in context.AnalysisWarnings)
        {
            instructions.Add(CilOpCodes.Ldstr, Diagnostic("Warning: " + warning));
            instructions.Add(CilOpCodes.Call, writeLine);
        }

        // MaxStack must not stay 0: decompilers validate every body against it
        if (IlRecoveryOptions.ComputeMaxStack)
            MaxStackFixer.Fix(body);
    }

    // nothing but a return
    private static bool IsEmptyFunction(ApplicationAnalysisContext? appContext, ulong address)
    {
        if (appContext?.InstructionSet is not X86InstructionSet
            || !appContext.Binary.TryMapVirtualAddressToRaw(address, out var raw) || raw <= 0)
            return false;

        var content = appContext.Binary.GetRawBinaryContent();
        // ret, or ret 0 as MSVC writes it for these
        return raw + 2 < content.Length && (content[(int)raw] == 0xC3 || (content[(int)raw] == 0xC2 && content[(int)raw + 1] == 0 && content[(int)raw + 2] == 0));
    }

    // Limit so we don't run into the 16mb limit (see AsmResolver issue #775)
    private static string Diagnostic(string message) 
        => message.Length <= 250 ? message : message[..250] + "…";
    
    private static Block? TryResolveJumpTargetBlock(Instruction jumpInstruction, ISILControlFlowGraph cfg)
    {
        if (jumpInstruction.Operands.Count == 0)
            return null;

        if (jumpInstruction.Operands[0] is Block targetBlock)
            return targetBlock;

        if (jumpInstruction.Operands[0] is Instruction targetInstruction)
            return cfg.FindBlockByInstruction(targetInstruction);

        return null;
    }

    private static CilInstruction? ResolveBlockEntryInstruction(Block block,
        Dictionary<Block, CilInstruction> blockEntryMap, HashSet<Block>? visited = null)
    {
        if (blockEntryMap.TryGetValue(block, out var target))
            return target;

        visited ??= [];
        if (!visited.Add(block))
            return null;

        foreach (var successor in block.Successors)
        {
            var resolved = ResolveBlockEntryInstruction(successor, blockEntryMap, visited);
            if (resolved != null)
                return resolved;
        }
        return null;
    }

    private static List<CilInstruction> GenerateInstructions(Instruction instruction, MethodAnalysisContext context,
        MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine,
        LocalRetyper retyper)
    {
        var body = method.CilMethodBody!;
        var instructions = body.Instructions;
        var currentCount = instructions.Count;
        var startIndex = instructions.Count;

        var module = method.DeclaringModule!;

        switch (instruction.OpCode)
        {
            case OpCode.Invalid:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Invalid instruction: {instruction}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.NotImplemented:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Not implemented instruction: {instruction.Operands[0]}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Interrupt:
            case OpCode.Nop:
                instructions.Add(CilOpCodes.Nop);
                break;

            case OpCode.Move:
                if (instruction.Operands[0] is FieldReference field) // stfld takes instance before value so LoadOperand StoreToOperand doesn't work
                {
                    if (!field.Field.IsStatic)
                        LoadFieldOwner(field.Local, field.Field.DeclaringType, method, locals, retyper, true);

                    LoadOperand(instruction.Operands[1], method, locals, writeLine, field.Field.FieldType, retyper);
                    instructions.Add(field.Field.IsStatic ? CilOpCodes.Stsfld : CilOpCodes.Stfld, field.Field.ToFieldDescriptor());
                    break;
                }

                // stelem needs array and index before the value, so like stfld it can't go through LoadOperand/StoreToOperand.
                // This also lets ILSpy handle it as a proper array initializer
                if (instruction.Operands[0] is ArrayAccess { Array.Type: SzArrayTypeAnalysisContext { ElementType: { } stored } } target)
                {
                    LoadLocal(target.Array, method, locals);
                    LoadOperand(target.Index, method, locals, writeLine);
                    LoadOperand(instruction.Operands[1], method, locals, writeLine, stored, retyper);
                    instructions.Add(CilOpCodes.Stelem, stored.ToTypeSignature().ToTypeDefOrRef());
                    break;
                }

                if (instruction.Operands[0] is MemoryOperand { Index: null, Addend: 0, Scale: 0, Base: LocalVariable { Type: ByRefTypeAnalysisContext { ElementType: { } referent } } byRefTarget })
                {
                    LoadLocal(byRefTarget, method, locals);
                    LoadOperand(instruction.Operands[1], method, locals, writeLine, referent, retyper);
                    instructions.Add(referent.IsValueType
                        ? new CilInstruction(CilOpCodes.Stobj, referent.ToTypeSignature().ToTypeDefOrRef())
                        : new CilInstruction(CilOpCodes.Stind_Ref));
                    break;
                }

                // A member reached through a memory operand is the same again: address first, then the value
                if (instruction.Operands[0] is MemoryOperand member && !IsPlainDereference(member)
                    && TryEmitFieldStore(member, method, locals, retyper, instructions, writeLine,
                        () => LoadOperand(instruction.Operands[1], method, locals, writeLine, DestinationType(member), retyper)))
                    break;

                LoadOperand(instruction.Operands[1], method, locals, writeLine, DestinationType(instruction.Operands[0]), retyper);
                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper, SourceType(instruction.Operands[1], context));
                break;

            case OpCode.NewArr:
                if (instruction.Operands is [_, SzArrayTypeAnalysisContext { ElementType: { } newArrayElement }, { } length])
                {
                    LoadOperand(length, method, locals, writeLine);
                    instructions.Add(CilOpCodes.Newarr, newArrayElement.ToTypeSignature().ToTypeDefOrRef());
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);
                break;

            case OpCode.Newobj:
                // Try and fuse our Newobj + the follow up constructor CallVoid into one IL newobj.
                // If we can't, just fall back to an Ldnull.
                if (FindConstructorCall(context, instruction) is { Operands: [MethodAnalysisContext constructor, _, ..] } constructorCall)
                {
                    // Operands run [ctor, newObject, arguments..., methodInfo], so take only as many as
                    // the constructor declares (i.e. drop methodInfo)
                    var constructorArgs = constructorCall.Operands.Skip(ConstructorReceiverIndex(constructorCall) + 1).Take(constructor.Parameters.Count).ToList();
                    for (var i = 0; i < constructorArgs.Count; i++)
                        LoadOperand(ByValueArgument(constructorArgs[i], constructor.Parameters[i].ParameterType), method, locals, writeLine,
                            constructor.Parameters[i].ParameterType, retyper);

                    instructions.Add(CilOpCodes.Newobj, constructor.ToMethodDescriptor());
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);

                    constructorCall.OpCode = OpCode.Nop;
                    constructorCall.SetOperands();
                }
                else if (instruction.Operands is [_, TypeAnalysisContext allocatedType] && allocatedType.Methods.FirstOrDefault(m => m is { Name: ".ctor", Parameters.Count: 0 }) is { } parameterlessCtor)
                {
                    // Nothing to fuse with, so the allocation was self-contained. The type is still right, so construct it bare.
                    instructions.Add(CilOpCodes.Newobj, parameterlessCtor.ToMethodDescriptor());
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);
                }
                else
                {
                    instructions.Add(CilOpCodes.Ldnull);
                    StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);
                }
                break;

            case OpCode.Box:
                if (instruction.Operands is [_, TypeAnalysisContext boxedType, var boxedValue])
                {
                    // il2cpp_value_box takes the value by address, but IL boxes it by value
                    LoadOperand(boxedValue is AddressOf { Target: LocalVariable byRef } ? byRef : boxedValue, method, locals, writeLine, boxedType, retyper);
                    instructions.Add(CilOpCodes.Box, boxedType.ToTypeSignature().ToTypeDefOrRef());
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);
                break;

            case OpCode.Isinst:
            case OpCode.Castclass:
                // result, class, object
                if (instruction.Operands is [_, var castClass, var castObject])
                {
                    LoadOperand(castObject, method, locals, writeLine, retyper?.SystemTypes.SystemObjectType, retyper);

                    // Without the class there is no cast to write, and the object is what is left
                    if (CastTargetOf(castClass) is { } castTarget && TryGetTypeToken(castTarget) is { } castToken)
                        instructions.Add(instruction.OpCode == OpCode.Isinst ? CilOpCodes.Isinst : CilOpCodes.Castclass, castToken);
                }
                else
                    instructions.Add(CilOpCodes.Ldnull);

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper);
                break;

            case OpCode.Throw:
                if (instruction.Operands is [TypeAnalysisContext exceptionType]
                    && exceptionType.Methods.FirstOrDefault(m => m.Name == ".ctor" && m.Parameters.Count == 0) is { } exceptionCtor)
                    instructions.Add(CilOpCodes.Newobj, exceptionCtor.ToMethodDescriptor());
                else if (instruction.Operands is [LocalVariable or FieldReference])
                    LoadOperand(instruction.Operands[0], method, locals, writeLine); // an already-constructed exception
                else
                    instructions.Add(CilOpCodes.Ldnull);

                instructions.Add(CilOpCodes.Throw);
                break;

            case OpCode.Phi:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Phi opcodes should not exist at this point in decompilation ({instruction})"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Call:
            case OpCode.CallVoid:
                if (instruction.Operands[0] is not MethodAnalysisContext targetMethod)
                {
                    if (instruction.Operands[0] is Immediate targetAddress)
                    {
                        // The linker folds all the empty methods into one, so which was meant cannot be told, but calling
                        // it does nothing either way
                        if (IsEmptyFunction(retyper?.AppContext, targetAddress.UnsignedValue))
                        {
                            // every instruction has to leave something behind for jumps to it to land on
                            instructions.Add(CilOpCodes.Nop);
                            break;
                        }

                        // A target that is a known method pointer still tells the reader what is called, even
                        // when no analysed body sits at that exact address. The lookup is nullable: an address
                        // that is not a method pointer at all has no list, and an extension method on it throws.
                        var callee = retyper?.AppContext.LibCpp2IlContext
                            .GetManagedMethodImplementationsAtAddress(targetAddress.UnsignedValue)
                            is { Count: > 0 } implementations ? implementations[0] : null;

                        // The declaring type's full name, not its simple name: the same type name appears in
                        // several namespaces in this corpus (three separate BitWriter types), and the reader
                        // cannot tell them apart otherwise.
                        var calleeName = callee is { } calleeMethod && calleeMethod.DeclaringType is { } declaringType
                            ? $"{declaringType.FullName}.{calleeMethod.Name}({string.Join(", ", calleeMethod.Parameters.Select(p => p?.ToString() ?? "?"))})"
                            : callee?.GlobalKey;

                        instructions.Add(CilOpCodes.Ldstr, calleeName is not null
                            ? $"Call to {calleeName} at 0x{targetAddress.UnsignedValue:X} (analysed method; this pointer is not the one the analysis recorded)"
                            : $"Method not found @0x{targetAddress.UnsignedValue:X}");
                    }
                    else // Probably key function. Just the target, the full operand dump is huge and blows the 16MB #US heap limit
                        instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Unknown call target operand: {instruction.Operands[0]}"));

                    instructions.Add(CilOpCodes.Call, writeLine);
                    break;
                }

                var importedMethod = targetMethod.ToMethodDescriptor();

                var thisParamIndex = instruction.OpCode == OpCode.Call ? 2 : 1;

                if (!targetMethod.IsStatic) // Load 'this' param
                {
                    if ((instruction.Operands.Count - 1) >= thisParamIndex)
                    {
                        var receiver = instruction.Operands[thisParamIndex];

                        // A struct receiver goes in by address; the address-of is already gone in ISIL
                        if (IlRecoveryOptions.StructOwnerAddresses
                            && receiver is LocalVariable receiverLocal
                            && receiverLocal.Type is { IsValueType: true } && targetMethod.DeclaringType?.IsValueType == true)
                            LoadFieldOwner(receiverLocal, null, method, locals, retyper, true);
                        else
                            LoadOperand(receiver, method, locals, writeLine, targetMethod.DeclaringType, retyper);
                    }
                    else
                    {
                        instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Non static method called without 'this' param ({instruction})"));
                        instructions.Add(CilOpCodes.Call, writeLine);
                        instructions.Add(CilOpCodes.Ldnull);
                    }
                }

                // Load normal params
                var callParamIndex = instruction.OpCode == OpCode.Call ? (targetMethod.IsStatic ? 2 : 3) : (targetMethod.IsStatic ? 1 : 2);
                // A call whose target was only identified after lifting still carries the operands the
                // unknown-callee convention gave it, which may be fewer than the method actually takes.
                // The stack still has to match the signature, so anything missing gets a placeholder.
                var availableArgs = instruction.Operands.Count - callParamIndex;
                for (var i = 0; i < targetMethod.Parameters.Count; i++)
                {
                    var parameterType = targetMethod.Parameters[i].ParameterType;

                    if (i < availableArgs)
                        LoadOperand(ByValueArgument(instruction.Operands[callParamIndex + i], parameterType), method, locals, writeLine, parameterType, retyper);
                    else
                        PushDefaultOf(parameterType, instructions);
                }

                instructions.Add(CilOpCodes.Call, importedMethod);

                // the lifter's guess at whether the callee returns anything can disagree with the
                // signature we later resolved, so go by the signature and balance the stack
                if (!targetMethod.IsVoid)
                {
                    if (instruction.OpCode == OpCode.Call)
                        StoreToOperand(instruction.Operands[1], method, locals, writeLine, retyper, targetMethod.ReturnType);
                    else
                        instructions.Add(CilOpCodes.Pop);
                }

                break;

            case OpCode.IndirectCall:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Indirect call: {instruction.Operands[0]} (should have been resolved before IL gen)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.Return:
                if (!context.IsVoid)
                {
                    if (instruction.Operands.Count == 1)
                        LoadOperand(instruction.Operands[0], method, locals, writeLine, context.ReturnType, retyper);
                    else
                        instructions.Add(CilOpCodes.Ldnull); // ret still pops a value even if we lost track of it
                }
                instructions.Add(CilOpCodes.Ret);
                break;

            case OpCode.Jump:
                instructions.Add(CilOpCodes.Br, new CilInstructionLabel());
                break;

            case OpCode.ConditionalJump:
                LoadOperand(instruction.Operands[1], method, locals, writeLine);
                instructions.Add(CilOpCodes.Brtrue, new CilInstructionLabel());
                break;

            case OpCode.IndirectJump:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Indirect jump: {instruction.Operands[0]} (should have been resolved before IL gen)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.ShiftStack:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Stack shift: {instruction} (stack analysis should have removed these)"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;

            case OpCode.CheckEqual:
            case OpCode.CheckGreater:
            case OpCode.CheckLess:
            case OpCode.CheckNotEqual:
            case OpCode.CheckGreaterOrEqual:
            case OpCode.CheckLessOrEqual:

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
                // klass pointer read => GetType
                if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                    && TryEmitExactTypeComparison(instruction, context, method, locals, writeLine, retyper))
                    break;

                var (conv1, conv2) = FloatOperandConversions(instruction);
                var isNumericOp = instruction.OpCode is OpCode.Add or OpCode.Subtract or OpCode.Multiply
                    or OpCode.Divide or OpCode.Modulo or OpCode.ShiftLeft or OpCode.ShiftRight
                    or OpCode.And or OpCode.Or or OpCode.Xor;

                // Arithmetic operands carry no type of their own, so the destination type is what the
                // untyped slots have to be unboxed to. Comparisons are left alone: they run on references too.
                var arithmeticType = ArithmeticOperandType(instruction, context);

                if (isNumericOp && instruction.Operands[1] is StringLiteral)
                {
                    instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Invalid numeric operand: {instruction.Operands[1]}"));
                    instructions.Add(CilOpCodes.Call, writeLine);
                    instructions.Add(CilOpCodes.Ldc_I4_0);
                }
                else
                {
                    LoadOperand(instruction.Operands[1], method, locals, writeLine, arithmeticType, retyper);
                    if (conv1 is { } c1)
                        instructions.Add(c1);
                }

                if (isNumericOp && instruction.Operands[2] is StringLiteral)
                {
                    instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Invalid numeric operand: {instruction.Operands[2]}"));
                    instructions.Add(CilOpCodes.Call, writeLine);
                    instructions.Add(CilOpCodes.Ldc_I4_0);
                }
                else
                {
                    LoadOperand(instruction.Operands[2], method, locals, writeLine, arithmeticType, retyper);
                    if (conv2 is { } c2)
                        instructions.Add(c2);
                }

                switch (instruction.OpCode)
                {
                    case OpCode.CheckEqual: instructions.Add(CilOpCodes.Ceq); break;
                    case OpCode.CheckGreater: instructions.Add(CilOpCodes.Cgt); break;
                    case OpCode.CheckLess: instructions.Add(CilOpCodes.Clt); break;

                    // a != b  ==  (a == b) == 0
                    case OpCode.CheckNotEqual:
                        instructions.Add(CilOpCodes.Ceq);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;
                    // a >= b  ==  !(a < b)
                    case OpCode.CheckGreaterOrEqual:
                        instructions.Add(CilOpCodes.Clt);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;
                    // a <= b  ==  !(a > b)
                    case OpCode.CheckLessOrEqual:
                        instructions.Add(CilOpCodes.Cgt);
                        instructions.Add(CilOpCodes.Ldc_I4_0);
                        instructions.Add(CilOpCodes.Ceq);
                        break;

                    case OpCode.Add: instructions.Add(CilOpCodes.Add); break;
                    case OpCode.Subtract: instructions.Add(CilOpCodes.Sub); break;
                    case OpCode.Multiply: instructions.Add(CilOpCodes.Mul); break;
                    case OpCode.Divide: instructions.Add(CilOpCodes.Div); break;
                    case OpCode.Modulo: instructions.Add(CilOpCodes.Rem); break;

                    case OpCode.ShiftLeft: instructions.Add(CilOpCodes.Shl); break;
                    case OpCode.ShiftRight: instructions.Add(CilOpCodes.Shr); break;

                    case OpCode.And: instructions.Add(CilOpCodes.And); break;
                    case OpCode.Or: instructions.Add(CilOpCodes.Or); break;
                    case OpCode.Xor: instructions.Add(CilOpCodes.Xor); break;
                }

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper,
                    IsComparison(instruction.OpCode)
                        ? context.AppContext.SystemTypes.SystemBooleanType
                        // the arithmetic result has the arithmetic type, not the type of an operand slot
                        : arithmeticType);
                break;

            case OpCode.Convert:
                LoadOperand(instruction.Operands[1], method, locals, writeLine, null, retyper);

                // the destination type travels with the instruction, so the generator picks conv.* by it
                var convertTarget = instruction.Operands.Count > 2 ? instruction.Operands[2] as TypeAnalysisContext : null;

                instructions.Add(convertTarget?.FullName switch
                {
                    "System.Double" => CilOpCodes.Conv_R8,
                    "System.Single" => CilOpCodes.Conv_R4,
                    "System.Int64" => CilOpCodes.Conv_I8,
                    "System.UInt64" => CilOpCodes.Conv_U8,
                    "System.UInt32" => CilOpCodes.Conv_U4,
                    _ => CilOpCodes.Conv_I4,
                });

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper, convertTarget);
                break;

            case OpCode.Not:
            case OpCode.BitwiseNot:
            case OpCode.Negate:
                LoadOperand(instruction.Operands[1], method, locals, writeLine, ArithmeticOperandType(instruction, context), retyper);

                if (instruction.OpCode == OpCode.Negate)
                    instructions.Add(CilOpCodes.Neg);
                else if (instruction.OpCode == OpCode.BitwiseNot)
                    instructions.Add(CilOpCodes.Not);
                else
                {
                    instructions.Add(CilOpCodes.Ldc_I4_0);
                    instructions.Add(CilOpCodes.Ceq);
                }

                StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper, SourceType(instruction.Operands[1], context));
                break;

            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Unknown instruction: {instruction}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                break;
        }

        return instructions.ToList().GetRange(startIndex, instructions.Count - startIndex); // Return added IL
    }
    
    /// <summary>
    /// Type an arithmetic operand has to be: the destination's own type when it is a value type, else a
    /// plain Int32. Only used to bridge slots the type analysis left untyped.
    /// </summary>
    private static TypeAnalysisContext ArithmeticOperandType(Instruction instruction, MethodAnalysisContext context)
    {
        if (instruction.Operands.FirstOrDefault() is LocalVariable { Type: { } destinationType } && destinationType.IsValueType)
            return destinationType;

        foreach (var operand in instruction.Operands.Skip(1))
            if (operand is LocalVariable { Type: { } operandType } && operandType.IsValueType && !IlRecoveryTypes.IsSizeTyped(operandType))
                return operandType;

        return context.AppContext.SystemTypes.SystemInt32Type;
    }

    private static int ConstructorReceiverIndex(Instruction constructorCall) => constructorCall.OpCode == OpCode.CallVoid ? 1 : 2;

    private static Instruction? FindConstructorCall(MethodAnalysisContext context, Instruction newobj)
    {
        var newObject = newobj.Operands[0];
        var blocks = context.ControlFlowGraph!.Blocks;
        var foundNewobj = false;

        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = blocks[b].Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var candidate = instructions[i];
                if (!foundNewobj)
                {
                    if (ReferenceEquals(candidate, newobj))
                        foundNewobj = true;
                    continue;
                }

                if (candidate is not { OpCode: OpCode.Call or OpCode.CallVoid, Operands: [MethodAnalysisContext { Name: ".ctor" }, ..] })
                    continue;

                var receiver = ConstructorReceiverIndex(candidate);

                if (candidate.Operands.Count > receiver && ReferenceEquals(candidate.Operands[receiver], newObject))
                    return candidate;
            }
        }

        return null;
    }

    private static (CilOpCode? Left, CilOpCode? Right) FloatOperandConversions(Instruction instruction)
    {
        if (instruction.Operands.Count < 3)
            return (null, null);

        if (FloatArithmeticConversion(instruction) is { } arithmeticConversion)
            return (arithmeticConversion, arithmeticConversion);

        if (instruction.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater
            or OpCode.CheckGreaterOrEqual or OpCode.CheckLess or OpCode.CheckLessOrEqual))
            return (null, null);

        var left = instruction.Operands[1];
        var right = instruction.Operands[2];
        var leftFloat = FloatConversionOf(left);
        var rightFloat = FloatConversionOf(right);

        if ((leftFloat == null) == (rightFloat == null))
            return (null, null);

        return leftFloat != null
            ? (null, IntToFloatConversion(right, leftFloat.Value))
            : (IntToFloatConversion(left, rightFloat!.Value), null);
    }

    private static TypeAnalysisContext? OperandType(IOperand operand) => operand switch
    {
        LocalVariable local => local.Type,
        FieldReference field => field.Field.FieldType,
        ArrayAccess { Array.Type: SzArrayTypeAnalysisContext array } => array.ElementType,
        _ => null,
    };

    private static CilOpCode? FloatConversionOf(IOperand operand) => operand switch
    {
        FloatLiteral => CilOpCodes.Conv_R4,
        DoubleLiteral => CilOpCodes.Conv_R8,
        _ => OperandType(operand)?.FullName switch
        {
            "System.Single" => CilOpCodes.Conv_R4,
            "System.Double" => CilOpCodes.Conv_R8,
            _ => null,
        }
    };

    private static CilOpCode? IntToFloatConversion(IOperand operand, CilOpCode floatConversion)
    {
        if (operand is Immediate or ArrayLength)
            return floatConversion;

        return OperandType(operand)?.FullName switch
        {
            "System.SByte" or "System.Int16" or "System.Int32" or "System.Int64" or "System.IntPtr" => floatConversion,
            "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64" or "System.UIntPtr" or "System.Char" => CilOpCodes.Conv_R_Un,
            _ => null,
        };
    }

    private static CilOpCode? FloatArithmeticConversion(Instruction instruction)
    {
        if (instruction.OpCode is not (OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo))
            return null;

        return (instruction.Operands[0] as LocalVariable)?.Type?.FullName switch
        {
            "System.Single" => CilOpCodes.Conv_R4,
            "System.Double" => CilOpCodes.Conv_R8,
            _ => null,
        };
    }

    private static bool IsThirtyTwoBitInteger(TypeAnalysisContext type) =>
        type.FullName is "System.Int32" or "System.UInt32" || type.IsEnumType && TypeSizes.ScalarSize(type) == 4;

    /// <summary>
    /// A struct too wide for a register goes to a callee by the address of a copy in the Windows x64 convention, while
    /// the IL passes the value itself. So the address of a local that holds the very struct the parameter takes stands
    /// for the local. This is for arguments only: the receiver of a struct's method really is the address, and any other
    /// address, of a local of another type, has no value to stand for.
    /// </summary>
    private static IOperand ByValueArgument(IOperand argument, TypeAnalysisContext parameterType) =>
        argument is AddressOf { Target: LocalVariable { IsThis: false, Type: { IsValueType: true } held } passed }
        && parameterType is { IsValueType: true, IsEnumType: false }
        && (ReferenceEquals(held, parameterType) || held.FullName == parameterType.FullName)
            ? passed
            : argument;

    /// <summary>
    /// The type a cast is to, from the class operand of an Isinst or Castclass: either the type itself or the runtime class
    /// that stands for it. Null where it is a class that was not worked out, such as one read out of the generic context.
    /// </summary>
    private static TypeAnalysisContext? CastTargetOf(IOperand classOperand)
    {
        var type = LocalVariables.InstantiatedType(classOperand);

        return type is RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext ? null : type;
    }

    private static ITypeDefOrRef? TryGetTypeToken(TypeAnalysisContext type)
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

    private static void LoadOperand(IOperand operand, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine,
        TypeAnalysisContext? expectedType = null, LocalRetyper? retyper = null)
    {
        var instructions = method.CilMethodBody!.Instructions;

        var module = method.DeclaringModule!;

        // A value we cannot model still has to land on the stack with the type the consumer wants
        void PushUnknownPlaceholder(TypeAnalysisContext? preferred)
        {
            var type = preferred ?? retyper?.SystemTypes.SystemIntPtrType;

            if (type is null)
            {
                instructions.Add(CilOpCodes.Ldc_I4_0);
                instructions.Add(CilOpCodes.Conv_I);
                return;
            }

            PushDefaultOf(type, instructions);
        }

        // A null reference reaches us as an integer zero, which would otherwise be emitted as a literal 0
        // and read back as a cast from a number.
        if (expectedType is { IsValueType: false } && IsZeroConstant(operand))
        {
            instructions.Add(CilOpCodes.Ldnull);
            return;
        }

        if (expectedType is { } zeroed && IsZeroConstant(operand) && HasNoConstantDefault(zeroed))
        {
            PushDefaultOf(zeroed, instructions);
            return;
        }

        if (operand is Immediate constant && expectedType?.FullName is "System.Single" or "System.Double")
        {
            if (expectedType.FullName == "System.Single")
                instructions.Add(CilOpCodes.Ldc_R4, SingleOf(constant.Value));
            else
                instructions.Add(CilOpCodes.Ldc_R8, DoubleOf(constant.Value));
            return;
        }

        switch (operand)
        {
            case Immediate { Value: >= int.MinValue and <= int.MaxValue } immediate:
                instructions.Add(CilOpCodes.Ldc_I4, (int)immediate.Value);
                break;
            // a 32-bit pattern read as unsigned (an int field set to -1 shows up as 4294967295) is still a 32-bit value
            case Immediate { Value: > int.MaxValue and <= uint.MaxValue } pattern when expectedType is { } narrow && IsThirtyTwoBitInteger(narrow):
                instructions.Add(CilOpCodes.Ldc_I4, unchecked((int)pattern.Value));
                break;
            case Immediate immediate:
                instructions.Add(CilOpCodes.Ldc_I8, immediate.Value);
                break;
            case FloatLiteral f:
                instructions.Add(CilOpCodes.Ldc_R4, f.Value);
                break;
            case DoubleLiteral d:
                instructions.Add(CilOpCodes.Ldc_R8, d.Value);
                break;
            case StringLiteral s:
                instructions.Add(CilOpCodes.Ldstr, s.Value);
                break;
            case LocalVariable local:
                // A local that only ever shows up in typed positions is a reference/struct, not a number
                retyper?.Apply(local, expectedType);

                if (expectedType is { } wanted && TryLoadFirstMember(local, wanted, method, locals))
                    break;

                LoadLocal(local, method, locals);
                retyper?.EmitLoadBridge(local, expectedType, module, instructions);
                break;
            case ArrayLength arrayLength:
                LoadLocal(arrayLength.Array, method, locals);
                instructions.Add(CilOpCodes.Ldlen);
                instructions.Add(CilOpCodes.Conv_I4);
                break;
            case AddressOf { Target: LocalVariable addressed }:
                instructions.Add(CilOpCodes.Ldloca, locals[addressed]);
                break;
            case AddressOf { Target: ArrayAccess elementAddress }:
            {
                var addressedElement = GetArrayElementType(elementAddress.Array, expectedType);

                if (addressedElement == null)
                {
                    instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Array element type unknown: {elementAddress}"));
                    instructions.Add(CilOpCodes.Call, writeLine);
                    LoadLocal(elementAddress.Array, method, locals);
                    break;
                }

                LoadLocal(elementAddress.Array, method, locals);
                LoadOperand(elementAddress.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldelema, addressedElement.ToTypeSignature().ToTypeDefOrRef());
                break;
            }
            case ArrayAccess arrayAccess:
            {
                var loadedElement = GetArrayElementType(arrayAccess.Array, expectedType);

                if (loadedElement == null)
                {
                    instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Array element type unknown: {arrayAccess}"));
                    instructions.Add(CilOpCodes.Call, writeLine);
                    instructions.Add(CilOpCodes.Ldc_I4_0);
                    break;
                }

                LoadLocal(arrayAccess.Array, method, locals);
                LoadOperand(arrayAccess.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldelem, loadedElement.ToTypeSignature().ToTypeDefOrRef());
                break;
            }
            case FieldReference field:
                if (field.Field.IsStatic)
                {
                    instructions.Add(CilOpCodes.Ldsfld, field.Field.ToFieldDescriptor());
                    break;
                }

                // ldfld wants a managed instance under the field, and the owner local is usually size-typed
                retyper?.Apply(field.Local, field.Field.DeclaringType);
                LoadLocal(field.Local, method, locals);
                instructions.Add(CilOpCodes.Ldfld, field.Field.ToFieldDescriptor());
                break;
            case MemoryOperand memory:
                if (IsPlainDereference(memory) && memory.Base is LocalVariable local2)
                {
                    // [structPtr] read as a single value is the first field of the struct, not the struct
                    if (expectedType is { } demanded && IsFirstFieldValueAccess(local2.Type, demanded, out var firstField))
                    {
                        LoadFieldOwner(local2, firstField.DeclaringType, method, locals, retyper, false);
                        instructions.Add(CilOpCodes.Ldfld, firstField.ToFieldDescriptor());
                        break;
                    }

                    LoadLocal(local2, method, locals);

                    // A load through a managed pointer (byref) dereferences it to yield the referent.
                    if (local2.Type is ByRefTypeAnalysisContext { ElementType: { } referent })
                    {
                        instructions.Add(referent.IsValueType
                            ? new CilInstruction(CilOpCodes.Ldobj, referent.ToTypeSignature().ToTypeDefOrRef())
                            : new CilInstruction(CilOpCodes.Ldind_Ref));
                        break;
                    }

                    // il2cpp keeps references (and struct pointers) in size-typed locals, so a load through
                    // one is a dereference. The use site is what says which type comes out of it.
                    if (IlRecoveryOptions.DereferencePointerLoads
                        && expectedType is { } dereferenced && IlRecoveryTypes.IsSizeTyped(local2.Type)
                        && IlRecoveryTypes.IsIlLocalType(dereferenced))
                        instructions.Add(dereferenced.IsValueType
                            ? new CilInstruction(CilOpCodes.Ldobj, dereferenced.ToTypeSignature().ToTypeDefOrRef())
                            : new CilInstruction(CilOpCodes.Ldind_Ref));
                    break;
                }
                // [byref/object + constant offset] is a field access, same as on the store side
                if (TryEmitFieldLoad(memory, method, locals, retyper, instructions, expectedType, writeLine))
                    break;

                instructions.Add(CilOpCodes.Ldstr, Diagnostic(DescribeMemoryAccess(memory, false, retyper, expectedType)));
                instructions.Add(CilOpCodes.Call, writeLine);
                PushUnknownPlaceholder(expectedType);
                break;
            case RuntimeMethodInfoAnalysisContext runtimeMethod:
                // A delegate constructor takes its target as a native pointer, which is exactly ldftn.
                if (expectedType?.FullName == "System.IntPtr")
                {
                    instructions.Add(CilOpCodes.Ldftn, runtimeMethod.RepresentedMethod.ToMethodDescriptor());
                    break;
                }

                //Not fully implemented, these basically shouldn't actually ever exist in the final IL.
                PushUnknownPlaceholder(expectedType);
                break;
            case RuntimeFieldInfoAnalysisContext runtimeField:
                // fieldof(F), e.g. the handle InitializeArray takes.
                if (expectedType?.FullName == "System.RuntimeFieldHandle")
                {
                    instructions.Add(CilOpCodes.Ldtoken, runtimeField.RepresentedField.ToFieldDescriptor());
                    break;
                }

                PushUnknownPlaceholder(expectedType);
                break;
            case RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                or MethodRgctxTableTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext:
                PushUnknownPlaceholder(expectedType);
                break;
            case TypeAnalysisContext type:
                //typeof(T)
                var corLibScope = module.CorLibTypeFactory.CorLibScope;
                var typeFromHandle = corLibScope
                    .CreateTypeReference("System", "Type")
                    .CreateMemberReference("GetTypeFromHandle", MethodSignature.CreateStatic(
                        corLibScope.CreateTypeReference("System", "Type").ToTypeSignature(false),
                        [corLibScope.CreateTypeReference("System", "RuntimeTypeHandle").ToTypeSignature(true)]));

                instructions.Add(CilOpCodes.Ldtoken, type.ToTypeSignature().ToTypeDefOrRef());
                instructions.Add(CilOpCodes.Call, typeFromHandle);
                break;
            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic("Unknown operand: " + operand));
                instructions.Add(CilOpCodes.Call, writeLine);
                instructions.Add(CilOpCodes.Ldnull);
                break;
        }
    }
    
    private static bool TryEmitExactTypeComparison(Instruction instruction, MethodAnalysisContext context,
        MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine,
        LocalRetyper retyper)
    {
        var left = instruction.Operands[1];
        var right = instruction.Operands[2];

        IOperand typeOperand;
        LocalVariable objLocal;

        if (left is TypeAnalysisContext && IsKlassPointerLoad(right, out var rightLocal))
            (typeOperand, objLocal) = (left, rightLocal);
        else if (right is TypeAnalysisContext && IsKlassPointerLoad(left, out var leftLocal))
            (typeOperand, objLocal) = (right, leftLocal);
        else
            return false;

        var module = method.DeclaringModule!;
        var instructions = method.CilMethodBody!.Instructions;

        var getType = module.CorLibTypeFactory.CorLibScope
            .CreateTypeReference("System", "Object")
            .CreateMemberReference("GetType", MethodSignature.CreateInstance(
                module.CorLibTypeFactory.CorLibScope.CreateTypeReference("System", "Type").ToTypeSignature(false)));

        LoadLocal(objLocal, method, locals);
        instructions.Add(CilOpCodes.Callvirt, getType);
        LoadOperand(typeOperand, method, locals, writeLine); // emits typeof(T)
        instructions.Add(CilOpCodes.Ceq);

        if (instruction.OpCode == OpCode.CheckNotEqual)
        {
            instructions.Add(CilOpCodes.Ldc_I4_0);
            instructions.Add(CilOpCodes.Ceq);
        }

        StoreToOperand(instruction.Operands[0], method, locals, writeLine, retyper,
            context.AppContext.SystemTypes.SystemBooleanType);
        return true;
    }
    
    private static bool IsKlassPointerLoad(IOperand operand, out LocalVariable local)
    {
        if (operand is MemoryOperand { Index: null, Addend: 0, Scale: 0, Base: LocalVariable { Type.IsValueType: false } baseLocal })
        {
            local = baseLocal;
            return true;
        }

        local = null!;
        return false;
    }

    private static void PushDefaultOf(TypeAnalysisContext type, CilInstructionCollection instructions)
    {
        //TODO Remove this, we should be handling arguments correctly in ISIL resolution, this is a hack to emit balanced stacks.
        //TODO At the *very* least we should emit a console.writeline saying that we did this.
        if (!type.IsValueType)
        {
            instructions.Add(CilOpCodes.Ldnull);
            return;
        }

        // a number on the stack would not do for a struct: clear one in a local and load that
        if (HasNoConstantDefault(type))
        {
            var signature = type.ToTypeSignature();
            var cleared = new CilLocalVariable(signature);
            instructions.Owner.LocalVariables.Add(cleared);
            instructions.Add(CilOpCodes.Ldloca, cleared);
            instructions.Add(CilOpCodes.Initobj, signature.ToTypeDefOrRef());
            instructions.Add(CilOpCodes.Ldloc, cleared);
            return;
        }

        switch (type.FullName)
        {
            case "System.Single": instructions.Add(CilOpCodes.Ldc_R4, 0f); break;
            case "System.Double": instructions.Add(CilOpCodes.Ldc_R8, 0d); break;
            case "System.Int64" or "System.UInt64": instructions.Add(CilOpCodes.Ldc_I8, 0L); break;
            case "System.IntPtr" or "System.UIntPtr": instructions.Add(CilOpCodes.Ldc_I4_0); instructions.Add(CilOpCodes.Conv_I); break;
            default: instructions.Add(CilOpCodes.Ldc_I4_0); break;
        }
    }

    /// <summary>
    /// Element type of an array local, falling back to the type the use site demands (a byref hint is
    /// the address of the element). Null means the array never got a usable type.
    /// </summary>
    private static TypeAnalysisContext? GetArrayElementType(LocalVariable array, TypeAnalysisContext? expectedType)
    {
        var hint = expectedType switch
        {
            ByRefTypeAnalysisContext byRef => byRef.ElementType,
            _ => expectedType
        };

        return array.Type switch
        {
            SzArrayTypeAnalysisContext szArray => szArray.ElementType,
            ArrayTypeAnalysisContext arrayType => arrayType.ElementType,
            _ => hint is { } value && IlRecoveryTypes.IsIlLocalType(value) ? value : null
        };
    }

    private static bool IsBoolean(IOperand operand, MethodAnalysisContext context) =>
        operand is LocalVariable { Type: { } type } && type == context.AppContext.SystemTypes.SystemBooleanType;

    private static bool IsZeroConstant(IOperand operand) => operand is Immediate { Value: 0 };

    // An integer written where a float is held is its bit pattern: mov dword [rax+10h], 3F800000h stores 1f. A small one
    // would only be a denormal that way, which nobody writes, so that stays the number it looks like.
    internal static float SingleOf(long value) =>
        value is > -0x800000 and < 0x800000 || value is < int.MinValue or > uint.MaxValue
            ? value
            : BitConverter.ToSingle(BitConverter.GetBytes(unchecked((int)value)), 0);

    internal static double DoubleOf(long value) =>
        value is > -0x10000000000000 and < 0x10000000000000 ? value : BitConverter.Int64BitsToDouble(value);

    // A struct, as opposed to a number or an enum. A generic parameter of some other method inside it could not be named
    // from here, so those are left alone.
    private static bool HasNoConstantDefault(TypeAnalysisContext type) =>
        type is { IsValueType: true, IsEnumType: false } && !HasGenericParameters(type) && type.FullName is not
            ("System.Boolean" or "System.Char" or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16"
            or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.IntPtr"
            or "System.UIntPtr" or "System.Single" or "System.Double" or "System.Void");

    private static bool HasGenericParameters(TypeAnalysisContext type) => type switch
    {
        GenericParameterTypeAnalysisContext => true,
        GenericInstanceTypeAnalysisContext generic => generic.GenericArguments.Any(HasGenericParameters),
        _ => false,
    };
    
    /// <summary>
    /// Managed type of the value an ISIL operand produces, used to bridge the slots the type analysis
    /// left untyped. Null means "not known", which leaves the instruction as it was.
    /// </summary>
    private static TypeAnalysisContext? SourceType(IOperand operand, MethodAnalysisContext context)
    {
        var systemTypes = context.AppContext.SystemTypes;

        return operand switch
        {
            LocalVariable local => local.Type,
            FieldReference field => field.Field.FieldType,
            Immediate { Value: >= int.MinValue and <= int.MaxValue } => systemTypes.SystemInt32Type,
            Immediate => systemTypes.SystemInt64Type,
            FloatLiteral => systemTypes.SystemSingleType,
            DoubleLiteral => systemTypes.SystemDoubleType,
            StringLiteral => systemTypes.SystemStringType,
            ArrayLength => systemTypes.SystemInt32Type,
            ArrayAccess { Array.Type: SzArrayTypeAnalysisContext szArray } => szArray.ElementType,
            _ => null
        };
    }

    private static bool IsComparison(OpCode opCode) =>
        opCode is OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckLess
            or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual;

    private static TypeAnalysisContext? DestinationType(IOperand destination) =>
        destination switch
        {
            LocalVariable local => local.Type,
            FieldReference field => field.Field.FieldType,
            ArrayAccess { Array.Type: SzArrayTypeAnalysisContext array } => array.ElementType,
            MemoryOperand memory => NestedMemberType(memory),
            _ => null
        };

    // [local] is the local itself seen through its pointer, unless the access is as narrow as a member nested at the start of it
    private static bool IsPlainDereference(MemoryOperand memory) =>
        memory is { Index: null, Addend: 0, Scale: 0, Base: LocalVariable } && NestedMemberType(memory) == null;

    /// <summary>
    /// The type of the member named by a memory operand that field resolution leaves alone, the member being
    /// nested in a struct. Null for anything else.
    /// </summary>
    internal static TypeAnalysisContext? NestedMemberType(MemoryOperand memory)
    {
        if (memory.Index != null || memory.Scale != 0)
            return null;

        // a member of a struct that a static field holds is nested in just the same way
        if (memory.Base is LocalVariable { Type: StaticFieldStorageTypeAnalysisContext storage })
            return ResolveStaticFieldPath(storage.OwnerType, memory.Addend, memory.Width) is { Count: > 1 } staticPath ? staticPath[^1].FieldType : null;

        var (owner, inElement) = memory.Base switch
        {
            LocalVariable local => (local.Type, false),
            ArrayAccess access => (GetArrayElementType(access.Array, null), true),
            _ => (null, false)
        };

        // a single step from a local is field resolution's business, and [local + 0] is the dereference itself
        return ResolveFieldPath(owner, memory.Addend, memory.Width) is { } path && (path.Count > 1 || inElement)
            ? path[^1].FieldType
            : null;
    }

    /// <summary>
    /// The field a memory operand's offset points at, as a path. il2cpp passes structs as pointers and
    /// the lifter keeps the member access as [pointer + offset], so the offset identifies the field. The
    /// offset can land inside a value-type field ([b+8] == b.Impact.X), hence a path. A zero offset on a
    /// byref is the dereference itself, which the callers handle separately.
    /// </summary>
    /// <summary>
    /// What a memory access the member resolver could not model actually touches. Most of them are not
    /// unmanaged data at all: il2cpp reads its own class / method metadata through the same pointer +
    /// offset shape, and a constant-address operand is image data rather than a field. Saying which one
    /// it is keeps the "unmanaged" bucket honest and tells the reader what the code is looking at.
    /// </summary>
    private static string DescribeMemoryAccess(MemoryOperand memory, bool isStore, LocalRetyper? retyper,
        TypeAnalysisContext? demandedType = null)
    {
        var direction = isStore ? "store" : "load";

        if (memory.IsConstant)
        {
            // Every constant-address operand in this corpus maps inside the image, so this is image data -
            // read-only constants in .rdata and initialised globals in .data - not a static field block,
            // which the runtime allocates outside the image.
            var value = retyper is { } rty ? TryReadImageValue(rty.Binary, (ulong)memory.Addend, demandedType) : null;

            return value is null
                ? $"Storage access at 0x{memory.Addend:X} (outside the image, or unreadable, not a field)"
                : $"Image data {direction} at 0x{memory.Addend:X} {value}";
        }

        var baseType = memory.Base switch
        {
            LocalVariable local => local.Type?.FullName,
            _ => null
        };

        if (baseType is not null && IsRuntimeMetadataType(baseType))
            return $"il2cpp runtime metadata {direction}: {baseType} +0x{Math.Abs(memory.Addend):X}";

        return $"Unmanaged memory {direction}: {memory}";
    }

    private static bool IsRuntimeMetadataType(string fullName) =>
        fullName.StartsWith("Il2Cpp", StringComparison.Ordinal)
        || fullName.Contains("Rgctx")
        || fullName.Contains("StaticFieldStorage");

    /// <summary>
    /// Reads what the image holds at a constant address, in the shape the access asks for. Returns null
    /// when the address is not inside the image.
    /// </summary>
    private static string? TryReadImageValue(Il2CppBinary binary, ulong address, TypeAnalysisContext? demandedType)
    {
        try
        {
            var raw = binary.MapVirtualAddressToRaw(address, false);
            if (raw < 0 || raw + 4 > binary.RawLength)
                return null;

            var bytes = new byte[4];
            for (var i = 0; i < 4; i++)
                bytes[i] = binary.GetByteAtRawAddress((ulong)(raw + i));

            if (demandedType is { FullName: "System.Single" or "System.Double" })
            {
                var isDouble = demandedType.FullName == "System.Double";
                var width = isDouble && raw + 8 <= binary.RawLength ? 8 : 4;
                var valueBytes = ReadImageValue(binary, raw, width);

                return isDouble && width == 8
                    ? $"(image double {BitConverter.ToDouble(valueBytes, 0).ToString("R", CultureInfo.InvariantCulture)})"
                    : $"(image float {BitConverter.ToSingle(valueBytes, 0).ToString("R", CultureInfo.InvariantCulture)})";
            }

            return $"(image bytes 0x{BitConverter.ToUInt32(bytes, 0):X8})";
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[] ReadImageValue(Il2CppBinary binary, long raw, int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++)
            bytes[i] = binary.GetByteAtRawAddress((ulong)(raw + i));

        return bytes;
    }

    // width is how many bytes the access reads or writes, 0 when that is not known
    internal static List<FieldAnalysisContext>? ResolveFieldPath(TypeAnalysisContext? baseType, long addend, long width, int depth = 0)
    {
        if (baseType is null || addend < 0 || depth > 4)
            return null;

        var owner = baseType switch
        {
            ByRefTypeAnalysisContext byRef => byRef.ElementType,
            PointerTypeAnalysisContext pointer => pointer.ElementType,
            _ => baseType
        };

        if (owner is null || owner is SzArrayTypeAnalysisContext or ArrayTypeAnalysisContext)
            return null;

        if (GetFieldOffsets(owner) is not { Count: > 0 } offsets)
            return null;

        foreach (var (field, offset) in offsets)
        {
            if (offset == addend)
            {
                if (depth < 4 && TypeSizes.IsFirstMemberAccess(field.FieldType, width)
                    && ResolveFieldPath(field.FieldType, 0, width, depth + 1) is { } firstMember)
                    return [field, .. firstMember];

                return [field];
            }

            if (depth >= 4)
                continue;

            if (offset < addend && field.FieldType is { IsValueType: true } nestedType && !nestedType.IsEnumType
                && ResolveFieldPath(nestedType, addend - offset, width, depth + 1) is { } innerPath)
            {
                var path = new List<FieldAnalysisContext> { field };
                path.AddRange(innerPath);
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// The static field a position in the static storage of a type is in, as a path: the field itself and then, where
    /// the position is inside a struct it holds, the members down to the one that is there. The offsets of static
    /// fields are those of the block the class points to, not of an object, so instance fields have no part in it.
    /// </summary>
    internal static List<FieldAnalysisContext>? ResolveStaticFieldPath(TypeAnalysisContext? owner, long addend, long width)
    {
        if (owner is null || addend < 0 || owner.IsGenericInstance || owner.GenericParameters.Count > 0)
            return null;

        foreach (var field in owner.Fields)
        {
            // constants have no storage, but their offset in the metadata is 0, which would match
            if (!field.IsStatic || (field.Attributes & FieldAttributes.Literal) != 0 || field.Offset < 0)
                continue;

            if (field.Offset == addend)
            {
                if (TypeSizes.IsFirstMemberAccess(field.FieldType, width) && ResolveFieldPath(field.FieldType, 0, width, 1) is { } firstMember)
                    return [field, .. firstMember];

                return [field];
            }

            if (field.Offset < addend && field.FieldType is { IsValueType: true, IsEnumType: false } nestedType
                && ResolveFieldPath(nestedType, addend - field.Offset, width, 1) is { } innerPath)
                return [field, .. innerPath];
        }

        return null;
    }

    /// <summary>
    /// Instance field offsets of a type. Plain types carry them in metadata, base chain included. Generic
    /// types - instantiated or open - carry zeros, so their layout is computed from the field types.
    /// </summary>
    private static IReadOnlyList<(FieldAnalysisContext Field, long Offset)>? GetFieldOffsets(TypeAnalysisContext owner)
    {
        if (owner.IsGenericInstance || owner.GenericParameters.Count > 0)
            return GenericInstanceFieldLayout.GetLayout(owner is GenericInstanceTypeAnalysisContext instance
                ? instance.GenericType
                : owner);

        var offsets = new List<(FieldAnalysisContext, long)>();

        for (var current = owner; current != null; current = current.BaseType)
            foreach (var field in current.Fields)
                if (!field.IsStatic && field.Offset >= 0)
                    offsets.Add((field, field.Offset));

        return offsets;
    }

    /// <summary>
    /// [structPtr + 0] read as a single value is a read of the struct's first field: the lifter folds the
    /// zero offset away. Only claimed when the demanded type is exactly that field's type, so a plain
    /// dereference of the struct itself stays a dereference.
    /// </summary>
    private static bool IsFirstFieldValueAccess(TypeAnalysisContext? baseType, TypeAnalysisContext demanded,
        out FieldAnalysisContext field)
    {
        field = null!;

        if (baseType is not ByRefTypeAnalysisContext { ElementType: { } target })
            return false;

        if (!target.IsValueType || target.IsEnumType || demanded == target)
            return false;

        if (GetFieldOffsets(target) is not { Count: > 0 } offsets)
            return false;

        if (offsets.FirstOrDefault(pair => pair.Offset == 0).Field is not { } candidate || candidate.FieldType != demanded)
            return false;

        field = candidate;
        return true;
    }

    private static bool TryEmitFieldLoad(MemoryOperand memory, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, LocalRetyper? retyper, CilInstructionCollection instructions,
        TypeAnalysisContext? expectedType = null, IMethodDescriptor? writeLine = null)
    {
        if (memory.Scale != 0 || memory.Index != null)
            return false;

        // A field of an array element: the element's address comes first, then the field inside it
        if (memory.Base is ArrayAccess access)
        {
            var elementType = GetArrayElementType(access.Array, null);

            if (elementType is null || writeLine is null
                || ResolveFieldPath(elementType, memory.Addend, memory.Width) is not { Count: > 0 } elementPath)
                return false;

            LoadLocal(access.Array, method, locals);
            LoadOperand(access.Index, method, locals, writeLine);
            instructions.Add(CilOpCodes.Ldelema, elementType.ToTypeSignature().ToTypeDefOrRef());

            foreach (var field in elementPath)
                instructions.Add(CilOpCodes.Ldfld, field.ToFieldDescriptor());

            return true;
        }

        if (memory.Base is not LocalVariable owner)
            return false;

        // a member of a struct in a static field: the field is read whole and the member taken out of it
        if (owner.Type is StaticFieldStorageTypeAnalysisContext storage)
        {
            try
            {
                if (ResolveStaticFieldPath(storage.OwnerType, memory.Addend, memory.Width) is not { Count: > 0 } staticPath)
                    return false;

                var descriptors = staticPath.Select(field => field.ToFieldDescriptor()).ToList();

                instructions.Add(CilOpCodes.Ldsfld, descriptors[0]);

                foreach (var descriptor in descriptors.Skip(1))
                    instructions.Add(CilOpCodes.Ldfld, descriptor);

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        try
        {
            List<FieldAnalysisContext>? path;

            if (memory.Addend == 0 && expectedType is { } demanded
                && IsFirstFieldValueAccess(owner.Type, demanded, out var firstField))
                path = [firstField];
            else
                path = ResolveFieldPath(owner.Type, memory.Addend, memory.Width);

            if (path is not { Count: > 0 })
                return false;

            LoadFieldOwner(owner, path[0].DeclaringType, method, locals, retyper, false);

            foreach (var field in path)
                instructions.Add(CilOpCodes.Ldfld, field.ToFieldDescriptor());

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // With no loadValue the value is already on the stack
    private static bool TryEmitFieldStore(MemoryOperand memory, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, LocalRetyper? retyper, CilInstructionCollection instructions,
        IMethodDescriptor? writeLine = null, Action? loadValue = null)
    {
        if (memory.Scale != 0 || memory.Index != null)
            return false;

        // Same shape as the load, but stfld wants the value parked under the element address
        if (memory.Base is ArrayAccess access)
        {
            var elementType = GetArrayElementType(access.Array, null);

            if (elementType is null || writeLine is null
                || ResolveFieldPath(elementType, memory.Addend, memory.Width) is not { Count: > 0 } elementPath)
                return false;

            var targetField = elementPath[^1];
            loadValue ??= ParkStackTop(targetField.FieldType, method);

            LoadLocal(access.Array, method, locals);
            LoadOperand(access.Index, method, locals, writeLine);
            instructions.Add(CilOpCodes.Ldelema, elementType.ToTypeSignature().ToTypeDefOrRef());

            for (var i = 0; i < elementPath.Count - 1; i++)
                instructions.Add(CilOpCodes.Ldflda, elementPath[i].ToFieldDescriptor());

            loadValue();
            instructions.Add(CilOpCodes.Stfld, targetField.ToFieldDescriptor());
            return true;
        }

        if (memory.Base is not LocalVariable owner)
            return false;

        // a member of a struct in a static field is stored through the address of that field
        if (owner.Type is StaticFieldStorageTypeAnalysisContext storage)
        {
            try
            {
                if (ResolveStaticFieldPath(storage.OwnerType, memory.Addend, memory.Width) is not { Count: > 0 } staticPath)
                    return false;

                var descriptors = staticPath.Select(field => field.ToFieldDescriptor()).ToList();

                if (staticPath.Count == 1)
                {
                    loadValue?.Invoke();
                    instructions.Add(CilOpCodes.Stsfld, descriptors[0]);
                    return true;
                }

                loadValue ??= ParkStackTop(staticPath[^1].FieldType, method);
                instructions.Add(CilOpCodes.Ldsflda, descriptors[0]);

                for (var i = 1; i < staticPath.Count - 1; i++)
                    instructions.Add(CilOpCodes.Ldflda, descriptors[i]);

                loadValue();
                instructions.Add(CilOpCodes.Stfld, descriptors[^1]);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        try
        {
            if (ResolveFieldPath(owner.Type, memory.Addend, memory.Width) is not { Count: > 0 } path)
                return false;

            var targetField = path[^1];

            // stfld wants the instance under the value, and the address of a struct for it, not a copy
            loadValue ??= ParkStackTop(targetField.FieldType, method);
            LoadFieldOwner(owner, path[0].DeclaringType, method, locals, retyper, true);

            // intermediate members have to stay addresses, so the nested path is ldflda-terminated
            for (var i = 0; i < path.Count - 1; i++)
                instructions.Add(CilOpCodes.Ldflda, path[i].ToFieldDescriptor());

            loadValue();
            instructions.Add(CilOpCodes.Stfld, targetField.ToFieldDescriptor());
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Moves the value on the stack into a temporary, returning the load that brings it back
    private static Action ParkStackTop(TypeAnalysisContext type, MethodDefinition method)
    {
        var scratch = new CilLocalVariable(type.ToTypeSignature());
        method.CilMethodBody!.LocalVariables.Add(scratch);
        method.CilMethodBody.Instructions.Add(CilOpCodes.Stloc, scratch);

        return () => method.CilMethodBody.Instructions.Add(CilOpCodes.Ldloc, scratch);
    }

    /// <summary>
    /// Loads the owner of a field. <c>stfld</c> and instance calls on a value type need the address of
    /// the owner: a copy of the struct on the stack is not an address, and the address-of is lost on the
    /// ISIL side, so the plain ldloc the generator used to emit fails validation for every struct field
    /// write ("Expected native int or pointer, but got VT").
    /// </summary>
    private static void LoadFieldOwner(LocalVariable owner, TypeAnalysisContext? ownerType, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, LocalRetyper? retyper, bool requiresAddress)
    {
        var instructions = method.CilMethodBody!.Instructions;

        if (requiresAddress && IlRecoveryOptions.StructOwnerAddresses
            && !owner.IsThis && owner.Type is { IsValueType: true })
        {
            var parameter = method.Parameters.FirstOrDefault(p => p.Name == owner.Name);

            if (parameter != null)
                instructions.Add(CilOpCodes.Ldarga, parameter);
            else if (locals.ContainsKey(owner))
                instructions.Add(CilOpCodes.Ldloca, locals[owner]);
            else
                LoadLocal(owner, method, locals);

            return;
        }

        retyper?.Apply(owner, ownerType);
        LoadLocal(owner, method, locals);
    }

    /// <summary>
    /// A struct where a number is wanted: the compiler moved the part of the register that is the struct's first member,
    /// as it does with the half of a returned Vector2 it stores into a field, so that member is what is meant.
    /// </summary>
    private static bool TryLoadFirstMember(LocalVariable local, TypeAnalysisContext wanted, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        // the fields of a generic struct are those of its definition, which names no type to read them from
        if (local.IsThis || local.Type is not { IsValueType: true, IsEnumType: false, IsGenericInstance: false } held
            || held.GenericParameters.Count > 0 || TypeSizes.ScalarSize(held) != 0 || !wanted.IsValueType)
            return false;

        var size = TypeSizes.ScalarSize(wanted);

        if (size == 0 || ResolveFieldPath(held, 0, size) is not { Count: > 0 } path || TypeSizes.ScalarSize(path[^1].FieldType) != size)
            return false;

        // ldfld takes the struct itself as well as its address
        LoadLocal(local, method, locals);

        foreach (var field in path)
            method.CilMethodBody!.Instructions.Add(CilOpCodes.Ldfld, field.ToFieldDescriptor());

        return true;
    }

    private static void LoadLocal(LocalVariable local, MethodDefinition method, Dictionary<LocalVariable, CilLocalVariable> locals)
    {
        var instructions = method.CilMethodBody!.Instructions;

        if (local.IsThis)
        {
            instructions.Add(CilOpCodes.Ldarg_0);
            return;
        }

        var parameter = local.ParameterIndex >= 0 && local.ParameterIndex < method.Parameters.Count
            ? method.Parameters[local.ParameterIndex]
            : method.Parameters.FirstOrDefault(p => p.Name == local.Name);

        if (parameter != null)
            instructions.Add(CilOpCodes.Ldarg, parameter);
        else
            instructions.Add(CilOpCodes.Ldloc, locals[local]);
    }

    private static void StoreToOperand(IOperand operand, MethodDefinition method,
        Dictionary<LocalVariable, CilLocalVariable> locals, IMethodDescriptor writeLine, LocalRetyper? retyper = null,
        TypeAnalysisContext? storedType = null)
    {
        var instructions = method.CilMethodBody!.Instructions;

        switch (operand)
        {
            case LocalVariable local:
                retyper?.EmitStoreBridge(local, storedType, method.DeclaringModule!, instructions);

                var storeParam = local.ParameterIndex >= 0 && local.ParameterIndex < method.Parameters.Count
                    ? method.Parameters[local.ParameterIndex]
                    : method.Parameters.FirstOrDefault(p => p.Name == local.Name);
                if (storeParam != null)
                    instructions.Add(CilOpCodes.Starg, storeParam);
                else
                    instructions.Add(CilOpCodes.Stloc, locals[local]);
                break;

            case FieldReference field:
                var fieldDescriptor = field.Field.ToFieldDescriptor();

                if (field.Field.IsStatic)
                {
                    instructions.Add(CilOpCodes.Stsfld, fieldDescriptor);
                    break;
                }

                // stfld wants the object underneath the value, but the value is already on the stack, so
                // park it in a temporary while we load the object.
                var scratch = new CilLocalVariable(fieldDescriptor.Signature!.FieldType);
                method.CilMethodBody!.LocalVariables.Add(scratch);

                instructions.Add(CilOpCodes.Stloc, scratch);
                LoadFieldOwner(field.Local, field.Field.DeclaringType, method, locals, retyper, true);
                instructions.Add(CilOpCodes.Ldloc, scratch);
                instructions.Add(CilOpCodes.Stfld, fieldDescriptor);
                break;

            case ArrayAccess arrayAccess:
                // stelem needs array and index before the value, so the same trick as stfld
                var storedElement = GetArrayElementType(arrayAccess.Array, null);

                if (storedElement == null)
                {
                    instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Array element type unknown: {arrayAccess}"));
                    instructions.Add(CilOpCodes.Call, writeLine);
                    instructions.Add(CilOpCodes.Pop);
                    break;
                }

                var elementType = storedElement;
                var elementScratch = new CilLocalVariable(elementType.ToTypeSignature());
                method.CilMethodBody!.LocalVariables.Add(elementScratch);

                instructions.Add(CilOpCodes.Stloc, elementScratch);
                LoadLocal(arrayAccess.Array, method, locals);
                LoadOperand(arrayAccess.Index, method, locals, writeLine);
                instructions.Add(CilOpCodes.Ldloc, elementScratch);
                instructions.Add(CilOpCodes.Stelem, elementType.ToTypeSignature().ToTypeDefOrRef());
                break;

            case MemoryOperand memory:
                if (IsPlainDereference(memory) && memory.Base is LocalVariable local2)
                {
                    if (local2.Type is ByRefTypeAnalysisContext { ElementType: { } storeReferent })
                    {
                        var byRefScratch = new CilLocalVariable(storeReferent.ToTypeSignature());
                        method.CilMethodBody!.LocalVariables.Add(byRefScratch);
                        instructions.Add(CilOpCodes.Stloc, byRefScratch);
                        LoadLocal(local2, method, locals);
                        instructions.Add(CilOpCodes.Ldloc, byRefScratch);
                        instructions.Add(storeReferent.IsValueType
                            ? new CilInstruction(CilOpCodes.Stobj, storeReferent.ToTypeSignature().ToTypeDefOrRef())
                            : new CilInstruction(CilOpCodes.Stind_Ref));
                        break;
                    }

                    instructions.Add(CilOpCodes.Stloc, locals[local2]);
                    break;
                }

                // [byref/object + constant offset] is a member write through a struct pointer
                if (TryEmitFieldStore(memory, method, locals, retyper, instructions, writeLine))
                    break;

                instructions.Add(CilOpCodes.Ldstr, Diagnostic(DescribeMemoryAccess(memory, true, retyper)));
                instructions.Add(CilOpCodes.Call, writeLine);
                instructions.Add(CilOpCodes.Pop);
                break;

            default:
                instructions.Add(CilOpCodes.Ldstr, Diagnostic($"Store into unknown operand: {operand}"));
                instructions.Add(CilOpCodes.Call, writeLine);
                instructions.Add(CilOpCodes.Pop);
                break;
        }
    }
}
