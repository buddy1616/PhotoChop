namespace Chop.Core;

public enum QrModuleShape { Square, Dot }

public sealed record QrCodeSettings(string Content = "https://github.com/buddy1616/PhotoChop", bool BlankCenter = false,
    QrModuleShape ModuleShape = QrModuleShape.Square, double CornerRadius = 0, int Padding = 4,
    string Background = "#FFFFFFFF", string Ink = "#FF000000", int CenterPercent = 12, byte[]? CenterImage = null, double CenterImageScale = 100)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Content) || System.Text.Encoding.UTF8.GetByteCount(Content) > 512)
            throw new InvalidDataException("Enter QR content between 1 and 512 UTF-8 bytes.");
        if (!Enum.IsDefined(ModuleShape) || !double.IsFinite(CornerRadius) || CornerRadius is < 0 or > 128 || Padding is < 4 or > 24)
            throw new InvalidDataException("Use 4–24 modules of padding and a corner radius from 0 to 128 pixels.");
        if (CenterPercent is < 10 or > 40)
            throw new InvalidDataException("Use a center opening between 10% and 40% of the code width.");
        if (!double.IsFinite(CenterImageScale) || CenterImageScale is < 1 or > 100)
            throw new InvalidDataException("Use a center image scale between 1% and 100%.");
        if (CenterImage is { Length: > 4_000_000 })
            throw new InvalidDataException("The center image exceeds the project manifest size limit.");
        Format.Color(Background);
        Format.Color(Ink);
    }
}
