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
/// End to end: the machine code of a Unity game method that builds Vector3s and Vector2Ints out of bytes of an array
/// (SSE unpacks, struct pieces written to the stack and passed by address, movss into the middle of a nested struct),
/// recovered as IL. The method is assembled here from its listing and put in a test game under invented types, so
/// the callees and fields stand in for the game's own.
/// </summary>
public class ByteVectorRecoveryTests
{
    private const ulong Base = 0x190000000, GetRadar = 0x190001000, SetSize = 0x190002000, Create = 0x190003000,
        ThrowNull = 0x190004000, ThrowRange = 0x190005000;

    private AsmResolver.DotNet.MethodDefinition _recovered = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var unity = app.GetAssemblyByName("UnityEngine.CoreModule")!;
        var vector3 = unity.GetTypeByFullName("UnityEngine.Vector3")!;
        var vector2Int = unity.GetTypeByFullName("UnityEngine.Vector2Int")!;
        var gameObject = unity.GetTypeByFullName("UnityEngine.GameObject")!;
        var sys = app.SystemTypes;

        InjectedTypeAnalysisContext Class(string name) => gameAsm.InjectType("Repro", name, sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        void Field(InjectedTypeAnalysisContext type, string name, TypeAnalysisContext fieldType, int offset)
            => type.InjectFieldContext(name, fieldType, FieldAttributes.Public).Offset = offset;

        var radar = Class("MiniMapRadar");
        Field(radar, "team_pos", vector3.MakeSzArrayType(), 0x90);
        Field(radar, "base_pos", vector3, 0x98);
        var gui = Class("GuiRoot");
        var map = Class("Map");
        Field(map, "mly", vector2Int, 0x30);
        var holo = Class("HoloBase");
        var client = Class("Client");
        Field(client, "map", map, 0x68);
        Field(client, "mode", sys.SystemInt32Type, 0x70);
        Field(client, "goGui", gui, 0x98);

        app.MethodsByAddress[GetRadar] = [gui.InjectMethodContext("GetRadar", radar, MethodAttributes.Public)];
        app.MethodsByAddress[SetSize] = [map.InjectMethodContext("SetSize", sys.SystemVoidType, MethodAttributes.Public, vector2Int, vector2Int, vector2Int)];
        app.MethodsByAddress[Create] = [holo.InjectMethodContext("Create", gameObject, MethodAttributes.Public | MethodAttributes.Static, vector3, sys.SystemInt32Type)];

        // il2cpp's null and bounds check throw helpers, so the checks it injects are stripped as in the real method
        app.ThrowHelperNamesByAddress[ThrowNull] = "NullReferenceException";
        app.ThrowHelperNamesByAddress[ThrowRange] = "IndexOutOfRangeException";

        client.Methods.Add(new BytesMethod(client, "recv_myinfo", sys.SystemVoidType, [sys.SystemByteType.MakeSzArrayType(), sys.SystemInt32Type],
            ["buffer", "len"], Base, Assemble()));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recovered = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes
            .First(t => t.FullName == "Repro.Client").Methods.First(m => m.Name == "recv_myinfo");
    }

    private IList<CilInstruction> Body => _recovered.CilMethodBody!.Instructions;

    [Test]
    public void EveryByteOfTheBufferIsRead()
    {
        // buffer[4..15] are the four team positions, [16..18] the base position, [19..24] the three map sizes
        var indices = new SortedSet<int>();

        for (var i = 1; i < Body.Count; i++)
            if (Body[i].OpCode.Code is CilCode.Ldelem or CilCode.Ldelem_U1 && Body[i - 1].IsLdcI4())
                indices.Add(Body[i - 1].GetLdcI4Constant());

        Assert.That(indices, Is.EqualTo(Enumerable.Range(4, 21)));
    }

    [Test]
    public void EveryVectorComponentIsWritten()
    {
        // 4 team positions, base_pos and the two arguments to HoloBase.Create, each a Vector3
        Assert.That(FieldWrites("UnityEngine.Vector3", "x"), Is.EqualTo(7));
        Assert.That(FieldWrites("UnityEngine.Vector3", "y"), Is.EqualTo(7));
        Assert.That(FieldWrites("UnityEngine.Vector3", "z"), Is.EqualTo(7));

        // mly and the three arguments of Map.SetSize are Vector2Ints, but mly is passed on as the second one
        Assert.That(FieldWrites("UnityEngine.Vector2Int", "m_X"), Is.EqualTo(3));
        Assert.That(FieldWrites("UnityEngine.Vector2Int", "m_Y"), Is.EqualTo(3));
    }

