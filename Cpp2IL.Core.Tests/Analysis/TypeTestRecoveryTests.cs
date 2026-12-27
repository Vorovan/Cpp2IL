using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.ISIL;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// An object that is tested against an interface goes through il2cpp's IsInst, a function that is found in the binary by what
/// the compiled code of the game does with it, and that comes out as an Isinst (the as operator) or a Castclass (the cast that
/// throws), with the stores into arrays losing the check of what is stored.
/// </summary>
[TestFixtureSource(nameof(Games))]
public class TypeTestRecoveryTests(Func<ApplicationAnalysisContext> loader, ulong isInst, ulong initializerInline)
{
    // The loader, the address of il2cpp::vm::Object::IsInst (named in the PDB of the games that have one), and the address of the
    // initializer of runtime metadata that hands the value back, which games of the version that lazily initialize metadata have
    private static IEnumerable<TestFixtureData> Games()
    {
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2019Game, 0x1800E7400UL, 0UL).SetArgDisplayNames("2019");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2022Game, 0x180086E20UL, 0x18009EB00UL).SetArgDisplayNames("2022");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimpleV106Game, 0x180380FF0UL, 0x1803480D0UL).SetArgDisplayNames("6000.5");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple6000_6Game, 0x180203CF0UL, 0x1801CA9C0UL).SetArgDisplayNames("6000.6");
    }

    private ApplicationAnalysisContext _app = null!;

    [OneTimeSetUp]
    public void Load()
    {
        Cpp2IlApi.ResetInternalState();
        _app = loader();
    }

    [OneTimeTearDown]
    public void Release()
    {
        _app = null!;
        GC.Collect();
    }

    private MethodAnalysisContext AnalyzeCorlibMethod(string type, string name, Func<MethodAnalysisContext, bool> overload)
    {
        var method = _app.GetAssemblyByName("mscorlib")!.GetTypeByFullName(type)!.Methods.First(m => m.Name == name && overload(m));
        method.Analyze();
        return method;
    }

    [Test]
    public void IsInstIsFoundByHowTheGameUsesIt()
    {
        var keyFunctions = _app.GetOrCreateKeyFunctionAddresses();

        Assert.That(keyFunctions.il2cpp_vm_object_is_inst, Is.EqualTo(isInst), "il2cpp::vm::Object::IsInst, not Object::GetType that the managed IsInstanceOfType ends with");
        Assert.That(keyFunctions.il2cpp_codegen_initialize_runtime_metadata_inline, Is.EqualTo(initializerInline), "the initializer that hands the value back");
    }

    [Test]
    public void ACallThroughATrampolineIsACallOfTheKeyFunctionBehindIt()
    {
        if (initializerInline == 0)
            Assert.Ignore("the game has no such initializer");

        var keyFunctions = _app.GetOrCreateKeyFunctionAddresses();

        // The initializer is found as the trampoline code calls, and what the trampoline leads to is where the call is recognised
        var behind = keyFunctions.ResolveTrampoline(initializerInline);
        Assert.That(behind, Is.Not.EqualTo(initializerInline), "a trampoline");

        Assert.That(keyFunctions.IsCallTo(behind, initializerInline), Is.True);
        Assert.That(keyFunctions.IsKeyFunctionAddress(behind), Is.True);
        Assert.That(keyFunctions.TryGetKeyFunctionName(behind, out var name), Is.True);
        Assert.That(name, Is.EqualTo(nameof(keyFunctions.il2cpp_codegen_initialize_runtime_metadata_inline)));

        Assert.That(keyFunctions.IsCallTo(behind + 1, initializerInline), Is.False, "nothing else is");
    }

    [Test]
    public void AnAsOperatorOnAnInterfaceIsAnIsinstOfTheInterface()
    {
        // IComparable ia = a as IComparable; ... IComparable ib = b as IComparable;
        var compare = AnalyzeCorlibMethod("System.Collections.Comparer", "Compare", m => m.Parameters.Count == 2);

        var tests = compare.ControlFlowGraph!.Instructions.Where(i => i.OpCode == OpCode.Isinst).ToList();

        Assert.That(tests, Has.Count.EqualTo(2), "the two as operators");
        Assert.That(tests.Select(t => (t.Operands[1] as TypeAnalysisContext)?.FullName), Is.All.EqualTo("System.IComparable"), "tested for");
        Assert.That(tests.Select(t => (t.Operands[0] as LocalVariable)?.Type?.FullName), Is.All.EqualTo("System.IComparable"), "and what comes out is of that type");
        Assert.That(compare.ControlFlowGraph.Instructions.Any(i => i.OpCode == OpCode.Call && i.Operands[0] is StringLiteral), Is.False, "no call of a function that was only known by its name");
    }

    [Test]
    public void AStoreIntoAnArrayOfObjectsHasNoCheckOfTheElementType()
    {
        // _items[_size] = value; whose check that the value is of the type of the elements is what IL's stelem does by itself
        var add = AnalyzeCorlibMethod("System.Collections.ArrayList", "Add", m => m.Parameters.Count == 1);

        var instructions = add.ControlFlowGraph!.Instructions.ToList();

        Assert.That(instructions.Any(i => i.OpCode == OpCode.Isinst), Is.False, "the type test");
        Assert.That(instructions.Any(i => i is { OpCode: OpCode.Throw or OpCode.Newobj, Operands: [.., TypeAnalysisContext { FullName: "System.ArrayTypeMismatchException" }] }), Is.False, "the exception");
        Assert.That(instructions.Any(i => i.Destination is ArrayAccess), Is.True, "the store is there");
    }

    [Test]
    public void ACastToAnInterfaceIsACastclassOfTheInterface()
    {
        // ((IConvertible)value).ToInt32(provider)
        var toInt32 = AnalyzeCorlibMethod("System.Convert", "ToInt32",
            m => m.Parameters is [{ ParameterType.FullName: "System.Object" }]);

        var casts = toInt32.ControlFlowGraph!.Instructions.Where(i => i.OpCode == OpCode.Castclass).ToList();

        Assert.That(casts, Is.Not.Empty, "a cast");
        Assert.That(casts.Select(c => (c.Operands[1] as TypeAnalysisContext)?.FullName), Is.All.EqualTo("System.IConvertible"));
        Assert.That(toInt32.ControlFlowGraph.Instructions.Any(i => i.OpCode == OpCode.Isinst), Is.False, "none of the casts is left as a bare type test");
        Assert.That(toInt32.ControlFlowGraph.Instructions.Any(i => i is { OpCode: OpCode.Throw, Operands: [TypeAnalysisContext { FullName: "System.InvalidCastException" }] }), Is.False, "the throw that a cast does by itself");
    }
}
