using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class EffectClipboardTests
{
    [Fact]
    public void PasteAppendsCompatibleEffectsInOrderWithNewIdsAndUsesDestinationLight()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 60, 60)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("raster", "Raster", LayerKind.Raster)));
        engine.Execute(Command.Of("document.globalLight", 45));
        engine.Execute(Command.Of("effect.add", new Effect("pasted-effect-1", EffectKind.Grayscale), "raster"));
        Effect[] copied =
        [
            new("fill", EffectKind.PathFill),
            new("overlay", EffectKind.ColorOverlay),
            new("shadow", EffectKind.DropShadow, UseGlobalLight: true)
        ];
        engine.Execute(Command.Of("effect.paste", copied, "raster"));
        var effects = engine.Current!.Layers.Single().Effects;
        Assert.Equal(new[] { EffectKind.Grayscale, EffectKind.ColorOverlay, EffectKind.DropShadow }, effects.Select(effect => effect.Kind));
        Assert.Equal(3, effects.Select(effect => effect.Id).Distinct().Count());
        Assert.Equal(225, effects[2].A);
        Assert.Equal(45, engine.Current.GlobalLightAngle);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Single(engine.Current!.Layers.Single().Effects);
    }
}
