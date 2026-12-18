namespace Chop.Core;

public enum CloudAlgorithm { Gradient, Value, Turbulence }

public sealed record CloudsArgs(string Foreground, string Background, CloudAlgorithm Algorithm, int Seed,
    double Scale, int Detail, bool Difference = false)
{
    public void Validate()
    {
        Format.Color(Foreground);
        Format.Color(Background);
        if (!Enum.IsDefined(Algorithm) || Seed < 0 || !double.IsFinite(Scale) || Scale is < 4 or > 4096 ||
            Detail is < 1 or > 8)
            throw new InvalidDataException("Choose a cloud algorithm, a nonnegative seed, 4–4096 px scale, and 1–8 detail levels.");
    }
}
