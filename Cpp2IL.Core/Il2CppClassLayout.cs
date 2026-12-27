using System.Collections.Generic;
using AssetRipper.Primitives;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core;

/// <summary>
/// Where the members of <c>Il2CppClass</c> that generated code reads sit in memory. libil2cpp adds, removes and
/// reorders them from one Unity version to the next, so there is no one set of offsets: the vtable alone starts
/// at 0x128, 0x130 or 0x138 depending on the version, and the static field block moves between 0xB8, 0xA0 and 0x98.
/// </summary>
/// <remarks>
/// The 64-bit rows below were measured by compiling the libil2cpp headers of every Unity version from 2018.1 to
/// 6000.7 (the collection kept at github.com/nneonneo/Il2CppVersions) and reading <c>offsetof</c> for each member.
/// Each row starts at the first version in that collection to use it. Games built with 2019.4.34, 2022.3.35, 6000.5.0a6,
/// 6000.6.0b1 and 6000.6.4 read exactly these offsets in their machine code.
/// </remarks>
/// <param name="InterfaceOffsets">The pointer to the table the interface dispatch loop scans.</param>
/// <param name="StaticFields">The pointer to the block that holds the class's static fields.</param>
/// <param name="RgctxData">The runtime generic context data, which shares its slot with some per-class init data.</param>
/// <param name="TypeHierarchy">The array of base classes used for fast cast checks.</param>
/// <param name="CctorFinished">The flag the static constructor check reads.</param>
/// <param name="InterfaceOffsetsCount">The number of entries the interface dispatch loop scans.</param>
/// <param name="VTable">The first <c>VirtualInvokeData</c> (method pointer, then MethodInfo*) of the class's vtable.</param>
public sealed record Il2CppClassLayout(
    int InterfaceOffsets,
    int StaticFields,
    int RgctxData,
    int TypeHierarchy,
    int CctorFinished,
    int InterfaceOffsetsCount,
    int VTable)
{
    // Not measured, only what Cpp2IL has always assumed for 32-bit builds; the unknown members are -1
    private static readonly Il2CppClassLayout Legacy32 = new(0x50, 0x5C, -1, -1, 0x74, -1, 0xC0);

    private static readonly Il2CppClassLayout V2018_1 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xD4, 0x11A, 0x128);
    private static readonly Il2CppClassLayout V2018_2 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xD8, 0x122, 0x130);
    private static readonly Il2CppClassLayout V2018_3 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xD8, 0x11E, 0x128);
    private static readonly Il2CppClassLayout V2019_1 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xE0, 0x126, 0x130);
    private static readonly Il2CppClassLayout V2020_2 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xE0, 0x12A, 0x138);
    private static readonly Il2CppClassLayout V2022_2 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xE0, 0x12E, 0x138);
    private static readonly Il2CppClassLayout V2023_1 = new(0xB0, 0xB8, 0xC0, 0xC8, 0xE4, 0x12E, 0x138);
    private static readonly Il2CppClassLayout V6000_5 = new(0x98, 0xA0, 0xA8, 0xB0, 0xE4, 0x12E, 0x138);
    private static readonly Il2CppClassLayout V6000_6 = new(0x90, 0x98, 0xA0, 0xA8, 0xDC, 0x126, 0x130);

    // What Cpp2IL assumed before there was a table, and what a version older than the table gets
    private static readonly Il2CppClassLayout Fallback64 = V2020_2;

    // Ascending, the first version that uses each layout
    private static readonly (UnityVersion Since, Il2CppClassLayout Layout)[] Layouts64 =
    [
        (new UnityVersion(2018, 1, 0, UnityVersionType.Beta, 5), V2018_1),
        (new UnityVersion(2018, 2, 0, UnityVersionType.Beta, 1), V2018_2),
        (new UnityVersion(2018, 3, 0, UnityVersionType.Beta, 1), V2018_3),
        (new UnityVersion(2019, 1, 0, UnityVersionType.Alpha, 11), V2019_1),
        (new UnityVersion(2020, 2, 0, UnityVersionType.Alpha, 7), V2020_2),
        (new UnityVersion(2022, 2, 0, UnityVersionType.Alpha, 9), V2022_2),
        (new UnityVersion(2023, 1, 0, UnityVersionType.Alpha, 15), V2023_1),
        (new UnityVersion(6000, 5, 0, UnityVersionType.Alpha, 3), V6000_5),
        (new UnityVersion(6000, 6, 0, UnityVersionType.Beta, 1), V6000_6),
    ];

    /// <summary>The layout of the libil2cpp build the application was compiled with.</summary>
    public static Il2CppClassLayout For(ApplicationAnalysisContext app) => For(app.UnityVersion, app.Binary.is32Bit);

    public static Il2CppClassLayout For(UnityVersion version, bool is32Bit)
    {
        if (is32Bit)
            return Legacy32;

        var layout = Fallback64;

        // A version newer than the table keeps the newest row: the layouts have only ever been replaced
        // at a version boundary, so the last known one is the best guess
        if (version.CompareTo(Layouts64[0].Since) >= 0)
        {
            foreach (var (since, candidate) in Layouts64)
            {
                if (version.CompareTo(since) < 0)
                    break;

                layout = candidate;
            }
        }

        return layout;
    }

    /// <summary>
    /// Every offset in <c>Il2CppClass</c> that generated code reads as metadata, which an access to a static
    /// field or a plain field never is. The vtable is left out: it is a range, not one offset.
    /// </summary>
    public IEnumerable<long> MetadataOffsets
    {
        get
        {
            foreach (var offset in new[] { InterfaceOffsets, StaticFields, RgctxData, TypeHierarchy, CctorFinished, InterfaceOffsetsCount })
            {
                if (offset >= 0)
                    yield return offset;
            }
        }
    }
}
