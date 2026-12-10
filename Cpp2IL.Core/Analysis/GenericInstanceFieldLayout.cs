using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

//Resolves field offsets on generic types, which are all 0 in the metadata.
public static class GenericInstanceFieldLayout
{
    /// <summary>
    /// Bytes taken by the runtime header in front of the instance fields: the klass and monitor
    /// pointers of an object. Value types are laid out inline and carry no header.
    /// </summary>
    public static long HeaderSize(TypeAnalysisContext type, int pointerSize) =>
        type.IsValueType ? 0 : 2L * pointerSize;

    public static FieldAnalysisContext? FindFieldAtOffset(TypeAnalysisContext definition, long targetOffset) =>
        GetLayout(definition)?.FirstOrDefault(pair => pair.Offset == targetOffset).Field;

    /// <summary>
    /// Instance field offsets of a type whose metadata offsets are unusable, computed from field types.
    /// Returns null when a field type has no layout we can compute rather than guessing offsets.
    /// </summary>
    public static IReadOnlyList<(FieldAnalysisContext Field, long Offset)>? GetLayout(TypeAnalysisContext type, int depth = 0)
    {
        if (depth > 8)
            return null;

        // A generic instance carries no definition, so its fields come from the generic type. Sizes of
        // generic-parameter fields are taken as pointer-sized, which is what il2cpp does for
        // reference-type arguments and the standard approximation for liftable value-type ones.
        var definition = type is GenericInstanceTypeAnalysisContext instance ? instance.GenericType : type;

        var pointerSize = definition.AppContext.Binary.PointerSizeBytes;

        // Inherited instance fields shift the layout; not modelled, so bail rather than guess
        if (!definition.IsValueType)
            for (var baseType = definition.BaseType; baseType != null; baseType = baseType.BaseType)
                if (baseType.Fields.Any(f => !f.IsStatic))
                    return null;

        var layout = new List<(FieldAnalysisContext, long)>();
        var offset = HeaderSize(definition, pointerSize);

        foreach (var field in definition.Fields)
        {
            if (field.IsStatic)
                continue;

            if (GetSizeAndAlignment(field.FieldType, pointerSize, depth + 1) is not var (size, alignment))
                return null;

            offset = (offset + alignment - 1) & ~(alignment - 1);

            layout.Add((field, offset));
            offset += size;
        }

        return layout;
    }

    private static (long Size, long Alignment)? GetSizeAndAlignment(TypeAnalysisContext fieldType, int pointerSize, int depth = 0)
    {
        if (fieldType is GenericParameterTypeAnalysisContext or PointerTypeAnalysisContext || !fieldType.IsValueType)
            return (pointerSize, pointerSize);

        if (fieldType.IsEnumType && fieldType.Fields.FirstOrDefault(f => !f.IsStatic) is { } underlying)
            return GetSizeAndAlignment(underlying.FieldType, pointerSize, depth);

        var primitive = fieldType.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => (1L, 1L),
            "System.Int16" or "System.UInt16" or "System.Char" => (2L, 2L),
            "System.Int32" or "System.UInt32" or "System.Single" => (4L, 4L),
            "System.Int64" or "System.UInt64" or "System.Double" => (8L, 8L),
            "System.IntPtr" or "System.UIntPtr" => ((long)pointerSize, (long)pointerSize),
            _ => ((long, long)?)null
        };

        if (primitive is not null)
            return primitive;

        // A user-defined struct: same layout rules, one level deeper
        if (GetLayout(fieldType, depth + 1) is { Count: > 0 } nestedLayout)
        {
            var size = 0L;
            var alignment = 1L;

            foreach (var (field, fieldOffset) in nestedLayout)
            {
                if (GetSizeAndAlignment(field.FieldType, pointerSize, depth + 1) is not var (fieldSize, fieldAlignment))
                    return null;

                size = fieldOffset + fieldSize;
                alignment = fieldAlignment > alignment ? fieldAlignment : alignment;
            }

            return (size, alignment);
        }

        return null;
    }
}
