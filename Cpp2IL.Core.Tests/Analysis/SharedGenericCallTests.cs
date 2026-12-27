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
/// Every instantiation of a generic type over reference types runs one body, the one compiled for the shared form of the
/// type, so a call to <c>List&lt;GameObject&gt;.get_Item</c> goes to the address of the code of <c>List&lt;T&gt;.get_Item</c>. Other members
/// can have the very same code at that address too, an explicit interface implementation among them, and the call
/// is of the member the receiver has, on the type the receiver is.
/// </summary>
public class SharedGenericCallTests
{
    private const ulong ReadAt = 0x190000000;

    private AsmResolver.DotNet.TypeDefinition _recoveredPanel = null!;
    private ulong _sharedGetItem;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2022Game();

        var mscorlib = app.GetAssemblyByName("mscorlib")!;
        var list = mscorlib.GetTypeByFullName("System.Collections.Generic.List`1")!;
        var sys = app.SystemTypes;

        // The code of List<T>.get_Item, which is what every List<reference type> runs. The explicit IList.get_Item has the same code
        _sharedGetItem = list.Methods.First(m => m.Name == "get_Item").UnderlyingPointer;
        Assert.That(app.MethodsByAddress[_sharedGetItem], Has.Count.GreaterThan(1), "methods at the address");

        var gameAsm = app.InjectAssembly("Assembly-CSharp");
        var panel = gameAsm.InjectType("Repro", "Panel", sys.SystemObjectType, TypeAttributes.Public | TypeAttributes.Class);
        var listOfStrings = list.MakeGenericInstanceType([sys.SystemStringType]);

        panel.Methods.Add(new BytesMethod(panel, "Read", ReadAt, AssembleRead(_sharedGetItem), sys.SystemStringType, [listOfStrings, sys.SystemInt32Type], ["names", "index"]));

        var assemblies = new AsmResolverDllOutputFormatIlRecovery().BuildAssemblies(app);

        _recoveredPanel = assemblies.First(a => a.Name == "Assembly-CSharp").ManifestModule!.TopLevelTypes.First(t => t.FullName == "Repro.Panel");
    }

    [Test]
    public void TheCallThroughASharedBodyIsToTheMemberOfTheReceiversOwnType()
    {
        var body = _recoveredPanel.Methods.First(m => m.Name == "Read").CilMethodBody!.Instructions;

        var call = body.SingleOrDefault(i => i.OpCode.Code is CilCode.Call or CilCode.Callvirt);
        Assert.That(call, Is.Not.Null, "the call");

        var callee = (AsmResolver.DotNet.IMethodDescriptor)call!.Operand!;
        Assert.That(callee.Name, Is.EqualTo("get_Item"), "the public indexer, not the explicit IList.get_Item that shares its code");
        Assert.That(callee.DeclaringType?.FullName, Is.EqualTo("System.Collections.Generic.List`1<System.String>"), "declared by what the list really is");

        Assert.That(body.Any(i => i.OpCode.Code == CilCode.Ldstr && i.Operand is string text && text.Contains("not found")), Is.False, "a call that could not be found");
    }

    private static byte[] AssembleRead(ulong target)
    {
        var a = new Assembler(64);

        // return names[index]
        a.sub(rsp, 0x28);
        a.call(target);
        a.add(rsp, 0x28);
        a.ret();

        var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), ReadAt);
        return stream.ToArray();
    }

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
