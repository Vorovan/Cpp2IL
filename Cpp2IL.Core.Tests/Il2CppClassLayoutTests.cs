using System;
using System.Collections.Generic;
using System.Linq;
using AssetRipper.Primitives;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;

namespace Cpp2IL.Core.Tests;

/// <summary>
/// libil2cpp moves the members of Il2CppClass around from one Unity version to the next, so the vtable that was
/// assumed to start at 0x138 is at 0x130 in 2019.4 and in 6000.6, and the static fields that were at 0xB8 are at 0x98.
/// Reading the wrong one resolves virtual calls to the neighbouring method and leaves interface calls unrecognised.
/// </summary>
public class Il2CppClassLayoutTests
{
    private static UnityVersion Version(string version) => UnityVersion.Parse(version);

    // version, vtable, static fields, interface offsets count
    [TestCase("2018.1.0b5", 0x128, 0xB8, 0x11A)]
    [TestCase("2018.2.21f1", 0x130, 0xB8, 0x122)]
    [TestCase("2018.4.36f1", 0x128, 0xB8, 0x11E)]
    [TestCase("2019.4.34f1", 0x130, 0xB8, 0x126)]
    [TestCase("2020.1.17f1", 0x130, 0xB8, 0x126)]
    [TestCase("2020.2.0a7", 0x138, 0xB8, 0x12A)]
    [TestCase("2021.3.1f1", 0x138, 0xB8, 0x12A)]
    [TestCase("2022.1.25f1", 0x138, 0xB8, 0x12A)]
    [TestCase("2022.2.0a9", 0x138, 0xB8, 0x12E)]
    [TestCase("2022.3.35f1", 0x138, 0xB8, 0x12E)]
    [TestCase("2023.1.0a15", 0x138, 0xB8, 0x12E)]
    [TestCase("6000.0.1f1", 0x138, 0xB8, 0x12E)]
    [TestCase("6000.4.12f1", 0x138, 0xB8, 0x12E)]
    [TestCase("6000.5.0a3", 0x138, 0xA0, 0x12E)]
    [TestCase("6000.5.0a6", 0x138, 0xA0, 0x12E)]
    [TestCase("6000.6.0a7", 0x138, 0xA0, 0x12E)]
    [TestCase("6000.6.0b1", 0x130, 0x98, 0x126)]
    [TestCase("6000.6.4f1", 0x130, 0x98, 0x126)]
    [TestCase("6000.7.0a2", 0x130, 0x98, 0x126)]
    public void TheLayoutFollowsTheUnityVersion(string version, int vtable, int staticFields, int interfaceOffsetsCount)
    {
        var layout = Il2CppClassLayout.For(Version(version), false);

        Assert.That(layout.VTable, Is.EqualTo(vtable), "vtable");
        Assert.That(layout.StaticFields, Is.EqualTo(staticFields), "static fields");
        Assert.That(layout.InterfaceOffsetsCount, Is.EqualTo(interfaceOffsetsCount), "interface offsets count");
    }

    [Test]
    public void AVersionNewerThanTheTableKeepsTheNewestLayout()
    {
        Assert.That(Il2CppClassLayout.For(Version("6001.0.0f1"), false), Is.EqualTo(Il2CppClassLayout.For(Version("6000.6.4f1"), false)));
    }

    [Test]
    public void AVersionOlderThanTheTableKeepsWhatWasAssumedBeforeTheTable()
    {
        var layout = Il2CppClassLayout.For(Version("2017.4.40f1"), false);

        Assert.That(layout.VTable, Is.EqualTo(0x138));
        Assert.That(layout.StaticFields, Is.EqualTo(0xB8));
    }

    [Test]
    public void A32BitBuildKeepsTheOffsetsItHasAlwaysUsed()
    {
        var layout = Il2CppClassLayout.For(Version("2022.3.35f1"), true);

        Assert.That(layout.VTable, Is.EqualTo(0xC0));
        Assert.That(layout.StaticFields, Is.EqualTo(0x5C));
    }

    [Test]
    public void TheMetadataOffsetsLeaveOutWhatIsNotKnown()
    {
        Assert.That(Il2CppClassLayout.For(Version("2022.3.35f1"), true).MetadataOffsets, Is.EquivalentTo(new long[] { 0x50, 0x5C, 0x74 }));
        Assert.That(Il2CppClassLayout.For(Version("6000.6.4f1"), false).MetadataOffsets, Is.EquivalentTo(new long[] { 0x90, 0x98, 0xA0, 0xA8, 0xDC, 0x126 }));
    }

