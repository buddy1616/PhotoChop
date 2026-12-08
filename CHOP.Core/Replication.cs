namespace Chop.Core;

public enum ReplicationDirection { None, Negative, Positive, Both }

public sealed record Replication(ReplicationDirection Horizontal = ReplicationDirection.Positive, int Columns = 1,
    int HorizontalSpacing = 0, ReplicationDirection Vertical = ReplicationDirection.None, int Rows = 1, int VerticalSpacing = 0)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Horizontal) || !Enum.IsDefined(Vertical) || Columns is < 0 or > 32 || Rows is < 0 or > 32 ||
            HorizontalSpacing is < 0 or > Format.MaxDimension || VerticalSpacing is < 0 or > Format.MaxDimension)
            throw new InvalidDataException("Use 0–32 copies per direction and nonnegative spacing in pixels.");
    }
}
