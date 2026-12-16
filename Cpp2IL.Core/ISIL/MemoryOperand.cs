using System;
using System.Text;

namespace Cpp2IL.Core.ISIL;

/// <summary>
/// Memory operand in the format of [base+addend+index*scale]
/// </summary>
public struct MemoryOperand(IOperand? baseRegister = null, IOperand? indexRegister = null, long addend = 0, int scale = 0) : IOperand, IEquatable<MemoryOperand>
{
    public IOperand? Base = baseRegister;
    public IOperand? Index = indexRegister;
    public long Addend = addend;
    public int Scale = scale;

    /// <summary>
    /// How many bytes the machine instruction read or wrote here, 0 when unknown. An access narrower than
    /// the struct found at the offset is an access to that struct's member.
    /// </summary>
    public int Width;

    public bool IsConstant => Base == null && Index == null && Scale == 0;

    // Width describes the access, not the location, so it takes no part in equality
    public bool Equals(MemoryOperand other) =>
        object.Equals(Base, other.Base) && object.Equals(Index, other.Index) && Addend == other.Addend && Scale == other.Scale;

    public override bool Equals(object? obj) => obj is MemoryOperand other && Equals(other);

    public override int GetHashCode() => (Base, Index, Addend, Scale).GetHashCode();

    public override string ToString()
    {
        var sb = new StringBuilder("[");
        var needsPlus = false;

        if (Base != null)
        {
            sb.Append(Base);
            needsPlus = true;
        }

        if (Addend != 0)
        {
            if (needsPlus || Addend < 0)
                sb.Append(Addend > 0 ? '+' : '-');
            sb.Append($"{Math.Abs(Addend):X}");
            needsPlus = true;
        }

        if (Index != null)
        {
            if (needsPlus)
                sb.Append('+');
            sb.Append(Index);

            if (Scale > 1)
            {
                sb.Append('*');
                sb.Append(Scale);
            }
        }

        sb.Append(']');
        return sb.ToString();
    }
}
