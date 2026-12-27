using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A call through an interface is compiled to a lookup of the interface in the class, written out in full: a scan of
/// the interface offsets, a slow path for what the scan does not find, and a read from the vtable at a position that
/// depends on the Unity version. Recovering the call means seeing through all of it, and what the lookup reads from
/// Il2CppClass is different in every layout, so it only works with the offsets of the game it was compiled for.
/// </summary>
public class InterfaceDispatchRecoveryTests
{
    [Test]
    public void ACallThroughAnInterfaceIsRecoveredIn2022() => TheConverterIsCalledThroughItsInterface(TestGameLoader.LoadSimple2022Game());

    [Test]
    public void ACallThroughAnInterfaceIsRecoveredIn6000_5() => TheConverterIsCalledThroughItsInterface(TestGameLoader.LoadSimpleV106Game());

    // The class was rearranged in this version, which puts the vtable 8 bytes earlier than in the two above
    [Test]
    public void ACallThroughAnInterfaceIsRecoveredIn6000_6() => TheConverterIsCalledThroughItsInterface(TestGameLoader.LoadSimple6000_6Game());

    // SerializationInfo.GetSingle falls back to m_converter.ToSingle(value, CultureInfo.InvariantCulture), with the converter an IFormatterConverter
    private static void TheConverterIsCalledThroughItsInterface(ApplicationAnalysisContext app)
    {
        var getSingle = app.GetAssemblyByName("mscorlib")!
            .GetTypeByFullName("System.Runtime.Serialization.SerializationInfo")!
            .Methods.Single(m => m.Name == "GetSingle");

        getSingle.Analyze();

        var instructions = getSingle.ControlFlowGraph!.Blocks.SelectMany(b => b.Instructions).ToList();

        var calls = instructions
            .Where(i => i.OpCode is OpCode.Call or OpCode.CallVoid && i.Operands[0] is MethodAnalysisContext { Name: "ToSingle" })
            .Select(i => (MethodAnalysisContext)i.Operands[0])
            .ToList();

        Assert.That(calls, Has.Count.EqualTo(1), "the call to ToSingle");
        Assert.That(calls[0].DeclaringType!.Name, Is.EqualTo("IFormatterConverter"), "declared by the interface, not by whatever implements it");

        Assert.That(instructions.Any(i => i.OpCode is OpCode.IndirectCall or OpCode.IndirectJump), Is.False, "calls left through a pointer");

        // the scan of the interface offsets and everything else the lookup was made of is gone
        var count = app.ClassLayout.InterfaceOffsetsCount;
        Assert.That(instructions.Any(i => i.Operands.Any(o => o is MemoryOperand { Index: null } m && m.Addend == count)), Is.False, "the interface offsets count is still read");
    }
}
