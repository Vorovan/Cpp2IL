using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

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

    /// <summary>
    /// The instance field at an offset into an object or struct of the type, inherited fields included. A field
    /// of an instantiation comes back with the type arguments filled in. Null when the offset can't be told
    /// without guessing.
    /// </summary>
    public static FieldAnalysisContext? FindFieldAtOffset(TypeAnalysisContext owner, long targetOffset)
    {
        var pointerSize = owner.AppContext.Binary.PointerSizeBytes;
        var offset = HeaderSize(owner, pointerSize);
        return FindField(owner, targetOffset, pointerSize, ref offset, [], out _);
    }

    // Base classes first, carrying the offset on into the type's own fields. layoutKnown says the whole of the
    // type was laid out, so that what derives from it can go on from where it ended.
    private static FieldAnalysisContext? FindField(TypeAnalysisContext owner, long targetOffset, int pointerSize,
        ref long offset, HashSet<TypeAnalysisContext> visited, out bool layoutKnown)
    {
        layoutKnown = false;
        var instance = owner as GenericInstanceTypeAnalysisContext;
        var definition = instance?.GenericType ?? owner;
        if (!visited.Add(definition) || instance?.GenericArguments.Any(a => a.IsValueType) == true)
            return null;

        var baseType = definition.BaseType;
        if (baseType != null)
        {
            if (instance != null)
                baseType = GenericInstantiation.Instantiate(baseType, instance.GenericArguments, []);

            var inherited = FindField(baseType, targetOffset, pointerSize, ref offset, visited, out var baseKnown);
            if (inherited != null || !baseKnown)
                return inherited;

            if (offset % pointerSize != 0)
                return null; // avoid guessing base tail padding
        }

        foreach (var declaredField in definition.Fields)
        {
            if (declaredField.IsStatic)
                continue;

            var field = instance == null ? declaredField : new ConcreteGenericFieldAnalysisContext(declaredField, instance);
            if (GetSizeAndAlignment(field.FieldType, pointerSize) is not var (size, alignment))
                return null;

            if (instance != null || definition.GenericParameters.Count > 0)
            {
                offset = (offset + alignment - 1) & ~(alignment - 1);
            }
            else
            {
                if (field.Offset < offset)
                    return null;
                offset = field.Offset;
            }

            if (offset == targetOffset)
                return field;

            offset += size;
        }

        layoutKnown = true;
        return null;
    }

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

        // Inherited instance fields shift the layout; not modelled here, so bail rather than guess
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
        if (AnalysisHelpers.PrimitiveSizeAndAlignment(fieldType, pointerSize) is { } primitive)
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
