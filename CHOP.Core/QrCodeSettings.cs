namespace Chop.Core;

public sealed record QrCodeSettings(string Content = "https://github.com/buddy1616/PhotoChop", bool BlankCenter = false)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Content) || System.Text.Encoding.UTF8.GetByteCount(Content) > 512)
            throw new InvalidDataException("Enter QR content between 1 and 512 UTF-8 bytes.");
    }
}
