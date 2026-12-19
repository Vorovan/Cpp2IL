using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.ISIL;

public class FieldReference(FieldAnalysisContext field, LocalVariable local, int offset) : IOperand
{
    public FieldAnalysisContext Field = field;
    public LocalVariable Local = local;
    public int Offset = offset;

    /// <summary>
    /// How many bytes the access this was resolved from read or wrote, 0 when that is not known. More than the
    /// field holds means the access took in the members after it as well.
    /// </summary>
    public int Width;

    public override string ToString() => $"{Local.Name}.{Field.Name} ({Field.FieldType.FullName})";
}
