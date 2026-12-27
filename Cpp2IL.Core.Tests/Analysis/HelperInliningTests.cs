using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// The small native functions that check something and then do a read or a write of it are put back into the methods that call them.
/// The addresses are of functions of the test games: a null check, a bounds checked array accessor and a function that only throws.
/// </summary>
[TestFixtureSource(nameof(Games))]
public class HelperInliningTests(Func<ApplicationAnalysisContext> loader, ulong nullCheck, ulong boundsChecked, ulong thrower)
{
    private static IEnumerable<TestFixtureData> Games()
    {
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2019Game, 0x18005FFA0UL, 0x18005FB00UL, 0x18011C930UL).SetArgDisplayNames("2019");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2022Game, 0x180003320UL, 0x1800034A0UL, 0x18009ECC0UL).SetArgDisplayNames("2022");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimpleV106Game, 0x1800023A0UL, 0x180002450UL, 0x180348590UL).SetArgDisplayNames("6000.5");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple6000_6Game, 0x180001E40UL, 0x180002290UL, 0x1801CAE80UL).SetArgDisplayNames("6000.6");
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

    [Test]
    public void ANullCheckIsAHelperWithAStubAndNoWork()
    {
        var helper = X86HelperInliner.GetHelper(_app, nullCheck);

        Assert.That(helper, Is.Not.Null);
        Assert.That(helper!.Cold, Has.Count.EqualTo(1));
        Assert.That(helper.Hot.Select(i => i.Mnemonic), Is.EquivalentTo(new[] { Mnemonic.Test, Mnemonic.Je }));
        Assert.That(helper.TailCall, Is.Zero);
    }

    [Test]
    public void ABoundsCheckedAccessorIsAHelperThatComparesWithTheLengthOfTheArray()
    {
        var helper = X86HelperInliner.GetHelper(_app, boundsChecked);

        Assert.That(helper, Is.Not.Null);
        Assert.That(helper!.Hot.Any(i => i.Mnemonic == Mnemonic.Cmp && i.MemoryBase == Register.RCX && i.MemoryDisplacement64 == 0x18));
        Assert.That(helper.Hot.Any(i => i.Mnemonic is Mnemonic.Sub or Mnemonic.Add && i.Op0Register == Register.RSP), Is.False,
            "the frame of the helper is not part of what it does");
    }

    [Test]
    public void AFunctionThatOnlyThrowsIsLeftAsACall()
        => Assert.That(X86HelperInliner.GetHelper(_app, thrower), Is.Null);

    [Test]
    public void TheCallOfAHelperIsReplacedByTheHelperAndTheStubsGoBehindTheMethod()
    {
        const ulong start = 0x180000000;
        var caller = new List<Instruction>
        {
            Instruction.CreateBranch(Code.Call_rel32_64, nullCheck),
            Instruction.Create(Code.Retnq),
        };

        for (var i = 0; i < caller.Count; i++)
        {
            var instruction = caller[i];
            instruction.IP = start + (ulong)i * 5;
            caller[i] = instruction;
        }

        var expanded = X86HelperInliner.Expand(_app, caller);

        Assert.That(expanded[0].IP, Is.EqualTo(start), "jumps to the call still have something to land on");
        Assert.That(expanded.Any(i => i.Mnemonic == Mnemonic.Call && i.NearBranchTarget == nullCheck), Is.False);

        var jump = expanded.Single(i => i.FlowControl == FlowControl.ConditionalBranch);
        var stub = expanded.SkipWhile(i => i.IP != jump.NearBranchTarget).ToList();

        Assert.That(expanded.IndexOf(stub[0]), Is.GreaterThan(expanded.FindIndex(i => i.Mnemonic == Mnemonic.Ret)), "the stub is behind the return");
        Assert.That(stub[0].Mnemonic, Is.EqualTo(Mnemonic.Call), "it calls the function that throws");
        Assert.That(stub[1].Mnemonic, Is.EqualTo(Mnemonic.Ret), "and nothing is run into after it");
    }
}