    [Test]
    public void TheCallsAreAllThere()
    {
        var calls = Body.Where(i => i.OpCode.Code is CilCode.Call or CilCode.Callvirt)
            .Select(i => (i.Operand as AsmResolver.DotNet.IMethodDescriptor)?.Name?.ToString())
            .GroupBy(name => name)
            .ToDictionary(g => g.Key!, g => g.Count());

        Assert.That(calls["GetRadar"], Is.EqualTo(5));
        Assert.That(calls["SetSize"], Is.EqualTo(1));
        Assert.That(calls["Create"], Is.EqualTo(2));
    }

    [Test]
    public void NothingIsLeftUnresolved()
    {
        // an access the recovery cannot name becomes a diagnostic string; the analysis warnings that open the body
        // are about the stack of this hand-assembled method, whose throw blocks never return
        var diagnostics = Body.Where(i => i.OpCode.Code == CilCode.Ldstr).Select(i => (string?)i.Operand)
            .Where(text => text is not null && !text.StartsWith("Warning:"));

        Assert.That(diagnostics, Is.Empty);
    }

    private int FieldWrites(string declaringType, string field) =>
        Body.Count(i => i.OpCode.Code == CilCode.Stfld && i.Operand is AsmResolver.DotNet.IFieldDescriptor descriptor
            && descriptor.Name == field && descriptor.DeclaringType?.FullName == declaringType);

