namespace Strapontin.Core;

/// L'icône du son selon l'état réel du lecteur : coupé (ou à 0), puis une, deux ou trois ondes selon le volume.
/// (Avant la 0.1.3, l'icône ne dépendait que du volume : couper le son ne la changeait pas.)
public enum VolumeLevel { Muted, Low, Medium, High }

public static class VolumeIcon
{
    public static VolumeLevel Level(double volume, bool muted)
    {
        if (muted || volume <= 0) return VolumeLevel.Muted;
        if (volume < 34) return VolumeLevel.Low;
        if (volume < 67) return VolumeLevel.Medium;
        return VolumeLevel.High;
    }

    /// Glyphe Segoe Fluent Icons / MDL2 correspondant.
    public static string Glyph(double volume, bool muted) => Level(volume, muted) switch
    {
        VolumeLevel.Muted => "",
        VolumeLevel.Low => "",
        VolumeLevel.Medium => "",
        _ => "",
    };
}
