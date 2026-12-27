using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

/// <summary>
/// A call of a function that builds an exception or raises one whatever it is handed is a throw. A call of one that throws only
/// when a test fails (a null check, a bounds check, the lookup of an internal call) is not: what such a function does the rest of
/// the time is the code after the call, and the call may not be turned into a throw of what it throws some of the time.
/// </summary>
[TestFixtureSource(nameof(Games))]
public class ThrowHelperRecoveryTests(
    Func<ApplicationAnalysisContext> loader,
    ulong nullThrower,
    ulong mismatchFactory,
    ulong raiseWrapper,
    ulong nullCheck,
    ulong boundsChecked,
    ulong internalCallLookup)
{
    // Per game: the functions of il2cpp's runtime that the compiled code calls, found by looking at what they do.
    //   nullThrower          RaiseNullReferenceException: sub rsp,28h; call <build the exception>; int3
    //   mismatchFactory      builds an ArrayTypeMismatchException, and in the games of 2019 does it by way of a std::string
    //   raiseWrapper         il2cpp_codegen_raise_exception: raises the exception it is handed
    //   nullCheck            NullCheck(ptr): test rcx,rcx; je <throw>; ret
    //   boundsChecked        Il2CppArray::GetAt/SetAt: cmp edx,[rcx+18h]; jae <throw>; the access
    //   internalCallLookup   the lookup of an internal call, which throws a MissingMethodException if it finds nothing
    private static IEnumerable<TestFixtureData> Games()
    {
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2019Game,
            0x18011C930UL, 0x1800D8C30UL, 0x18011C900UL, 0x18005FFA0UL, 0x18005FB00UL, 0x18011C990UL).SetArgDisplayNames("2019");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2022Game,
            0x18009ECC0UL, 0x180099BF0UL, 0x18009EC80UL, 0x180003320UL, 0x1800034A0UL, 0x18009ED20UL).SetArgDisplayNames("2022");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimpleV106Game,
            0x180348590UL, 0x180391B70UL, 0x180348550UL, 0x1800023A0UL, 0x180002450UL, 0x180348610UL).SetArgDisplayNames("6000.5");
        yield return new TestFixtureData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple6000_6Game,
            0x1801CAE80UL, 0x180214DA0UL, 0x1801CAE40UL, 0x180001E40UL, 0x180002290UL, 0x1801CAF00UL).SetArgDisplayNames("6000.6");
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

    private string? Thrown(ulong address) => ThrowHelperRecovery.GetThrownException(_app, address)?.FullName;

    private void ForgetWhatWasFound()
    {
        _app.ThrowHelperNamesByAddress.Clear();
        _app.ThrowHelperSearchDepthByAddress.Clear();
        _app.ExceptionRaisersByAddress.Clear();
    }

    [Test]
    public void AFunctionThatThrowsWhateverHappensIsAThrowHelper()
    {
        Assert.That(Thrown(nullThrower), Is.EqualTo("System.NullReferenceException"));
        Assert.That(Thrown(mismatchFactory), Is.EqualTo("System.ArrayTypeMismatchException"), "even where the name is a long way into the function");
    }

    [Test]
    public void AFunctionThatThrowsOnlyWhenATestFailsIsNotAThrowHelper()
    {
        foreach (var address in new[] { nullCheck, boundsChecked, internalCallLookup })
        {
            Assert.That(Thrown(address), Is.Null, $"{address:X}: it returns when the test passes");
            Assert.That(ThrowHelperRecovery.IsExceptionRaiser(_app, address), Is.False, $"{address:X}: and does not raise what it is handed");
        }
    }

    [Test]
    public void TheWrapperOfTheRaiseFunctionRaisesWhatItIsHanded()
    {
        Assert.That(ThrowHelperRecovery.IsExceptionRaiser(_app, raiseWrapper), Is.True);
        Assert.That(Thrown(raiseWrapper), Is.Null, "it makes no exception of its own");
    }

    [Test]
    public void TheWayInStopsAtTheFirstBranch()
    {
        var (nullCheckReferences, nullCheckCalls) = _app.InstructionSet.InspectUnconditionalPath(_app, nullCheck);
        var (_, potentialCalls) = _app.InstructionSet.InspectPotentialThrowHelper(_app, nullCheck);

        Assert.That(nullCheckReferences, Is.Empty);
        Assert.That(nullCheckCalls, Is.Empty, "the call that throws is after the test");
        Assert.That(potentialCalls, Is.Not.Empty, "which the first bytes of the function cannot tell");

        Assert.That(_app.InstructionSet.InspectUnconditionalPath(_app, nullThrower).CallTargets, Is.Not.Empty);
    }

    [Test]
    public void TheNameOfTheExceptionIsFoundNoMatterHowLongTheFunctionTakesToGetToIt()
    {
        var names = _app.InstructionSet.InspectUnconditionalPath(_app, mismatchFactory).DataReferences
            .Select(r => ThrowHelperRecovery.ReadCStringAtVirtualAddress(_app, r))
            .ToList();

        Assert.That(names, Does.Contain("ArrayTypeMismatchException"));
    }

    [Test]
    public void WhatIsFoundDoesNotDependOnWhatWasLookedAtBefore()
    {
        var addresses = new[] { nullThrower, mismatchFactory, raiseWrapper, nullCheck, boundsChecked, internalCallLookup };

        ForgetWhatWasFound();
        var forward = addresses.Select(a => (Thrown(a), ThrowHelperRecovery.IsExceptionRaiser(_app, a))).ToList();

        ForgetWhatWasFound();
        var backward = addresses.Reverse().Select(a => (Thrown(a), ThrowHelperRecovery.IsExceptionRaiser(_app, a))).Reverse().ToList();

        Assert.That(backward, Is.EqualTo(forward));
    }
}