    private static byte[] Assemble()
    {
        var a = new Assembler(64);
        var lNull = a.CreateLabel("null_");
        var lOor = a.CreateLabel("oor_");

        a.push(rbx);
        a.push(rdi);
        a.sub(rsp, 0x58);
        a.mov(rbx, rdx);
        a.mov(rdi, rcx);
        a.mov(__qword_ptr[rsp + 0x70], rbp);
        a.mov(__qword_ptr[rsp + 0x80], rsi);
        a.mov(__qword_ptr[rsp + 0x50], r14);
        a.movaps(__xmmword_ptr[rsp + 0x40], xmm6);
        a.test(rbx, rbx);
        a.je(lNull);

        // team_pos[0..3] = (buffer[4 + 3i], buffer[5 + 3i], buffer[6 + 3i])
        for (var i = 0; i < 4; i++)
        {
            var first = 4 + 3 * i;
            for (var k = 0; k < 3; k++)
            {
                a.cmp(__dword_ptr[rbx + 0x18], first + k);
                a.jbe(lOor);
            }

            a.mov(rcx, __qword_ptr[rdi + 0x98]);
            a.test(rcx, rcx);
            a.je(lNull);
            a.movzx(eax, __word_ptr[rbx + 0x20 + first]);
            a.xor(edx, edx);
            a.movzx(esi, __byte_ptr[rbx + 0x20 + first + 2]);
            a.movd(xmm6, eax);
            a.call(GetRadar);
            a.test(rax, rax);
            a.je(lNull);
            a.mov(rcx, __qword_ptr[rax + 0x90]);
            a.xorps(xmm0, xmm0);
            a.movd(eax, xmm6);
            a.movzx(eax, ax);
            a.movd(xmm1, eax);
            a.punpcklbw(xmm1, xmm0);
            a.punpcklwd(xmm1, xmm0);
            a.cvtdq2ps(xmm2, xmm1);
            a.test(rcx, rcx);
            a.je(lNull);
            a.cmp(__dword_ptr[rcx + 0x18], i);
            a.movd(xmm1, esi);
            a.cvtdq2ps(xmm1, xmm1);
            a.jbe(lOor);
            a.movsd(xmm0, xmm2);
            a.movss(__dword_ptr[rcx + 0x28 + 12 * i], xmm1);
            a.movsd(__qword_ptr[rcx + 0x20 + 12 * i], xmm0);
        }

        for (var k = 16; k <= 24; k++)
        {
            a.cmp(__dword_ptr[rbx + 0x18], k);
            a.jbe(lOor);
        }

        a.movzx(eax, __word_ptr[rbx + 0x33]);
        a.xorps(xmm0, xmm0);
        a.mov(rdx, __qword_ptr[rdi + 0x68]);
        a.movd(xmm1, eax);
        a.movzx(eax, __word_ptr[rbx + 0x35]);
        a.punpcklbw(xmm1, xmm0);
        a.punpcklwd(xmm1, xmm0);
        a.movq(__qword_ptr[rsp + 0x30], xmm1);
        a.movd(xmm1, eax);
        a.punpcklbw(xmm1, xmm0);
        a.punpcklwd(xmm1, xmm0);
        a.movq(__qword_ptr[rsp + 0x78], xmm1);
        a.test(rdx, rdx);
        a.je(lNull);
        a.movzx(eax, __word_ptr[rbx + 0x37]);
        a.mov(rcx, rdx);
        a.mov(r8, __qword_ptr[rsp + 0x78]);
        a.movzx(esi, __byte_ptr[rbx + 0x30]);
        a.movzx(ebp, __byte_ptr[rbx + 0x31]);
        a.movzx(r14d, __byte_ptr[rbx + 0x32]);
        a.movd(xmm1, eax);
        a.punpcklbw(xmm1, xmm0);
        a.punpcklwd(xmm1, xmm0);
        a.movq(__qword_ptr[rsp + 0x78], xmm1);
        a.mov(r9, __qword_ptr[rsp + 0x78]);
        a.mov(__qword_ptr[rdx + 0x30], r8);
        a.mov(rdx, __qword_ptr[rsp + 0x30]);
        a.mov(__qword_ptr[rsp + 0x20], 0);
        a.call(SetSize);

        // component.base_pos = (buffer[16], buffer[17], buffer[18])
        a.mov(rcx, __qword_ptr[rdi + 0x98]);
        a.test(rcx, rcx);
        a.je(lNull);
        a.xor(edx, edx);
        a.call(GetRadar);
        a.test(rax, rax);
        a.je(lNull);
        a.mov(ebx, esi);
        a.movd(xmm1, ebp);
        a.cvtdq2ps(xmm1, xmm1);
        a.movd(xmm0, ebx);
        a.cvtdq2ps(xmm0, xmm0);
        a.movss(__dword_ptr[rax + 0x9c], xmm1);
        a.movss(__dword_ptr[rax + 0x98], xmm0);
        a.movd(xmm0, r14d);
        a.cvtdq2ps(xmm0, xmm0);
        a.movss(__dword_ptr[rax + 0xa0], xmm0);

        var lSecond = a.CreateLabel("second");
        a.cmp(__dword_ptr[rdi + 0x70], 0);
        a.jne(lSecond);
        a.movd(xmm0, ebx);
        a.lea(rcx, __[rsp + 0x30]);
        a.cvtdq2ps(xmm0, xmm0);
        a.xor(r8d, r8d);
        a.xor(edx, edx);
        a.movd(xmm1, ebp);
        a.movss(__dword_ptr[rsp + 0x30], xmm0);
        a.movd(xmm0, r14d);
        a.cvtdq2ps(xmm0, xmm0);
        a.cvtdq2ps(xmm1, xmm1);
        a.movss(__dword_ptr[rsp + 0x38], xmm0);
        a.movss(__dword_ptr[rsp + 0x34], xmm1);
        a.call(Create);

        a.Label(ref lSecond);
        var lEnd = a.CreateLabel("end_");
        a.cmp(__dword_ptr[rdi + 0x70], 9);
        a.jne(lEnd);
        a.movd(xmm0, ebx);
        a.lea(eax, __[rbp + 1]);
        a.cvtdq2ps(xmm0, xmm0);
        a.lea(rcx, __[rsp + 0x30]);
        a.xor(r8d, r8d);
        a.mov(edx, 9);
        a.movd(xmm1, eax);
        a.movss(__dword_ptr[rsp + 0x30], xmm0);
        a.movd(xmm0, r14d);
        a.cvtdq2ps(xmm0, xmm0);
        a.cvtdq2ps(xmm1, xmm1);
        a.movss(__dword_ptr[rsp + 0x38], xmm0);
        a.movss(__dword_ptr[rsp + 0x34], xmm1);
        a.call(Create);

        a.Label(ref lEnd);
        a.movaps(xmm6, __xmmword_ptr[rsp + 0x40]);
        a.mov(r14, __qword_ptr[rsp + 0x50]);
        a.mov(rsi, __qword_ptr[rsp + 0x80]);
        a.mov(rbp, __qword_ptr[rsp + 0x70]);
        a.add(rsp, 0x58);
        a.pop(rdi);
        a.pop(rbx);
        a.ret();

        a.Label(ref lNull);
        a.call(ThrowNull);
        a.int3();
        a.Label(ref lOor);
        a.call(ThrowRange);
        a.int3();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), Base);
        return stream.ToArray();
    }

    private sealed class BytesMethod : InjectedMethodAnalysisContext
    {
        private readonly ulong _address;

        public BytesMethod(TypeAnalysisContext parent, string name, TypeAnalysisContext returnType, TypeAnalysisContext[] parameterTypes,
            string[] parameterNames, ulong address, byte[] body) : base(parent, name, returnType, MethodAttributes.Public, parameterTypes, parameterNames)
        {
            _address = address;
            RawBytes = new BinarySlice(body);
        }

        public override ulong UnderlyingPointer => _address;
    }
}
