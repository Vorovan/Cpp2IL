using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A compiler that addresses the locals of a large frame by rbp points it into the frame once the registers are saved:
/// lea rbp, [rsp-0x40]. What is at [rbp-0x20] is a slot of the stack like any other, which a struct is put together
/// out of when it is passed on, and rbp, which is the caller's and put back at the end, is not an address of anything
/// else in the meantime. A register that was not saved is another matter, see <see cref="WideCopyRecoveryTests"/>, where
/// rcx is made to point to the stack only after it was used as the object it was passed.
/// </summary>
public class FrameAliasTests
{
    private const ulong PassAt = 0x190000000, UseAt = 0x190001000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var vector3 = app.GetAssemblyByName("UnityEngine.CoreModule")!.GetTypeByFullName("UnityEngine.Vector3")!;
        var sys = app.SystemTypes;

        var gui = gameAsm.InjectType("Repro", "Gui", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);

        app.MethodsByAddress[UseAt] = [gui.InjectMethodContext("Use", sys.SystemVoidType, MethodAttributes.Public | MethodAttributes.Static, vector3)];

        panel.Methods.Add(new BytesMethod(panel, "Pass", PassAt, AssemblePass(), sys.SystemVoidType, [sys.SystemSingleType, sys.SystemSingleType, sys.SystemSingleType], ["x", "y", "z"]));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    private IList<CilInstruction> BodyOf(string method) => _recoveredPanel.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void AStructPutTogetherInTheFrameThroughRbpIsPassedAsTheValue()
    {
        var body = BodyOf("Pass");

        // the argument is put together out of the three floats, which are what the members are set to
        for (var member = 0; member < 3; member++)
        {
            var name = "xyz"[member].ToString();
            var stores = Enumerable.Range(0, body.Count).Where(i => IsField(body[i], CilCode.Stfld, "UnityEngine.Vector3", name)).ToList();

            Assert.That(stores, Has.Count.EqualTo(1), $"stores to {name}");
            Assert.That(body[stores[0] - 1].IsLdarg(), Is.True, $"what is stored to {name}: {body[stores[0] - 1]}");
        }

        var call = body.Single(i => i.OpCode.Code == CilCode.Call && (i.Operand as AsmResolver.DotNet.IMethodDescriptor)?.Name == "Use");
        Assert.That(body[body.IndexOf(call) - 1].IsLdloc(), Is.True, "the argument");
    }

    [Test]
    public void NothingIsLeftOfTheFramePointerAsMemory()
    {
        // memory that is not the stack is reported in the IL, so an access through rbp that was not a slot would show
        var body = BodyOf("Pass");

        Assert.That(body.Where(i => i.OpCode.Code == CilCode.Ldstr).Select(i => i.Operand as string).Where(text => text?.Contains("memory") == true), Is.Empty, "issues noted");
    }

    private static bool IsField(CilInstruction instruction, CilCode code, string owner, string name) =>
        instruction.OpCode.Code == code && instruction.Operand is AsmResolver.DotNet.IFieldDescriptor descriptor
        && descriptor.Name == name && descriptor.DeclaringType?.FullName == owner;

    private static byte[] AssemblePass()
    {
        var a = new Assembler(64);

        // Use(new Vector3(x, y, z)), in a frame that rbp points into: rbp = rsp - 0x40 with the two pushes done,
        // which is entry - 0x50, so [rbp-0x20] is where the stack pointer is 0x20 above after the allocation
        a.push(rbp);
        a.push(rsi);
        a.lea(rbp, __[rsp - 0x40]);
        a.sub(rsp, 0x80);
        a.movss(__dword_ptr[rbp - 0x20], xmm1);
        a.movss(__dword_ptr[rbp - 0x1C], xmm2);
        a.movss(__dword_ptr[rbp - 0x18], xmm3);
        a.lea(rcx, __[rbp - 0x20]);
        a.call(UseAt);
        a.add(rsp, 0x80);
        a.pop(rsi);
        a.pop(rbp);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), PassAt);
        return stream.ToArray();
    }

    private sealed class BytesMethod : InjectedMethodAnalysisContext
    {
        private readonly ulong _address;

        public BytesMethod(TypeAnalysisContext parent, string name, ulong address, byte[] body, TypeAnalysisContext returnType, TypeAnalysisContext[] parameterTypes, string[] parameterNames)
            : base(parent, name, returnType, MethodAttributes.Public, parameterTypes, parameterNames)
        {
            _address = address;
            RawBytes = new BinarySlice(body);
        }

        public override ulong UnderlyingPointer => _address;
    }
}
