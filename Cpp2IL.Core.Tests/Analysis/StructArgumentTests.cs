using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A struct that does not fit a register goes to a callee by the address of a copy, in the Windows x64 convention. The
/// IL takes the struct itself, so the address of a local that holds the struct is the local where it is an argument.
/// Only there: the struct a method is called on is passed by address in the IL too, and has to stay one.
/// </summary>
public class StructArgumentTests
{
    private const ulong PassAt = 0x190000000, CtorAt = 0x190001000, UseAt = 0x190002000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var sys = app.SystemTypes;

        // an object and an int, which no run of plain members makes up, so the argument is not put together from the stack
        var context = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.Runtime.Serialization.StreamingContext")!;

        var gui = gameAsm.InjectType("Repro", "Gui", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);

        app.MethodsByAddress[CtorAt] = [context.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 1)];
        app.MethodsByAddress[UseAt] = [gui.InjectMethodContext("Use", sys.SystemVoidType, MethodAttributes.Public | MethodAttributes.Static, context)];

        panel.Methods.Add(new BytesMethod(panel, "Pass", PassAt, AssemblePass(), sys.SystemVoidType));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    private IList<CilInstruction> Body => _recoveredPanel.Methods.First(m => m.Name == "Pass").CilMethodBody!.Instructions;

    [Test]
    public void TheStructIsPassedAsTheValueOfTheLocal()
    {
        var call = Body.Single(i => i.OpCode.Code == CilCode.Call && CalledMethod(i) == "Use");
        var argument = Body[Body.IndexOf(call) - 1];

        Assert.That(argument.IsLdloc(), Is.True, $"what is loaded for the argument: {argument}");

        // the macro forms (ldloc.0 to ldloc.3) carry the local in the opcode rather than in an operand
        var locals = _recoveredPanel.Methods.First(m => m.Name == "Pass").CilMethodBody!.LocalVariables;
        var local = argument.Operand as CilLocalVariable ?? locals[argument.OpCode.Code - CilCode.Ldloc_0];

        Assert.That(local.VariableType.FullName, Is.EqualTo("System.Runtime.Serialization.StreamingContext"));
    }

    [Test]
    public void TheStructItsConstructorRunsOnIsStillPassedByAddress()
    {
        var call = Body.Single(i => i.OpCode.Code == CilCode.Call && CalledMethod(i) == ".ctor");

        // the state is loaded last, and the address of the struct before it
        Assert.That(Body.Take(Body.IndexOf(call)).Any(i => i.OpCode.Code is CilCode.Ldloca or CilCode.Ldloca_S), Is.True, "address loaded for the constructor");
    }

    private static string? CalledMethod(CilInstruction instruction) => (instruction.Operand as AsmResolver.DotNet.IMethodDescriptor)?.Name;

    private static byte[] AssemblePass()
    {
        var a = new Assembler(64);

        // new StreamingContext(state) in a slot of the stack, which Gui.Use(context) is given the address of
        a.sub(rsp, 0x38);
        a.lea(rcx, __[rsp + 0x20]);
        a.mov(edx, 0x10);
        a.call(CtorAt);
        a.lea(rcx, __[rsp + 0x20]);
        a.call(UseAt);
        a.add(rsp, 0x38);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), PassAt);
        return stream.ToArray();
    }

    private sealed class BytesMethod : InjectedMethodAnalysisContext
    {
        private readonly ulong _address;

        public BytesMethod(TypeAnalysisContext parent, string name, ulong address, byte[] body, TypeAnalysisContext returnType, params TypeAnalysisContext[] parameters)
            : base(parent, name, returnType, MethodAttributes.Public | MethodAttributes.Static, parameters, parameters.Select((_, i) => $"p{i}").ToArray())
        {
            _address = address;
            RawBytes = new BinarySlice(body);
        }

        public override ulong UnderlyingPointer => _address;
    }
}
