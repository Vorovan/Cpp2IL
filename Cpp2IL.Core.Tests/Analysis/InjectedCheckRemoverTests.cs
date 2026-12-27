using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// il2cpp writes out the checks that IL leaves to the runtime: a cast that throws if the type test finds nothing, a store into
/// an array that throws if the value is not of its element type. Those are what the IL instructions do, so the code that is
/// written out for them is removed, and a cast that was checked by hand is a castclass.
/// </summary>
public class InjectedCheckRemoverTests
{
    private ApplicationAnalysisContext _app = null!;

    [OneTimeSetUp]
    public void LoadGame()
    {
        Cpp2IlApi.ResetInternalState();
        _app = TestGameLoader.LoadSimple2022Game();
    }

    [OneTimeTearDown]
    public void ReleaseGame()
    {
        _app = null!;
        GC.Collect();
    }

    private TypeAnalysisContext Type(string fullName) => _app.GetAssemblyByName("mscorlib")!.GetTypeByFullName(fullName)!;

    private static LocalVariable Local(string name) => new(name, new Register(null, name));

    private static IOperand Zero => new Immediate(0);

    private static ISILControlFlowGraph Build(List<Instruction> instructions, int jump, int target)
    {
        instructions[jump].SetOperand(0, instructions[target]);
        return new ISILControlFlowGraph(instructions);
    }

    private static List<Instruction> Live(ISILControlFlowGraph graph)
        => graph.Blocks.SelectMany(b => b.Instructions).Where(i => i.OpCode != OpCode.Nop).ToList();

