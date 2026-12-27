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
    private const ulong PassAt = 0x190000000, CtorAt = 0x190001000, UseAt = 0x190002000, MakeAt = 0x190003000, UseDaylightAt = 0x190004000, SharedAt = 0x190005000, CallSharedAt = 0x190006000, CallEmptyAt = 0x190007000;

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

        // two DateTimes and a TimeSpan, which are structs themselves
        var daylight = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.Globalization.DaylightTimeStruct")!;
        var date = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.DateTime")!;
        var span = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.TimeSpan")!;

        app.MethodsByAddress[UseDaylightAt] = [gui.InjectMethodContext("UseDaylight", sys.SystemVoidType, MethodAttributes.Public | MethodAttributes.Static, daylight)];

        panel.Methods.Add(new BytesMethod(panel, "Make", MakeAt, AssembleMake(), sys.SystemVoidType, date, date, span));

        // one body for two methods taking the same, as the linker makes of methods which compile to the same code
        var int32 = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.Int32")!;
        app.MethodsByAddress[SharedAt] =
        [
            gui.InjectMethodContext("Smaller", int32, MethodAttributes.Public | MethodAttributes.Static, int32, int32),
            gui.InjectMethodContext("Lesser", int32, MethodAttributes.Public | MethodAttributes.Static, int32, int32)
        ];
        panel.Methods.Add(new BytesMethod(panel, "CallShared", CallSharedAt, AssembleCallShared(), int32, int32, int32));

        // the empty function has to be among the bytes of the game, so one is looked up there
        var content = app.Binary.GetRawBinaryContent().ToArray();
        byte[] emptyFunction = [0xC2, 0x00, 0x00, 0xCC, 0xCC];
        var at = Enumerable.Range(0, content.Length - emptyFunction.Length).First(i => content[i] == 0xC2 && Enumerable.Range(1, emptyFunction.Length - 1).All(j => content[i + j] == emptyFunction[j]));
        var emptyAt = app.Binary.MapRawAddressToVirtual((uint)at);
        panel.Methods.Add(new BytesMethod(panel, "CallEmpty", CallEmptyAt, AssembleCallEmpty(emptyAt), sys.SystemVoidType));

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

    [Test]
    public void AStructWithAStructInItIsPutTogetherFromItsMembers()
    {
        var body = _recoveredPanel.Methods.First(m => m.Name == "Make").CilMethodBody!;
        var stored = body.Instructions.Where(i => i.OpCode.Code == CilCode.Stfld).Select(i => ((AsmResolver.DotNet.IFieldDescriptor)i.Operand!).Name!.ToString()).ToList();
        var call = body.Instructions.Single(i => i.OpCode.Code == CilCode.Call && CalledMethod(i) == "UseDaylight");

        Assert.That(stored, Is.EquivalentTo(new[] { "Start", "End", "Delta" }));
        Assert.That(body.Instructions[body.Instructions.IndexOf(call) - 1].IsLdloc(), Is.True, "the struct itself is passed");
    }

    [Test]
    public void AStaticBodySharedByMethodsOfOneSignatureIsOneOfThem()
    {
        var body = _recoveredPanel.Methods.First(m => m.Name == "CallShared").CilMethodBody!;

        Assert.That(body.Instructions.Where(i => i.OpCode.Code == CilCode.Call).Select(CalledMethod), Is.EqualTo(new[] { "Smaller" }));
    }

    private static byte[] AssembleCallShared()
    {
        var a = new Assembler(64);
        a.sub(rsp, 0x28);
        a.call(SharedAt);
        a.add(rsp, 0x28);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), CallSharedAt);
        return stream.ToArray();
    }

    [Test]
    public void ACallOfAnEmptyFunctionIsNothing()
    {
        var body = _recoveredPanel.Methods.First(m => m.Name == "CallEmpty").CilMethodBody!;

        Assert.That(body.Instructions.Any(i => i.OpCode.Code is CilCode.Call or CilCode.Ldstr), Is.False);
        Assert.That(body.Instructions.Last().OpCode.Code, Is.EqualTo(CilCode.Ret));
    }

    // the call is jumped to, so what stands for it has to be there to land on
    private static byte[] AssembleCallEmpty(ulong emptyAt)
    {
        var a = new Assembler(64);
        var done = a.CreateLabel();
        var call = a.CreateLabel();
        a.sub(rsp, 0x28);
        a.test(ecx, ecx);
        a.jne(call);
        a.jmp(done);
        a.Label(ref call);
        a.call(emptyAt);
        a.Label(ref done);
        a.add(rsp, 0x28);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), CallEmptyAt);
        return stream.ToArray();
    }

    private static byte[] AssembleMake()
    {
        var a = new Assembler(64);

        // the members are stored next to each other on the stack, and Gui.UseDaylight is given the address of the first
        a.sub(rsp, 0x48);
        a.mov(__[rsp + 0x20], rcx);
        a.mov(__[rsp + 0x28], rdx);
        a.mov(__[rsp + 0x30], r8);
        a.lea(rcx, __[rsp + 0x20]);
        a.call(UseDaylightAt);
        a.add(rsp, 0x48);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), MakeAt);
        return stream.ToArray();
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
