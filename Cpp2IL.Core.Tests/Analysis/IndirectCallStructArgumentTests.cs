using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AsmResolver.DotNet.Collections;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// What a virtual call calls is not known when the stores that make up a struct passed to it by the address of a copy
/// are looked for, since which struct it is depends on that. So a method with such a call is analysed again, with the
/// methods the first analysis found the calls to be to, and the struct is put together or passed on as it is.
/// </summary>
public class IndirectCallStructArgumentTests
{
    private const ulong ComposeAt = 0x190000000, ForwardAt = 0x190001000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;
    private MethodAnalysisContext _compose = null!, _forward = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var mscorlib = app.GetAssemblyByName("mscorlib")!;
        var exception = mscorlib.GetTypeByFullName("System.Exception")!;
        var info = mscorlib.GetTypeByFullName("System.Runtime.Serialization.SerializationInfo")!;
        var context = mscorlib.GetTypeByFullName("System.Runtime.Serialization.StreamingContext")!;
        var sys = app.SystemTypes;

        // Exception.GetObjectData(SerializationInfo, StreamingContext) is virtual, and its entry in the vtable of the class is
        // {method pointer, MethodInfo*}
        var getObjectData = exception.Methods.First(m => m.Name == "GetObjectData");
        var entry = app.ClassLayout.VTable + 2 * app.Binary.PointerSizeBytes * getObjectData.Definition!.slot;

        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);

        _compose = new BytesMethod(panel, "Compose", ComposeAt, AssembleCompose(entry), sys.SystemVoidType, [exception, info], ["e", "info"]);
        _forward = new BytesMethod(panel, "Forward", ForwardAt, AssembleForward(entry), sys.SystemVoidType, [exception, info, context], ["e", "info", "context"]);
        panel.Methods.Add(_compose);
        panel.Methods.Add(_forward);

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    private IList<CilInstruction> BodyOf(string method) => _recoveredPanel.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void AStructStoredToTheStackIsPassedToAVirtualCallAsTheValue()
    {
        var body = BodyOf("Compose");
        var call = body.Single(i => i.OpCode.Code is CilCode.Call or CilCode.Callvirt && CalledMethod(i) == "GetObjectData");

        Assert.That(_compose.UsedCalleeHints, Is.True, "analysed again");

        // StreamingContext(null, 16): the argument is a local, which is what the two members were stored to
        var argument = body[body.IndexOf(call) - 1];
        Assert.That(argument.IsLdloc(), Is.True, $"what is loaded for the argument: {argument}");

        foreach (var member in new[] { "m_additionalContext", "m_state" })
            Assert.That(body.Count(i => IsField(i, CilCode.Stfld, "System.Runtime.Serialization.StreamingContext", member)), Is.EqualTo(1), $"stores to {member}");

        Assert.That(argument.OpCode.Code is CilCode.Ldloca or CilCode.Ldloca_S, Is.False, "address of the struct passed");
    }

    [Test]
    public void AStructPassedOnIsStillTheSameStruct()
    {
        var body = BodyOf("Forward");
        var call = body.Single(i => i.OpCode.Code is CilCode.Call or CilCode.Callvirt && CalledMethod(i) == "GetObjectData");

        Assert.That(_forward.UsedCalleeHints, Is.True, "analysed again");

        // GetObjectData(info, context) with the parameter as it is, rather than the address of a copy of it
        var argument = body[body.IndexOf(call) - 1];
        Assert.That(ArgumentIndex(argument), Is.EqualTo(2), $"what is loaded for the argument: {argument}");

        Assert.That(body.Any(i => i.OpCode.Code is CilCode.Ldloca or CilCode.Ldloca_S or CilCode.Ldarga or CilCode.Ldarga_S), Is.False, "addresses taken");
    }

    // the number of the argument that is loaded, of a static method
    private static int? ArgumentIndex(CilInstruction instruction) => instruction.OpCode.Code switch
    {
        >= CilCode.Ldarg_0 and <= CilCode.Ldarg_3 => instruction.OpCode.Code - CilCode.Ldarg_0,
        CilCode.Ldarg or CilCode.Ldarg_S => (instruction.Operand as Parameter)?.Index,
        _ => null
    };

    private static string? CalledMethod(CilInstruction instruction) => (instruction.Operand as AsmResolver.DotNet.IMethodDescriptor)?.Name;

    private static bool IsField(CilInstruction instruction, CilCode code, string owner, string name) =>
        instruction.OpCode.Code == code && instruction.Operand is AsmResolver.DotNet.IFieldDescriptor descriptor
        && descriptor.Name == name && descriptor.DeclaringType?.FullName == owner;

    private static byte[] Assemble(ulong at, Action<Assembler> body)
    {
        var a = new Assembler(64);
        body(a);

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), at);
        return stream.ToArray();
    }

    private static byte[] AssembleCompose(int entry) => Assemble(ComposeAt, a =>
    {
        // e.GetObjectData(info, new StreamingContext(null, 16)): the struct is made in a slot, and passed by its address in r8
        a.sub(rsp, 0x48);
        a.mov(rax, __qword_ptr[rcx]);
        a.mov(__qword_ptr[rsp + 0x30], 0);
        a.mov(__dword_ptr[rsp + 0x38], 0x10);
        a.lea(r8, __[rsp + 0x30]);
        a.mov(r9, __qword_ptr[rax + entry + 8]);
        a.call(__qword_ptr[rax + entry]);
        a.add(rsp, 0x48);
        a.ret();
    });

    private static byte[] AssembleForward(int entry) => Assemble(ForwardAt, a =>
    {
        // e.GetObjectData(info, context), where context was passed by address too and is copied to the slot, all sixteen bytes in one move
        a.sub(rsp, 0x48);
        a.mov(rax, __qword_ptr[rcx]);
        a.movups(xmm0, __xmmword_ptr[r8]);
        a.movups(__xmmword_ptr[rsp + 0x30], xmm0);
        a.lea(r8, __[rsp + 0x30]);
        a.mov(r9, __qword_ptr[rax + entry + 8]);
        a.call(__qword_ptr[rax + entry]);
        a.add(rsp, 0x48);
        a.ret();
    });

    private sealed class BytesMethod : InjectedMethodAnalysisContext
    {
        private readonly ulong _address;

        public BytesMethod(TypeAnalysisContext parent, string name, ulong address, byte[] body, TypeAnalysisContext returnType, TypeAnalysisContext[] parameterTypes, string[] parameterNames)
            : base(parent, name, returnType, MethodAttributes.Public | MethodAttributes.Static, parameterTypes, parameterNames)
        {
            _address = address;
            RawBytes = new BinarySlice(body);
        }

        public override ulong UnderlyingPointer => _address;
    }
}
