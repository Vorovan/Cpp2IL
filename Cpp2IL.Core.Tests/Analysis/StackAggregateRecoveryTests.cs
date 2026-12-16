using System.Linq;
using Cpp2IL.Core.ISIL;

namespace Cpp2IL.Core.Tests.Analysis;

public class StackAggregateRecoveryTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2022Game();
    }

    /// <summary>
    /// The static constructor of Vector2Int builds each of its five static vectors in one pair of four-byte stack
    /// slots and reads them back as eight bytes. The last of them, (1, 0), is written as a single eight-byte store.
    /// </summary>
    [Test]
    public void StaticVectorsKeepBothComponents()
    {
        var vector2Int = Cpp2IlApi.CurrentAppContext!.GetAssemblyByName("UnityEngine.CoreModule")!.GetTypeByFullName("UnityEngine.Vector2Int")!;
        var constructor = vector2Int.Methods.First(m => m.Name == ".cctor");

        constructor.Analyze();

        var components = constructor.ControlFlowGraph!.Instructions
            .Where(i => i is { OpCode: OpCode.Move, Operands: [FieldReference { Field.Name: "m_X" or "m_Y" }, Immediate] })
            .Select(i => (((FieldReference)i.Operands[0]).Field.Name, ((Immediate)i.Operands[1]).Value))
            .ToList();

        // one, up, down, left and right
        Assert.That(components, Is.EqualTo(new[]
        {
            ("m_X", 1L), ("m_Y", 1L),
            ("m_X", 0L), ("m_Y", 1L),
            ("m_X", 0L), ("m_Y", 0xFFFFFFFFL),
            ("m_X", 0xFFFFFFFFL), ("m_Y", 0L),
            ("m_X", 1L), ("m_Y", 0L),
        }));
    }
}
