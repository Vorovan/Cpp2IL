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
/// Comparing two floats for equality takes a parity jump as well as the jump on the zero flag, because an unordered
/// result (a NaN) sets the zero flag. The comparison the branch becomes already puts a NaN where the language does, so
/// that jump has no code of its own, and reporting it as an instruction that is not implemented was noise at every
/// such comparison. A parity jump that is anything else still is reported.
/// </summary>
public class NanGuardTests
{
    private const ulong EqualAt = 0x1B0000000, NotEqualAt = 0x1B0001000, EqualToTheBranchAt = 0x1B0002000, IsNaNAt = 0x1B0003000;

    private AsmResolver.DotNet.TypeDefinition _recovered = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var sys = app.SystemTypes;

        var gate = gameAsm.InjectType("Repro", "Gate", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        gate.InjectFieldContext("flag", sys.SystemInt32Type, FieldAttributes.Public).Offset = 0x30;

        gate.Methods.Add(new BytesMethod(gate, "Equal", EqualAt, AssembleEqual(), sys.SystemVoidType, [sys.SystemSingleType, sys.SystemSingleType], ["a", "b"]));
        gate.Methods.Add(new BytesMethod(gate, "NotEqual", NotEqualAt, AssembleNotEqual(), sys.SystemVoidType, [sys.SystemSingleType, sys.SystemSingleType], ["a", "b"]));
        gate.Methods.Add(new BytesMethod(gate, "EqualToTheBranch", EqualToTheBranchAt, AssembleEqualToTheBranch(), sys.SystemVoidType, [sys.SystemSingleType, sys.SystemSingleType], ["a", "b"]));
        gate.Methods.Add(new BytesMethod(gate, "IsNaN", IsNaNAt, AssembleIsNaN(), sys.SystemVoidType, [sys.SystemSingleType], ["a"]));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recovered = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Gate");
    }

    private IList<CilInstruction> BodyOf(string method) => _recovered.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void TheParityJumpBeforeTheSameTargetIsNotReported()
    {
        var body = BodyOf("Equal");

        Assert.That(ReportsParityJump(body), Is.False, "reported");
        Assert.That(StoresFlag(body), Is.True, "the store the comparison guards");
    }

    [Test]
    public void TheParityJumpOfAnInequalityIsNotReported()
    {
        var body = BodyOf("NotEqual");

        Assert.That(ReportsParityJump(body), Is.False, "reported");
        Assert.That(StoresFlag(body), Is.True, "the store the comparison guards");
    }

    [Test]
    public void TheParityJumpThatSkipsTheEqualityBranchIsNotReported()
    {
        var body = BodyOf("EqualToTheBranch");

        Assert.That(ReportsParityJump(body), Is.False, "reported");
        Assert.That(StoresFlag(body), Is.True, "the store the comparison guards");
    }

    [Test]
    public void ATestForNaNOnItsOwnIsStillReported()
    {
        // nothing after it is a comparison for equality, so there is no branch that already stands for it
        Assert.That(ReportsParityJump(BodyOf("IsNaN")), Is.True, "reported");
    }

    private static bool ReportsParityJump(IList<CilInstruction> body) =>
        body.Any(i => i.OpCode.Code == CilCode.Ldstr && i.Operand is string text && text.Contains("jp ", StringComparison.Ordinal));

    private static bool StoresFlag(IList<CilInstruction> body) =>
        body.Any(i => i.OpCode.Code == CilCode.Stfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor field && field.Name == "flag");

    private static byte[] Assemble(ulong at, Action<Assembler> body)
    {
        var a = new Assembler(64);
        body(a);

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), at);
        return stream.ToArray();
    }

    // if (a == b) flag = 1; this is in rcx, so a and b are in xmm1 and xmm2
    private static byte[] AssembleEqual() => Assemble(EqualAt, a =>
    {
        var end = a.CreateLabel();
        a.ucomiss(xmm1, xmm2);
        a.jp(end);
        a.jne(end);
        a.mov(__dword_ptr[rcx + 0x30], 1);
        a.Label(ref end);
        a.ret();
    });

    // if (a != b) flag = 1;
    private static byte[] AssembleNotEqual() => Assemble(NotEqualAt, a =>
    {
        var different = a.CreateLabel();
        var end = a.CreateLabel();
        a.ucomiss(xmm1, xmm2);
        a.jp(different);
        a.jne(different);
        a.jmp(end);
        a.Label(ref different);
        a.mov(__dword_ptr[rcx + 0x30], 1);
        a.Label(ref end);
        a.ret();
    });

    // if (a == b) flag = 1; with the branch to the store and the parity jump to the instruction after it
    private static byte[] AssembleEqualToTheBranch() => Assemble(EqualToTheBranchAt, a =>
    {
        var equal = a.CreateLabel();
        var after = a.CreateLabel();
        a.ucomiss(xmm1, xmm2);
        a.jp(after);
        a.je(equal);
        a.Label(ref after);
        a.ret();
        a.Label(ref equal);
        a.mov(__dword_ptr[rcx + 0x30], 1);
        a.ret();
    });

    // if (float.IsNaN(a)) flag = 1;
    private static byte[] AssembleIsNaN() => Assemble(IsNaNAt, a =>
    {
        var nan = a.CreateLabel();
        a.ucomiss(xmm1, xmm1);
        a.jp(nan);
        a.ret();
        a.Label(ref nan);
        a.mov(__dword_ptr[rcx + 0x30], 1);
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