    [Test]
    public void ACastWhoseTypeTestFindsNothingThrowsInvalidCastAndIsACastclass()
    {
        var obj = Local("obj");
        var result = Local("result");
        var condition = Local("condition");

        var graph = Build(
        [
            new(0, OpCode.Isinst, result, new Immediate(1), obj),
            new(1, OpCode.CheckEqual, condition, result, Zero),
            new(2, OpCode.ConditionalJump, Zero, condition),
            new(3, OpCode.Return, result),
            new(4, OpCode.Throw, Type("System.InvalidCastException")),
        ], 2, 4);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Any(i => i.OpCode == OpCode.Throw), Is.False, "the throw");
        Assert.That(live.Any(i => i.OpCode == OpCode.ConditionalJump), Is.False, "the branch to it");
        Assert.That(live.Select(i => i.OpCode), Does.Contain(OpCode.Castclass).And.Not.Contain(OpCode.Isinst), "a cast that throws, not a type test");
        Assert.That(live.Single(i => i.OpCode == OpCode.Castclass).Operands[0], Is.SameAs(result), "keeps the result");
    }

    [Test]
    public void AStoreIntoAnArrayLosesTheCheckOfTheElementType()
    {
        // if (type test of value finds something) goto store; throw ArrayTypeMismatchException; store: ...
        var value = Local("value");
        var element = Local("element");
        var condition = Local("condition");
        var stored = Local("stored");

        var graph = Build(
        [
            new(0, OpCode.Isinst, element, new Immediate(1), value),
            new(1, OpCode.CheckNotEqual, condition, element, Zero),
            new(2, OpCode.ConditionalJump, Zero, condition),
            new(3, OpCode.Throw, Type("System.ArrayTypeMismatchException")),
            new(4, OpCode.Move, stored, value),
            new(5, OpCode.Return, stored),
        ], 2, 4);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Select(i => i.OpCode), Is.EqualTo(new[] { OpCode.Jump, OpCode.Move, OpCode.Return }).Or.EqualTo(new[] { OpCode.Move, OpCode.Return }),
            "what is left is the store, the type test with nothing to test for gone with the checks");
    }

    [Test]
    public void AnExceptionMadeByAHelperAndThenRaisedIsTheSameCheck()
    {
        // The exception is made by a helper and handed to the call that raises it
        var value = Local("value");
        var element = Local("element");
        var condition = Local("condition");
        var exception = Local("exception");
        var argument = Local("argument");
        var stored = Local("stored");

        var graph = Build(
        [
            new(0, OpCode.Isinst, element, new Immediate(1), value),
            new(1, OpCode.CheckNotEqual, condition, element, Zero),
            new(2, OpCode.ConditionalJump, Zero, condition),
            new(3, OpCode.Newobj, exception, Type("System.ArrayTypeMismatchException")),
            new(4, OpCode.Move, argument, exception),
            new(5, OpCode.Throw, argument),
            new(6, OpCode.Move, stored, value),
            new(7, OpCode.Return, stored),
        ], 2, 6);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Any(i => i.OpCode is OpCode.Throw or OpCode.Newobj or OpCode.Isinst or OpCode.ConditionalJump), Is.False);
        Assert.That(live.Any(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Operands[0], stored)), Is.True, "the code that goes on");
    }

    [Test]
    public void AHelperThatThrowsAndWasJumpedToAsTheLastThingTheMethodDoesIsTheSameCheck()
    {
        // The call that was jumped to throws what it makes, and what the method returns after it is that exception
        var index = Local("index");
        var length = Local("length");
        var condition = Local("condition");
        var exception = Local("exception");

        var graph = Build(
        [
            new(0, OpCode.CheckGreaterOrEqual, condition, index, length),
            new(1, OpCode.ConditionalJump, Zero, condition),
            new(2, OpCode.Return, index),
            new(3, OpCode.Newobj, exception, Type("System.IndexOutOfRangeException")),
            new(4, OpCode.Return, exception),
        ], 1, 3);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Select(i => i.OpCode), Is.EqualTo(new[] { OpCode.Return }));
        Assert.That(live[0].Operands[0], Is.SameAs(index));
    }

    [Test]
    public void ANullCheckWhoseThrowIsTheCodeThatFollowsIsRemovedToo()
    {
        var obj = Local("obj");
        var condition = Local("condition");
        var field = Local("field");

        var graph = Build(
        [
            new(0, OpCode.CheckNotEqual, condition, obj, Zero),
            new(1, OpCode.ConditionalJump, Zero, condition),
            new(2, OpCode.Throw, Type("System.NullReferenceException")),
            new(3, OpCode.Move, field, new Immediate(5)),
            new(4, OpCode.Return, field),
        ], 1, 3);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Any(i => i.OpCode is OpCode.Throw or OpCode.ConditionalJump), Is.False);
        Assert.That(live.Any(i => i.OpCode == OpCode.Return), Is.True);
    }

    [Test]
    public void ABlockThatDoesMoreThanThrowIsNotACheck()
    {
        var obj = Local("obj");
        var result = Local("result");
        var condition = Local("condition");

        var graph = Build(
        [
            new(0, OpCode.Isinst, result, new Immediate(1), obj),
            new(1, OpCode.CheckEqual, condition, result, Zero),
            new(2, OpCode.ConditionalJump, Zero, condition),
            new(3, OpCode.Return, result),
            new(4, OpCode.CallVoid, new Immediate(0x1000), obj),
            new(5, OpCode.Throw, Type("System.InvalidCastException")),
        ], 2, 4);

        InjectedCheckRemover.Run(graph);

        var live = Live(graph);
        Assert.That(live.Any(i => i.OpCode == OpCode.ConditionalJump), Is.True, "the branch stays");
        Assert.That(live.Any(i => i.OpCode == OpCode.Isinst), Is.True, "and what it tests is only a type test");
    }

    [Test]
    public void ANullTestOfSomethingThatIsNotATypeTestDoesNotMakeACastOfAnInvalidCast()
    {
        // An InvalidCastException that something else was tested for (the result of a call, say) is not what a cast does
        var result = Local("result");
        var condition = Local("condition");

        var graph = Build(
        [
            new(0, OpCode.Call, new Immediate(0x1000), result),
            new(1, OpCode.CheckEqual, condition, result, Zero),
            new(2, OpCode.ConditionalJump, Zero, condition),
            new(3, OpCode.Return, result),
            new(4, OpCode.Throw, Type("System.InvalidCastException")),
        ], 2, 4);

        InjectedCheckRemover.Run(graph);

        Assert.That(Live(graph).Any(i => i.OpCode == OpCode.Throw), Is.True, "the throw stays");
    }

    [Test]
    public void ABranchWhoseTwoWaysMeetAgainBecauseWhatWasBetweenThemIsGoneIsNoBranch()
    {
        var value = Local("value");
        var condition = Local("condition");

        var graph = Build(
        [
            new(0, OpCode.CheckEqual, condition, value, Zero),
            new(1, OpCode.ConditionalJump, Zero, condition),
            new(2, OpCode.Move, Local("between"), new Immediate(1)),
            new(3, OpCode.Return, value),
        ], 1, 3);

        // the block between the two ways is emptied, as deleting what it did leaves it
        foreach (var block in graph.Blocks.Where(b => b.Instructions.Any(i => i.OpCode == OpCode.Move)))
            block.Instructions.Clear();

        graph.RemoveEmptyBlocks();

        var entry = graph.Blocks.Single(b => b.Instructions.Any(i => i.OpCode == OpCode.CheckEqual));
        Assert.That(entry.Instructions[^1].OpCode, Is.EqualTo(OpCode.Jump), "the branch has one way to go");
        Assert.That(entry.BlockType, Is.EqualTo(BlockType.OneWay));
    }
}
