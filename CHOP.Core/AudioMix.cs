namespace Chop.Core;

public sealed record AudioMix(double Volume = 1, double Pan = 0, double BassDb = 0, double MidDb = 0, double TrebleDb = 0,
    bool Mute = false, bool Solo = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasEq => BassDb != 0 || MidDb != 0 || TrebleDb != 0;

    public void Validate()
    {
        if (!Within(Volume, 0, 1) || !Within(Pan, -1, 1) ||
            !Within(BassDb, -24, 24) || !Within(MidDb, -24, 24) || !Within(TrebleDb, -24, 24))
            throw new InvalidDataException("Use 0–100% volume, −100–100 pan, and −24–24 dB EQ.");

        static bool Within(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
    }

    public AudioMix WithTrack(AudioMix track) => new(Volume * track.Volume, Math.Clamp(Pan + track.Pan, -1, 1),
        BassDb + track.BassDb, MidDb + track.MidDb, TrebleDb + track.TrebleDb, track.Mute, track.Solo);
}

public sealed record AudioMixEdit(AudioMix Mix, int? Track = null, bool AllKeyframes = false);
