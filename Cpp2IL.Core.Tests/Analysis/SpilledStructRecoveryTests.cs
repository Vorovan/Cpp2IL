using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using FieldAttributes = System.Reflection.FieldAttributes;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A Vector2 a call returns in rax is written to a field in two pieces: the compiler spills it whole, reads the
/// upper half back from the stack and stores that, then stores the low half straight from eax. The stack slot
/// the upper half is read from had been used for something else earlier on, so reading it as a variable of its
/// own gives that old value, and storing four bytes of a struct has to mean its first member. Where nothing says
/// the value spilled is a struct, as with two ints the method put together on the stack and stored again whole,
/// reading half of it back is still reading the slot, as it always was.
/// </summary>
public class SpilledStructRecoveryTests
{
    private const ulong Base = 0x190000000, Scroll = 0x190001000, MirrorBase = 0x190002000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var vector2 = app.GetAssemblyByName("UnityEngine.CoreModule")!.GetTypeByFullName("UnityEngine.Vector2")!;
        var sys = app.SystemTypes;

        var gui = gameAsm.InjectType("Repro", "Gui", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        panel.InjectFieldContext("weight", sys.SystemSingleType, FieldAttributes.Public).Offset = 0x60;
        panel.InjectFieldContext("scrollPosition", vector2, FieldAttributes.Public).Offset = 0x78;
        panel.InjectFieldContext("a", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x64;
        panel.InjectFieldContext("b", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x68;
        panel.InjectFieldContext("c", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x6C;

        app.MethodsByAddress[Scroll] = [gui.InjectMethodContext("Scroll", vector2, MethodAttributes.Public | MethodAttributes.Static, vector2)];
        panel.Methods.Add(new BytesMethod(panel, "Update", sys.SystemVoidType, Base, AssembleUpdate()));
        panel.Methods.Add(new BytesMethod(panel, "Mirror", sys.SystemVoidType, MirrorBase, AssembleMirror()));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    private IList<CilInstruction> Body => BodyOf("Update");

    private IList<CilInstruction> BodyOf(string method) => _recoveredPanel.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void BothHalvesAreStoredFromTheReturnedVector()
    {
        foreach (var component in new[] { "x", "y" })
        {
            var stores = Enumerable.Range(0, Body.Count).Where(i => IsVector2Field(Body[i], CilCode.Stfld, component)).ToList();

            Assert.That(stores, Has.Count.EqualTo(1), $"stores to {component}");

            // the value stored is the same member of the returned vector, not a number made out of it
            Assert.That(IsVector2Field(Body[stores[0] - 1], CilCode.Ldfld, component), Is.True, $"what is stored to {component}");
        }
    }

    [Test]
    public void WhatTheSlotHeldBeforeIsNotStored()
    {
        // the weight went into the slot only to be written over by the spill
        Assert.That(Body.Any(i => i.OpCode.Code == CilCode.Ldfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor field && field.Name == "weight"), Is.False);
    }

    [Test]
    public void NoNumberIsConvertedFromAStruct()
    {
        Assert.That(Body.Any(i => i.OpCode.Mnemonic.StartsWith("conv")), Is.False);
    }

    [Test]
    public void HalfOfTwoIntsStoredWholeIsStillTheSecondInt()
    {
        var body = BodyOf("Mirror");

        // this.c = this.b: the slot the second int went through holds the same bytes after the pair was stored again
        Assert.That(body.Count(i => i.OpCode.Code == CilCode.Stfld && FieldNamed(i, "c")), Is.EqualTo(1), "stores to c");
        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Ldfld && FieldNamed(i, "b")), Is.True, "reads b");
        Assert.That(body.Any(i => i.OpCode.Code is CilCode.Shr or CilCode.Shr_Un), Is.False, "shifts");
    }

    private static bool FieldNamed(CilInstruction instruction, string name) =>
        instruction.Operand is AsmResolver.DotNet.IFieldDescriptor field && field.Name == name;

    private static bool IsVector2Field(CilInstruction instruction, CilCode code, string name) =>
        instruction.OpCode.Code == code && instruction.Operand is AsmResolver.DotNet.IFieldDescriptor descriptor
        && descriptor.Name == name && descriptor.DeclaringType?.FullName == "UnityEngine.Vector2";

    private static byte[] AssembleUpdate()
    {
        var a = new Assembler(64);

        a.push(rsi);
        a.sub(rsp, 0x50);
        a.mov(rsi, rcx);

        // whatever lived at [rsp+44h] before the call
        a.movss(xmm0, __dword_ptr[rsi + 0x60]);
        a.movss(__dword_ptr[rsp + 0x44], xmm0);

        a.mov(rcx, __qword_ptr[rsi + 0x78]);
        a.xor(edx, edx);
        a.call(Scroll);

        // this.scrollPosition = Gui.Scroll(this.scrollPosition)
        a.mov(__qword_ptr[rsp + 0x40], rax);
        a.movss(xmm0, __dword_ptr[rsp + 0x44]);
        a.movss(__dword_ptr[rsi + 0x7C], xmm0);
        a.mov(__dword_ptr[rsi + 0x78], eax);

        a.add(rsp, 0x50);
        a.pop(rsi);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), Base);
        return stream.ToArray();
    }

    private static byte[] AssembleMirror()
    {
        var a = new Assembler(64);

        a.push(rsi);
        a.sub(rsp, 0x50);
        a.mov(rsi, rcx);

        // a pair of ints put together on the stack, loaded as the eight bytes they are and stored again
        a.mov(eax, __dword_ptr[rsi + 0x64]);
        a.mov(__dword_ptr[rsp + 0x54], eax);
        a.mov(edx, __dword_ptr[rsi + 0x68]);
        a.mov(__dword_ptr[rsp + 0x58], edx);
        a.mov(rax, __qword_ptr[rsp + 0x54]);
        a.mov(__qword_ptr[rsp + 0x54], rax);

        // this.c = the second of them
        a.mov(ecx, __dword_ptr[rsp + 0x58]);
        a.mov(__dword_ptr[rsi + 0x6C], ecx);

        a.add(rsp, 0x50);
        a.pop(rsi);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), MirrorBase);
        return stream.ToArray();
    }

    private sealed class BytesMethod : InjectedMethodAnalysisContext
    {
        private readonly ulong _address;

        public BytesMethod(TypeAnalysisContext parent, string name, TypeAnalysisContext returnType, ulong address, byte[] body)
            : base(parent, name, returnType, MethodAttributes.Public, [], [])
        {
            _address = address;
            RawBytes = new BinarySlice(body);
        }

        public override ulong UnderlyingPointer => _address;
    }
}
