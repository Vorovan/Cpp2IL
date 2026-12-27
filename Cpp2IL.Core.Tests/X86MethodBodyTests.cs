using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using Iced.Intel;

namespace Cpp2IL.Core.Tests;

/// <summary>
/// Where the code of a function ends. The compiler leaves a jump table behind the code of a function that has a switch, and pads
/// the function with int3. Where the table starts decides how much of the function there is: a table taken to start in the
/// middle of the code cuts the function there, and every jump to what was cut off becomes a jump that leaves the function.
/// </summary>
public class X86MethodBodyTests
{
    private const ulong ImageBase = 0x180000000;

    private static List<ulong> Table(ReadOnlySpan<byte> bytes, ulong methodPtr, ulong nextMethodPtr, out int start, out bool found)
    {
        found = X86Utils.TryFindJumpTableStart(bytes, methodPtr, nextMethodPtr, ImageBase, false, out start, out var entries);
        return entries;
    }

    [Test]
    public void TheOffsetOfTheTableInTheInstructionThatReadsItIsNotTheTable()
    {
        // 0x180001000 is at an offset of 0x1000 from the image base, and the table is at 0x1018 in the function
        byte[] code =
        [
            0x0F, 0xB6, 0x46, 0x44,             // 00 movzx eax, byte ptr [rsi+44h]
            0x3C, 0x06,                         // 04 cmp al, 6
            0x77, 0x0B,                         // 06 ja 15h
            0x41, 0x8B, 0x84, 0x84,             // 08 mov eax, [r12+rax*4+offset of the table]
            0x18, 0x10, 0x00, 0x00,             // 0c    the offset, which is where an entry would be if the code were a table
            0x49, 0x03, 0xC4,                   // 10 add rax, r12
            0xFF, 0xE0,                         // 13 jmp rax
            0xB0, 0x01,                         // 15 mov al, 1
            0xC3,                               // 17 ret
            0x15, 0x10, 0x00, 0x00,             // 18 the table: three entries, all of them at 15h
            0x15, 0x10, 0x00, 0x00,
            0x15, 0x10, 0x00, 0x00,
        ];

        var entries = Table(code, 0x180001000, 0x180001100, out var start, out var found);

        Assert.That(found, Is.True);
        Assert.That(start, Is.EqualTo(0x18), "the table, not the instruction that reads it");
        Assert.That(entries, Has.Count.EqualTo(3));
    }

    [Test]
    public void AnInstructionThatStartsWithBytesThatReadAsAnOffsetIsNotATable()
    {
        // je +0x9b is 0f 84 9b 00 00 00, and 0f 84 9b 00 is 0x009b840f: an offset into a function that is at 0x009b8000 or so.
        // It is where an instruction starts, and the code goes on after it.
        byte[] code =
        [
            0x31, 0xC0,                         // 00 xor eax, eax
            0x84, 0xC0,                         // 02 test al, al
            0x0F, 0x84, 0x9B, 0x00, 0x00, 0x00, // 04 je 0a5h
            0x33, 0xD2,                         // 0a xor edx, edx
            0xC3,                               // 0c ret
        ];

        Table(code, 0x1809B8000, 0x1809B9000, out _, out var found);

        Assert.That(found, Is.False);
    }

    [Test]
    public void ATableOfOneEntryIsFollowedByNothingButZeroes()
    {
        // a switch whose cases all lead to the same place still has a table, with one entry, and the table of indices that goes with
        // it is all zeroes
        byte[] code =
        [
            0x31, 0xC0,                         // 00 xor eax, eax
            0xC3,                               // 02 ret
            0x90,                               // 03 nop
            0x02, 0x10, 0x00, 0x00,             // 04 the table: one entry, at 2
            0x00, 0x00, 0x00, 0x00,             // 08 the indices
            0x00, 0x00, 0x00, 0x00,
        ];

        var entries = Table(code, 0x180001000, 0x180001100, out var start, out var found);

        Assert.That(found, Is.True);
        Assert.That(start, Is.EqualTo(4));
        Assert.That(entries, Has.Count.EqualTo(1));
    }

    [Test]
    public void AFunctionWithoutATableHasNone()
    {
        byte[] code = [0x31, 0xC0, 0xC3];

        Table(code, 0x180001000, 0x180001100, out _, out var found);

        Assert.That(found, Is.False);
    }

