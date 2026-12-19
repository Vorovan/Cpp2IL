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
using FieldAttributes = System.Reflection.FieldAttributes;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A struct is copied several members at a time: a movq takes the x and y of a Vector3 together and a movups all
/// four floats of a Quaternion. The load of the pair resolves to the member that starts at the offset, and storing
/// it whole to the field makes "smooth = (Vector3)position.x". The copy has to be written as what it is, and only
/// where both sides agree on the members the bytes are made of.
/// </summary>
public class WideCopyRecoveryTests
{
    private const ulong CopyPositionAt = 0x190000000, CopyRotationAt = 0x190001000, CopyScrollAt = 0x190002000, CopyCountsAt = 0x190003000,
        PassSmoothAt = 0x190004000, PassRotationAt = 0x190005000, PlaceAt = 0x190006000, TurnAt = 0x190007000, GetRotationAt = 0x190008000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var core = app.GetAssemblyByName("UnityEngine.CoreModule")!;
        var vector2 = core.GetTypeByFullName("UnityEngine.Vector2")!;
        var vector3 = core.GetTypeByFullName("UnityEngine.Vector3")!;
        var quaternion = core.GetTypeByFullName("UnityEngine.Quaternion")!;
        var sys = app.SystemTypes;

        var gui = gameAsm.InjectType("Repro", "Gui", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        panel.InjectFieldContext("smooth", vector3, FieldAttributes.Public).Offset = 0xCC;
        panel.InjectFieldContext("rotation", quaternion, FieldAttributes.Public).Offset = 0xE0;
        panel.InjectFieldContext("a", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x64;
        panel.InjectFieldContext("b", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x68;
        panel.InjectFieldContext("scroll", vector2, FieldAttributes.Public).Offset = 0x78;
        panel.InjectFieldContext("previousScroll", vector2, FieldAttributes.Public).Offset = 0x80;

        app.MethodsByAddress[PlaceAt] = [gui.InjectMethodContext("Place", sys.SystemVoidType, MethodAttributes.Public | MethodAttributes.Static, vector3)];
        app.MethodsByAddress[TurnAt] = [gui.InjectMethodContext("Turn", sys.SystemVoidType, MethodAttributes.Public | MethodAttributes.Static, quaternion)];

        panel.Methods.Add(new BytesMethod(panel, "CopyPosition", CopyPositionAt, AssembleCopyPosition(), sys.SystemVoidType, [vector3], ["position"]));
        panel.Methods.Add(new BytesMethod(panel, "CopyRotation", CopyRotationAt, AssembleCopyRotation(), sys.SystemVoidType, [quaternion], ["value"]));
        panel.Methods.Add(new BytesMethod(panel, "CopyScroll", CopyScrollAt, AssembleCopyScroll(), sys.SystemVoidType, [], []));
        panel.Methods.Add(new BytesMethod(panel, "CopyCounts", CopyCountsAt, AssembleCopyCounts(), sys.SystemVoidType, [], []));
        panel.Methods.Add(new BytesMethod(panel, "PassSmooth", PassSmoothAt, AssemblePassSmooth(), sys.SystemVoidType, [], []));
        panel.Methods.Add(new BytesMethod(panel, "PassRotation", PassRotationAt, AssemblePassRotation(), sys.SystemVoidType, [], []));
        panel.Methods.Add(new BytesMethod(panel, "GetRotation", GetRotationAt, AssembleGetRotation(), quaternion, [], []));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    private IList<CilInstruction> BodyOf(string method) => _recoveredPanel.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void TwelveBytesCopiedAsEightAndFourAreThreeMemberCopies()
    {
        var body = BodyOf("CopyPosition");

        foreach (var member in new[] { "x", "y", "z" })
        {
            var stores = Enumerable.Range(0, body.Count).Where(i => IsField(body[i], CilCode.Stfld, "UnityEngine.Vector3", member)).ToList();

            Assert.That(stores, Has.Count.EqualTo(1), $"stores to {member}");
            Assert.That(IsField(body[stores[0] - 1], CilCode.Ldfld, "UnityEngine.Vector3", member), Is.True, $"what is stored to {member}");
        }

        Assert.That(body.Any(i => i.OpCode.Mnemonic.StartsWith("conv")), Is.False, "conversions");
    }

    [Test]
    public void SixteenBytesCopiedAtOnceAreTheWholeStruct()
    {
        var body = BodyOf("CopyRotation");

        Assert.That(body.Count(i => i.OpCode.Code == CilCode.Stfld && FieldNamed(i, "rotation")), Is.EqualTo(1), "stores to rotation");

        // what is stored is the argument, not one of its members
        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Ldfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor { DeclaringType.FullName: "UnityEngine.Quaternion" }), Is.False, "members read");
        Assert.That(body.Any(i => i.OpCode.Mnemonic.StartsWith("conv")), Is.False, "conversions");
    }

    [Test]
    public void FieldsOfTheSameStructStayOneCopy()
    {
        var body = BodyOf("CopyScroll");

        Assert.That(body.Count(i => i.OpCode.Code == CilCode.Stfld && FieldNamed(i, "scroll")), Is.EqualTo(1), "stores to scroll");
        Assert.That(body.Count(i => i.OpCode.Code == CilCode.Ldfld && FieldNamed(i, "previousScroll")), Is.EqualTo(1), "reads of previousScroll");
        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Stfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor { DeclaringType.FullName: "UnityEngine.Vector2" }), Is.False, "members stored");
    }

    [Test]
    public void IntsAreNotCopiedIntoFloatsMemberByMember()
    {
        var body = BodyOf("CopyCounts");

        // bytes that are two ints on one side and two floats on the other are not a pair of assignments
        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Stfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor { DeclaringType.FullName: "UnityEngine.Vector2" }), Is.False, "members stored");
    }

    [Test]
    public void AVector3CopiedToTheStackInTwoMovesIsPassedWhole()
    {
        var body = BodyOf("PassSmooth");

        // Gui.Place(this.smooth): the argument is put together out of the three members, as it is in the field
        foreach (var member in new[] { "x", "y", "z" })
        {
            var stores = Enumerable.Range(0, body.Count).Where(i => IsField(body[i], CilCode.Stfld, "UnityEngine.Vector3", member)).ToList();

            Assert.That(stores, Has.Count.EqualTo(1), $"stores to {member}");
            Assert.That(IsField(body[stores[0] - 1], CilCode.Ldfld, "UnityEngine.Vector3", member), Is.True, $"what is stored to {member}");
        }

        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Call && i.Operand is AsmResolver.DotNet.IMethodDescriptor method && method.Name == "Place"), Is.True, "the call");
        Assert.That(body.Any(i => i.OpCode.Mnemonic.StartsWith("conv")), Is.False, "conversions");
    }

    [Test]
    public void AQuaternionCopiedToTheStackInOneMoveIsPassedWhole()
    {
        var body = BodyOf("PassRotation");

        foreach (var member in new[] { "x", "y", "z", "w" })
            Assert.That(body.Count(i => IsField(i, CilCode.Stfld, "UnityEngine.Quaternion", member)), Is.EqualTo(1), $"stores to {member}");

        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Call && i.Operand is AsmResolver.DotNet.IMethodDescriptor method && method.Name == "Turn"), Is.True, "the call");
    }

    [Test]
    public void AStructReturnedFromAFieldIsNotTakenApartAndPutTogether()
    {
        var body = BodyOf("GetRotation");

        // return this.rotation: sixteen bytes into the buffer for the result, which is the whole struct
        Assert.That(body.Count(i => i.OpCode.Code == CilCode.Ldfld && FieldNamed(i, "rotation")), Is.EqualTo(1), "reads of rotation");
        Assert.That(body.Any(i => i.OpCode.Code is CilCode.Stfld or CilCode.Ldfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor { DeclaringType.FullName: "UnityEngine.Quaternion" }), Is.False, "members");
    }

    private static bool FieldNamed(CilInstruction instruction, string name) =>
        instruction.Operand is AsmResolver.DotNet.IFieldDescriptor field && field.Name == name;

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

    private static byte[] AssembleCopyPosition() => Assemble(CopyPositionAt, a =>
    {
        // this.smooth = position: the first eight bytes together, then the last four
        a.movq(xmm0, __qword_ptr[rdx]);
        a.mov(eax, __dword_ptr[rdx + 8]);
        a.movq(__qword_ptr[rcx + 0xCC], xmm0);
        a.mov(__dword_ptr[rcx + 0xD4], eax);
        a.ret();
    });

    private static byte[] AssembleCopyRotation() => Assemble(CopyRotationAt, a =>
    {
        // this.rotation = value
        a.movups(xmm0, __xmmword_ptr[rdx]);
        a.movups(__xmmword_ptr[rcx + 0xE0], xmm0);
        a.ret();
    });

    private static byte[] AssembleCopyScroll() => Assemble(CopyScrollAt, a =>
    {
        // this.scroll = this.previousScroll
        a.movq(xmm0, __qword_ptr[rcx + 0x80]);
        a.movq(__qword_ptr[rcx + 0x78], xmm0);
        a.ret();
    });

    private static byte[] AssembleCopyCounts() => Assemble(CopyCountsAt, a =>
    {
        // the two ints a and b, stored over the two floats of scroll
        a.movq(xmm0, __qword_ptr[rcx + 0x64]);
        a.movq(__qword_ptr[rcx + 0x78], xmm0);
        a.ret();
    });

    private static byte[] AssemblePassSmooth() => Assemble(PassSmoothAt, a =>
    {
        // Gui.Place(this.smooth): copied to the stack as eight bytes and four, and passed by address
        a.sub(rsp, 0x38);
        a.movq(xmm0, __qword_ptr[rcx + 0xCC]);
        a.mov(eax, __dword_ptr[rcx + 0xD4]);
        a.movq(__qword_ptr[rsp + 0x20], xmm0);
        a.mov(__dword_ptr[rsp + 0x28], eax);
        a.lea(rcx, __[rsp + 0x20]);
        a.call(PlaceAt);
        a.add(rsp, 0x38);
        a.ret();
    });

    private static byte[] AssemblePassRotation() => Assemble(PassRotationAt, a =>
    {
        // Gui.Turn(this.rotation): all sixteen bytes in one move
        a.sub(rsp, 0x38);
        a.movups(xmm0, __xmmword_ptr[rcx + 0xE0]);
        a.movups(__xmmword_ptr[rsp + 0x20], xmm0);
        a.lea(rcx, __[rsp + 0x20]);
        a.call(TurnAt);
        a.add(rsp, 0x38);
        a.ret();
    });

    private static byte[] AssembleGetRotation() => Assemble(GetRotationAt, a =>
    {
        // Quaternion GetRotation() => this.rotation, where the result goes to the buffer the caller passed in rcx
        a.movups(xmm0, __xmmword_ptr[rdx + 0xE0]);
        a.movups(__xmmword_ptr[rcx], xmm0);
        a.mov(rax, rcx);
        a.ret();
    });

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
