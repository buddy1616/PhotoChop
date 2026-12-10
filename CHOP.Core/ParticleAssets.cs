using System.Text.Json.Serialization;

namespace Chop.Core;

public sealed record ParticleAsset(string Id, string Name, string Extension, int Width, int Height)
{
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int MaxCount = 256;
    public const string RaindropId = "raindrop";
    [JsonIgnore] public byte[]? Data { get; init; }

    public static ParticleAsset Raindrop { get; } = new(RaindropId, "Raindrop", "png", 3, 24)
    {
        Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAAYCAYAAAA/OUfnAAAARElEQVR4nGOYuukYBxDLg2gGICEIxHYgGsSRAuI4EA3iKAFxLYgeJhwZIM4A0SCOOBAHg2iMMOAGYi0QDeKwAbEoiAYAr/aivArDWm0AAAAASUVORK5CYII=")
    };

    public static IReadOnlyList<ParticleAsset> BuiltIns { get; } =
    [
        Raindrop,
        new("mist-dot", "Mist Dot", "png", 9, 9)
        {
            Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAkAAAAJCAYAAADgkQYQAAAAVklEQVR4nGM4cP4OAxJmBGImKA0XR1bACsTcQMwHpVnRFYEEBIFYAYjVobQgTCHMCm6ohDUQ+0BpBag4IwPUDXxQE0AKaqG0OlSciWiTiHIT0b7DG04AJuDJHWY1RUwAAAAASUVORK5CYII=")
        },
        new("snowflake", "Snowflake", "png", 19, 19)
        {
            Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABMAAAATCAYAAAByUDbMAAAAt0lEQVR4nGO49vonAxHYihh1xBr0ghgD6WqYHxAfghp2CMonyjBLJLY+EAdDDdmJRgdD5TH0wQQ0oQq3AXELlH0Kh8tOQfktUPUvoPpRXBYIxEehktOBeDEOly2Gyr+Aqg/EFWY1QPwAiJ9AFVegRUAFlP0Eqq4GXwTADNsFxIugGs+i0Yug8gQNA/k9FskwkGvWQQ1ZB+XDDIuFhRVdXEa1MKNabFI9nVEtB1A9bw6tIgjZQILqAKTVRit1sqipAAAAAElFTkSuQmCC")
        },
        new("ember", "Ember", "png", 7, 7)
        {
            Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAcAAAAHCAYAAADEUlfTAAAAKElEQVR4nGP4tTicAQlzIfPRJcyRFaBL1CIrQJe4jqyAoE6CdmJ1LQA2GmSw6OBt1AAAAABJRU5ErkJggg==")
        }
    ];

    public static string Identify(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > MaxBytes)
            throw new InvalidDataException("Particle images must be PNG or WebP files up to 32 MiB.");
        if (data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "png";
        if (data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8)) return "webp";
        throw new InvalidDataException("Choose a PNG or WebP particle image.");
    }

    public void Validate()
    {
        if (!Format.ValidId(Id) || string.IsNullOrWhiteSpace(Name) || Name.Length > 128 ||
            Extension is not ("png" or "webp"))
            throw new InvalidDataException("Invalid particle image metadata.");
        Format.Dimensions(Width, Height);
    }
}

public sealed record ParticleImport(string Id, string Name, byte[] Data);

public sealed record ParticleEmitterSettings(string AssetId, Replication Options)
{
    public static ParticleEmitterSettings Create(int seed) =>
        new(ParticleAsset.RaindropId, new(Type: ReplicationType.ParticleEmitter, Seed: seed));

    public ParticleAsset Validate(Document document)
    {
        if (Options is null || Options.Type != ReplicationType.ParticleEmitter ||
            document.ParticleCatalog().FirstOrDefault(asset => asset.Id == AssetId) is not { } sprite)
            throw new InvalidDataException("Choose a particle image and an emitter type.");
        Options.Validate();
        return sprite;
    }
}