    [Test]
    public void TheJumpBackThatEndsALoopIsNotTakenForPadding()
    {
        // eb cc jumps back by 0x34 bytes, and cc is also what the functions are padded with
        byte[] region = [0x31, 0xC0, 0xEB, 0xCC, 0xCC, 0xCC, 0xCC, 0xCC];
        const ulong ptr = 0x180001000;

        Assert.That(X86Utils.KeepLastInstructionWhole(region, 3, ptr, false), Is.EqualTo(4), "the padding that is cut off the end takes a byte of the jump");
        Assert.That(X86Utils.KeepLastInstructionWhole(new byte[] { 0x31, 0xC0, 0xC3, 0xCC }, 3, ptr, false), Is.EqualTo(3), "a function that ends with a return is as long as it is");
        Assert.That(X86Utils.KeepLastInstructionWhole(new byte[] { 0x31, 0xC0, 0xFF, 0xE0, 0xCC }, 4, ptr, false), Is.EqualTo(4), "and one that ends with another whole instruction");
    }

    /// <summary>What is wrong with the extent of the methods of a game, if anything.</summary>
    private record Scan(int Methods, List<string> Cut, List<string> JumpsPastTheEnd, List<string> Huge);

    /// <summary>Decodes one instruction after the other, keeping none of them: a game has too many for a list of each method's.</summary>
    private static void Check(ReadOnlySpan<byte> bytes, ulong start, ulong next, string name, Scan scan)
    {
        if (bytes.IsEmpty)
            return;

        var end = start + (ulong)bytes.Length;
        var last = start;
        var jumped = false;

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes.ToArray()));
        decoder.IP = start;

        while (decoder.IP < end)
        {
            decoder.Decode(out var instruction);
            if (instruction.IsInvalid)
                break;

            last = instruction.NextIP;

            if (!jumped && instruction.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch
                        && instruction.Op0Kind == OpKind.NearBranch64
                        && instruction.NearBranchTarget >= end && next != 0 && instruction.NearBranchTarget < next)
            {
                jumped = true;
                scan.JumpsPastTheEnd.Add($"{name} at 0x{start:X}: 0x{instruction.IP:X} jumps to 0x{instruction.NearBranchTarget:X}, the bytes end at 0x{end:X}");
            }
        }

        if (last != end)
            scan.Cut.Add($"{name} at 0x{start:X}: the instructions end at 0x{last:X}, the bytes at 0x{end:X}");
    }

    private static Scan ScanMethods(ApplicationAnalysisContext app)
    {
        var scan = new Scan(0, [], [], []);
        var seen = new HashSet<ulong>();
        var methods = 0;

        foreach (var method in app.AllTypes.SelectMany(t => t.Methods))
        {
            if (method.UnderlyingPointer == 0 || !seen.Add(method.UnderlyingPointer))
                continue;

            method.EnsureRawBytes();
            var start = method.UnderlyingPointer;

            // not code that runs for megabytes: the next function that is known is a long way off and the bytes of this one go on into nothing
            if (method.RawBytes.Length > 0x100000)
            {
                scan.Huge.Add($"{method.FullName} at 0x{start:X} is 0x{method.RawBytes.Length:X} bytes long, the next function is at 0x{app.GetAddressOfNextFunctionStart(start):X}");
                method.RawBytes = default;
                continue;
            }

            methods++;
            Check(method.RawBytes.AsSpan(), start, app.GetAddressOfNextFunctionStart(start), method.FullName, scan);
            method.RawBytes = default;
        }

        return scan with { Methods = methods };
    }

    private static IEnumerable<TestCaseData> Games()
    {
        yield return new TestCaseData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2019Game).SetArgDisplayNames("2019");
        yield return new TestCaseData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple2022Game).SetArgDisplayNames("2022");
        yield return new TestCaseData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimpleV106Game).SetArgDisplayNames("6000.5");
        yield return new TestCaseData((Func<ApplicationAnalysisContext>)TestGameLoader.LoadSimple6000_6Game).SetArgDisplayNames("6000.6");
    }

    [TestCaseSource(nameof(Games))]
    public void TheBytesOfEveryMethodOfAGameAreCodeAllTheWayToTheEnd(Func<ApplicationAnalysisContext> loader)
    {
        Cpp2IlApi.ResetInternalState();
        var scan = ScanMethods(loader());
        GC.Collect();

        Assert.That(scan.Methods, Is.GreaterThan(1000));
        Assert.That(scan.Huge, Is.Empty, "methods that go on for megabytes: " + string.Join("; ", scan.Huge.Take(5)));
        Assert.That(scan.Cut, Is.Empty, "methods whose code does not reach the end of their bytes: " + string.Join("; ", scan.Cut.Take(5)));
        Assert.That(scan.JumpsPastTheEnd, Is.Empty, "methods that jump to code of their own that is past their end: " + string.Join("; ", scan.JumpsPastTheEnd.Take(5)));
    }
}
