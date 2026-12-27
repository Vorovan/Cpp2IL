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
/// sqrtss and sqrtsd have no instruction to become in CIL, so the root of a value was dropped and whatever the
/// register held before was used in its place. A game gets a square root from System.Math.Sqrt, a single through a
/// double and back, so that is the code the instruction is written as.
/// </summary>
public class SquareRootRecoveryTests
{
    private const ulong RootOfAt = 0x1A0000000, RootOfDoubleAt = 0x1A0001000, RootOfFieldAt = 0x1A0002000, LengthAt = 0x1A0003000,
        RootOfVexAt = 0x1A0004000;

    private AsmResolver.DotNet.TypeDefinition _recovered = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var sys = app.SystemTypes;

        var calc = gameAsm.InjectType("Repro", "Calc", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        calc.InjectFieldContext("value", sys.SystemSingleType, FieldAttributes.Public).Offset = 0x20;
        calc.InjectFieldContext("result", sys.SystemSingleType, FieldAttributes.Public).Offset = 0x24;
        calc.InjectFieldContext("resultDouble", sys.SystemDoubleType, FieldAttributes.Public).Offset = 0x28;

        calc.Methods.Add(new BytesMethod(calc, "RootOf", RootOfAt, AssembleRootOf(), sys.SystemVoidType, [sys.SystemSingleType], ["x"]));
        calc.Methods.Add(new BytesMethod(calc, "RootOfDouble", RootOfDoubleAt, AssembleRootOfDouble(), sys.SystemVoidType, [sys.SystemDoubleType], ["x"]));
        calc.Methods.Add(new BytesMethod(calc, "RootOfField", RootOfFieldAt, AssembleRootOfField(), sys.SystemVoidType, [], []));
        calc.Methods.Add(new BytesMethod(calc, "Length", LengthAt, AssembleLength(), sys.SystemVoidType, [sys.SystemSingleType, sys.SystemSingleType], ["x", "y"]));
        calc.Methods.Add(new BytesMethod(calc, "RootOfVex", RootOfVexAt, AssembleRootOfVex(), sys.SystemVoidType, [sys.SystemSingleType], ["x"]));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recovered = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Calc");
    }

    private IList<CilInstruction> BodyOf(string method) => _recovered.Methods.First(m => m.Name == method).CilMethodBody!.Instructions;

    [Test]
    public void ARootOfASingleGoesThroughADouble()
    {
        var body = BodyOf("RootOf");
        var call = SquareRootCall(body);

        // (float)Math.Sqrt((double)x)
        Assert.That(body.Take(call).Any(i => i.OpCode.Code == CilCode.Conv_R8), Is.True, "widened before");
        Assert.That(body.Skip(call).Any(i => i.OpCode.Code == CilCode.Conv_R4), Is.True, "narrowed after");
        Assert.That(StoredAfter(body, call, "result"), Is.True, "the root is what is stored");
        Assert.That(NotImplementedIn(body), Is.False, "left as not implemented");
    }

    [Test]
    public void ARootOfADoubleIsTheCallItself()
    {
        var body = BodyOf("RootOfDouble");

        SquareRootCall(body);

        Assert.That(body.Any(i => i.OpCode.Code is CilCode.Conv_R4 or CilCode.Conv_R8), Is.False, "conversions");
        Assert.That(StoredAfter(body, SquareRootCall(body), "resultDouble"), Is.True, "the root is what is stored");
        Assert.That(NotImplementedIn(body), Is.False, "left as not implemented");
    }

    [Test]
    public void TheRootOfAFieldIsTheRootOfWhatIsRead()
    {
        var body = BodyOf("RootOfField");
        var call = SquareRootCall(body);

        Assert.That(body.Take(call).Any(i => i.OpCode.Code == CilCode.Ldfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor field && field.Name == "value"), Is.True, "the field is read before the call");
        Assert.That(body.Take(call).Any(i => i.OpCode.Code == CilCode.Conv_R8), Is.True, "widened before");
        Assert.That(body.Skip(call).Any(i => i.OpCode.Code == CilCode.Conv_R4), Is.True, "narrowed after");
        Assert.That(StoredAfter(body, call, "result"), Is.True, "the root is what is stored");
    }

