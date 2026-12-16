using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Utils;

public static class TypeSizes
{
    // Unboxed size of a value type, so the metadata's boxed size - the two pointer fields in the header. 0 if we
    // don't know (no definition, e.g. an open generic).
    public static long UnboxedSize(TypeAnalysisContext type, int pointerSize)
    {
        var header = 2L * pointerSize;

        if (type.Definition?.RawSizes is { instance_size: var boxed } && boxed > header)
            return boxed - header;

        return 0;
    }

    // Bytes a field of this type takes up when it is a single value: a primitive, an enum or a reference. 0 for a
    // struct, whose size is down to its own layout.
    public static long ScalarSize(TypeAnalysisContext type)
    {
        var pointerSize = type.AppContext.Binary.PointerSizeBytes;

        return type.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => 1,
            "System.Int16" or "System.UInt16" or "System.Char" => 2,
            "System.Int32" or "System.UInt32" or "System.Single" => 4,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            "System.IntPtr" or "System.UIntPtr" => pointerSize,
            _ when type.IsEnumType => UnboxedSize(type, pointerSize),
            _ => type.IsValueType ? 0 : pointerSize
        };
    }

    // Whether an access this many bytes wide, at the start of a value of this type, is one to its first member:
    // the member, however deeply nested, is exactly that wide and the value itself is wider. A movss to where a
    // Vector3 starts writes its x, where a movsd or a plain copy of the whole struct does not name a member.
    public static bool IsFirstMemberAccess(TypeAnalysisContext type, long width)
    {
        if (width <= 0 || !type.IsValueType || ScalarSize(type) != 0
            || UnboxedSize(type, type.AppContext.Binary.PointerSizeBytes) <= width)
            return false;

        if (type.Fields.FirstOrDefault(f => !f.IsStatic && f.Offset == 0) is not { } first)
            return false;

        var firstSize = ScalarSize(first.FieldType);

        return firstSize != 0
            ? firstSize == width
            : UnboxedSize(first.FieldType, type.AppContext.Binary.PointerSizeBytes) == width || IsFirstMemberAccess(first.FieldType, width);
    }
}