    // The table is measured from headers, the checks below read the same offsets out of the libil2cpp that is in each game.
    // il2cpp_class_get_static_field_data is `return klass->static_fields` and il2cpp_class_get_rank is `return klass->rank`,
    // which follows the interface offsets count by four bytes in every layout. il2cpp_object_get_virtual_method looks a
    // method up in the interface offsets and then in the vtable, with both of them written out in its machine code.
    [Test]
    public void The2019LayoutIsTheOneInTheGame() => TheLayoutIsTheOneInTheGame(TestGameLoader.LoadSimple2019Game());

    [Test]
    public void The2022LayoutIsTheOneInTheGame() => TheLayoutIsTheOneInTheGame(TestGameLoader.LoadSimple2022Game());

    [Test]
    public void The6000_5LayoutIsTheOneInTheGame() => TheLayoutIsTheOneInTheGame(TestGameLoader.LoadSimpleV106Game());

    [Test]
    public void The6000_6LayoutIsTheOneInTheGame() => TheLayoutIsTheOneInTheGame(TestGameLoader.LoadSimple6000_6Game());

    private static void TheLayoutIsTheOneInTheGame(ApplicationAnalysisContext app)
    {
        var layout = app.ClassLayout;

        Assert.That(ConstantsIn(app, "il2cpp_class_get_static_field_data", 16, true).Displacements, Is.EquivalentTo(new long[] { layout.StaticFields }), "static fields");
        Assert.That(ConstantsIn(app, "il2cpp_class_get_rank", 16, true).Displacements, Is.EquivalentTo(new long[] { layout.InterfaceOffsetsCount + 4 }), "rank, which follows the count");

        var (displacements, immediates) = ConstantsIn(app, "il2cpp_object_get_virtual_method", 320, false);

        Assert.That(displacements, Does.Contain((long)layout.InterfaceOffsetsCount), "interface offsets count");
        Assert.That(displacements, Does.Contain((long)layout.InterfaceOffsets), "interface offsets");

        // the vtable is either added to an index as it is, or read through at the method pointer's end of an entry, 8 bytes in
        Assert.That(immediates.Contains(layout.VTable) || displacements.Contains(layout.VTable + 8), Is.True, "vtable");
    }

    // What the machine code of an exported function reads at, and what it adds or compares with
    private static (HashSet<long> Displacements, HashSet<long> Immediates) ConstantsIn(ApplicationAnalysisContext app, string export, int length, bool untilReturn)
    {
        var binary = app.Binary;
        var address = binary.GetVirtualAddressOfExportedFunctionByName(export);

        Assert.That(address, Is.Not.Zero, $"{export} is exported");

        var content = binary.GetRawBinaryContent();
        var raw = (int)binary.MapVirtualAddressToRaw(address);

        // most exports are one jump to the function that does the work
        if (content[raw] == 0xE9)
        {
            address = (ulong)((long)address + 5 + BitConverter.ToInt32(content.Slice(raw + 1, 4)));
            raw = (int)binary.MapVirtualAddressToRaw(address);
        }

        var reader = new ByteArrayCodeReader(content.Slice(raw, length).ToArray());
        var decoder = Decoder.Create(64, reader, address);
        var displacements = new HashSet<long>();
        var immediates = new HashSet<long>();

        while (reader.CanReadByte)
        {
            decoder.Decode(out var instruction);

            if (instruction.IsInvalid)
                break;

            for (var operand = 0; operand < instruction.OpCount; operand++)
            {
                var kind = instruction.GetOpKind(operand);

                if (kind == OpKind.Memory && instruction.MemoryBase != Register.RIP)
                    displacements.Add((long)instruction.MemoryDisplacement64);
                else if (kind >= OpKind.Immediate8 && kind <= OpKind.Immediate32to64)
                    immediates.Add((long)instruction.GetImmediate(operand));
            }

            if (untilReturn && instruction.Mnemonic == Mnemonic.Ret)
                break;
        }

        return (displacements.Where(c => c != 0).ToHashSet(), immediates.Where(c => c != 0).ToHashSet());
    }
}