    [Test]
    public void TheLengthOfAVectorKeepsWhatIsUnderTheRoot()
    {
        var body = BodyOf("Length");
        var call = SquareRootCall(body);

        // x * x + y * y is worked out before the root is taken, not dropped with it
        Assert.That(body.Take(call).Count(i => i.OpCode.Code == CilCode.Mul), Is.EqualTo(2), "products before the call");
        Assert.That(body.Take(call).Count(i => i.OpCode.Code == CilCode.Add), Is.EqualTo(1), "sum before the call");
        Assert.That(body.Skip(call).Any(i => i.OpCode.Code == CilCode.Conv_R4), Is.True, "narrowed after");
        Assert.That(StoredAfter(body, call, "result"), Is.True, "the root is what is stored");
    }

    [Test]
    public void TheVexFormTakesTheRootOfItsLastOperand()
    {
        var body = BodyOf("RootOfVex");
        var call = SquareRootCall(body);

        Assert.That(body.Take(call).Any(i => i.OpCode.Code == CilCode.Conv_R8), Is.True, "widened before");
        Assert.That(StoredAfter(body, call, "result"), Is.True, "the root is what is stored");
        Assert.That(NotImplementedIn(body), Is.False, "left as not implemented");
    }

    private static bool StoredAfter(IList<CilInstruction> body, int call, string field) =>
        body.Skip(call).Any(i => i.OpCode.Code == CilCode.Stfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor descriptor && descriptor.Name == field);

    /// <summary>The index of the one call to System.Math.Sqrt</summary>
    private static int SquareRootCall(IList<CilInstruction> body)
    {
        var calls = Enumerable.Range(0, body.Count)
            .Where(i => body[i].OpCode.Code == CilCode.Call && body[i].Operand is AsmResolver.DotNet.IMethodDescriptor { DeclaringType.FullName: "System.Math" } method && method.Name == "Sqrt")
            .ToList();

        Assert.That(calls, Has.Count.EqualTo(1), "calls of System.Math.Sqrt");
        return calls[0];
    }

    private static bool NotImplementedIn(IList<CilInstruction> body) =>
        body.Any(i => i.OpCode.Code == CilCode.Ldstr && i.Operand is string text && text.Contains("sqrt", StringComparison.OrdinalIgnoreCase));

    private static byte[] Assemble(ulong at, Action<Assembler> body)
    {
        var a = new Assembler(64);
        body(a);

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), at);
        return stream.ToArray();
    }

    // void RootOf(float x) { result = (float)Math.Sqrt(x); }: this is in rcx, so x is in xmm1
    private static byte[] AssembleRootOf() => Assemble(RootOfAt, a =>
    {
        a.sqrtss(xmm0, xmm1);
        a.movss(__dword_ptr[rcx + 0x24], xmm0);
        a.ret();
    });

    private static byte[] AssembleRootOfDouble() => Assemble(RootOfDoubleAt, a =>
    {
        a.sqrtsd(xmm0, xmm1);
        a.movsd(__qword_ptr[rcx + 0x28], xmm0);
        a.ret();
    });

    private static byte[] AssembleRootOfField() => Assemble(RootOfFieldAt, a =>
    {
        // result = Mathf.Sqrt(value), with the root taken straight from memory
        a.sqrtss(xmm0, __dword_ptr[rcx + 0x20]);
        a.movss(__dword_ptr[rcx + 0x24], xmm0);
        a.ret();
    });

    private static byte[] AssembleLength() => Assemble(LengthAt, a =>
    {
        // result = Mathf.Sqrt(x * x + y * y)
        a.mulss(xmm1, xmm1);
        a.mulss(xmm2, xmm2);
        a.addss(xmm1, xmm2);
        a.sqrtss(xmm0, xmm1);
        a.movss(__dword_ptr[rcx + 0x24], xmm0);
        a.ret();
    });

    private static byte[] AssembleRootOfVex() => Assemble(RootOfVexAt, a =>
    {
        // the form with a third operand takes the root of the last one and keeps the upper lanes of the middle one
        a.vsqrtss(xmm0, xmm0, xmm1);
        a.movss(__dword_ptr[rcx + 0x24], xmm0);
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
