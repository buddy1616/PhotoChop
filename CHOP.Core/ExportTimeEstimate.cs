namespace Chop.Core;

public sealed class ExportTimeEstimate
{
    private int firstFrame;
    private TimeSpan firstSample;

    public TimeSpan? Remaining(ExportFrameProgress progress, TimeSpan elapsed)
    {
        if (firstFrame == 0)
        {
            firstFrame = progress.Completed;
            firstSample = elapsed;
        }
        int measuredFrames = progress.Completed - firstFrame;
        int remainingFrames = progress.Total - progress.Completed;
        double measuredSeconds = (elapsed - firstSample).TotalSeconds;
        if (measuredFrames < 24 || measuredSeconds < 3 || remainingFrames <= 0) return null;
        return TimeSpan.FromSeconds(remainingFrames * measuredSeconds / measuredFrames);
    }
}
