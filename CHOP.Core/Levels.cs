namespace Chop.Core;

public enum LevelsChannel { Rgb, Red, Green, Blue }

public sealed record LevelsArgs(double InputBlack = 0, double Gamma = 1, double InputWhite = 255,
    double OutputBlack = 0, double OutputWhite = 255, LevelsChannel Channel = LevelsChannel.Rgb)
{
    public void Validate()
    {
        static bool ByteRange(double value) => double.IsFinite(value) && value is >= 0 and <= 255;
        if (!ByteRange(InputBlack) || !ByteRange(InputWhite) || InputBlack >= InputWhite ||
            !ByteRange(OutputBlack) || !ByteRange(OutputWhite) || !double.IsFinite(Gamma) ||
            Gamma is < .01 or > 10 || !Enum.IsDefined(Channel))
            throw new InvalidDataException("Use input and output levels from 0 to 255, input black below white, and gamma from 0.01 to 10.");
    }

    public Func<double, double> Curve()
    {
        double inputRange = InputWhite - InputBlack, outputRange = (OutputWhite - OutputBlack) / 255;
        double exponent = 1 / Gamma, floor = OutputBlack / 255;
        return sample => floor + outputRange * Math.Pow(Math.Clamp((sample * 255 - InputBlack) / inputRange, 0, 1), exponent);
    }
}
