using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.GameTask.Music.Skins;

namespace BetterPetitPlanet.View.Controls.Music;

/// <summary>
/// Shared visual helpers for instrument skin gallery thumbnails and playfield preview.
/// </summary>
internal static class InstrumentPlayfieldVisuals
{
    public static ImageSource? LoadImageFile(string? path, int decodeWidth = 360)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0)
                bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static ImageSource CreateStylizedThumbnail(MusicSkinInfo info)
    {
        uint backdropRgb = 0x162436;
        uint primaryRgb = 0x7FE3C4;
        uint secondaryRgb = 0xF4C85D;

        if (info.Id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
        {
            var def = MusicReferenceSkinCatalog.Find(info.Id);
            if (def != null)
            {
                backdropRgb = def.Backdrop;
                primaryRgb = def.Accent.Primary;
                secondaryRgb = def.Accent.Secondary;
            }
        }

        var backdrop = ColorFromRgb(backdropRgb);
        var primary = ColorFromRgb(primaryRgb);
        var secondary = ColorFromRgb(secondaryRgb);

        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb((byte)Math.Max(0, backdrop.R * 0.7), (byte)Math.Max(0, backdrop.G * 0.7), (byte)Math.Max(0, backdrop.B * 0.7)),
                Color.FromRgb((byte)Math.Min(255, backdrop.R + primary.R / 5), (byte)Math.Min(255, backdrop.G + primary.G / 5), (byte)Math.Min(255, backdrop.B + primary.B / 5)),
                new Point(0, 0), new Point(0, 1));
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, 240, 110));

            var guidePen = new Pen(FrozenBrush(Color.FromArgb(65, 255, 255, 255)), 1.0);
            guidePen.Freeze();
            for (int i = 0; i < 7; i++)
            {
                double x = 36 + i * 28;
                dc.DrawLine(guidePen, new Point(x, 12), new Point(x, 86));
            }

            var strikePen = new Pen(FrozenBrush(Color.FromArgb(200, secondary.R, secondary.G, secondary.B)), 2.0);
            strikePen.Freeze();
            dc.DrawLine(strikePen, new Point(22, 86), new Point(218, 86));

            var holdBrush = FrozenBrush(Color.FromArgb(165, primary.R, primary.G, primary.B));
            dc.DrawRoundedRectangle(holdBrush, null, new Rect(58, 22, 12, 64), 4, 4);
            dc.DrawRoundedRectangle(holdBrush, null, new Rect(170, 32, 12, 54), 4, 4);

            var primaryBrush = FrozenBrush(primary);
            var secondaryBrush = FrozenBrush(secondary);
            dc.DrawEllipse(primaryBrush, null, new Point(64, 86), 8, 8);
            dc.DrawEllipse(secondaryBrush, null, new Point(120, 52), 8, 8);
            dc.DrawEllipse(secondaryBrush, null, new Point(148, 36), 8, 8);
            dc.DrawEllipse(primaryBrush, null, new Point(176, 86), 8, 8);
        }

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static Color ColorFromRgb(uint rgb) =>
        Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush FrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
