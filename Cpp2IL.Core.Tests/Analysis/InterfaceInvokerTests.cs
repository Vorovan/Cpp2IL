using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// Where the lookup of an interface method is not written out in the caller, it is a call of an invoker, which is handed the slot
/// and the interface along with the object. The addresses are of invokers of the test games, and of a function that only throws.
/// </summary>
[TestFixtureSource(nameof(Games))]
public class InterfaceInvokerTests(Func<ApplicationAnalysisContext> loader, ulong noArguments, ulong oneArgument, ulong callingInvoker, ulong notAnInvoker)
{
    private static IEnumerable<TestFixtureData> Games()
    {
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2022Game, 0x180003290UL, 0x180008000UL, 0UL, 0x18009ECC0UL).SetArgDisplayNames("2022");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimpleV106Game, 0x180002030UL, 0x1800020C0UL, 0UL, 0x180348590UL).SetArgDisplayNames("6000.5");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple6000_6Game, 0x180002100UL, 0x1800084F0UL, 0x180008610UL, 0x1801CAE80UL).SetArgDisplayNames("6000.6");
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
    public void AnInvokerIsRecognisedWithTheNumberOfArgumentsItPassesOn()
    {
        Assert.That(InterfaceInvokers.ArgumentCount(_app, noArguments), Is.EqualTo(0));
        Assert.That(InterfaceInvokers.ArgumentCount(_app, oneArgument), Is.EqualTo(1));
        Assert.That(InterfaceInvokers.ArgumentCount(_app, notAnInvoker), Is.Null);
    }

    // this one keeps its copy of a large struct on the stack, so it calls the method and returns rather than jumping to it
    [Test]
    public void AnInvokerThatCallsTheMethodIsRecognisedAsWell()
    {
        if (callingInvoker == 0)
            Assert.Ignore("the game has none");

        Assert.That(InterfaceInvokers.ArgumentCount(_app, callingInvoker), Is.EqualTo(1));
    }

    // SmallXmlParser.Parse tells an IContentHandler about everything it reads
    [Test]
    public void ACallOfAnInvokerIsACallOfTheInterfaceMethod()
    {
        var parse = _app.GetAssemblyByName("mscorlib")!
            .GetTypeByFullName("Mono.Xml.SmallXmlParser")!
            .Methods.Single(m => m.Name == "Parse");

        parse.Analyze();

        var instructions = parse.ControlFlowGraph!.Blocks.SelectMany(b => b.Instructions).ToList();
        var called = instructions.Where(i => i.OpCode is OpCode.Call or OpCode.CallVoid).Select(i => i.Operands[0]).ToList();

        Assert.That(called.OfType<Immediate>().Select(i => i.UnsignedValue), Has.None.AnyOf(noArguments, oneArgument), "calls left of an invoker");
        Assert.That(called.OfType<MethodAnalysisContext>().Select(m => m.DeclaringType!.Name), Does.Contain("IContentHandler"));
    }
}
