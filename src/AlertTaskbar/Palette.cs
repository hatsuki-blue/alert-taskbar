using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>気象庁の震度配色に準じた色。</summary>
internal static class Palette
{
    public static readonly Color Eew = Color.FromArgb(0xC8, 0x10, 0x2E);
    public static readonly Color Warning = Color.FromArgb(0xFF, 0xB3, 0x00);
    public static readonly Color Accent = Color.FromArgb(0x4C, 0x9B, 0xF0);
    public static readonly Color Surface = Color.FromArgb(0x20, 0x22, 0x26);
    public static readonly Color SurfaceAlt = Color.FromArgb(0x2B, 0x2E, 0x33);
    public static readonly Color Text = Color.FromArgb(0xF5, 0xF5, 0xF5);
    public static readonly Color SubText = Color.FromArgb(0xB8, 0xBC, 0xC4);
    private static readonly Color Neutral = Color.FromArgb(0x6B, 0x70, 0x78);

    public static (Color Back, Color Fore) ForScale(int scale) => scale switch
    {
        10 => (Color.FromArgb(0xF2, 0xF2, 0xFF), Color.Black),
        20 => (Color.FromArgb(0x00, 0xAA, 0xFF), Color.Black),
        30 => (Color.FromArgb(0x00, 0x41, 0xFF), Color.White),
        40 => (Color.FromArgb(0xFA, 0xE6, 0x96), Color.Black),
        45 or 46 => (Color.FromArgb(0xFF, 0xE6, 0x00), Color.Black),
        50 => (Color.FromArgb(0xFF, 0x99, 0x00), Color.Black),
        55 => (Color.FromArgb(0xFF, 0x28, 0x00), Color.White),
        60 => (Color.FromArgb(0xA5, 0x00, 0x21), Color.White),
        70 => (Color.FromArgb(0xB4, 0x00, 0x68), Color.White),
        _ => (Neutral, Color.White),
    };

    public static Font Font(float pixels, FontStyle style = FontStyle.Regular) =>
        new("Yu Gothic UI", pixels, style, GraphicsUnit.Pixel);

    /// <summary>文字列が幅に収まる大きさのフォント。長いときだけ、元の大きさの6割まで縮める。</summary>
    public static Font FittingFont(Graphics g, string text, float pixels, FontStyle style, float width)
    {
        var (size, smallest) = (pixels, pixels * 0.6f);
        while (true)
        {
            var font = Font(size, style);
            var measured = g.MeasureString(text, font).Width;
            if (measured <= width || size <= smallest) return font;
            font.Dispose();
            // 文字の幅は大きさに正確には比例しない。計算だけで決めると最後の1文字が欠けることがあるので、収まるまで確かめる
            size = Math.Max(smallest, size * Math.Min(0.98f, width / measured));
        }
    }

    /// <summary>折り返した文章が枠の高さに収まる大きさのフォント。長いときだけ、元の大きさの7割まで縮める。</summary>
    public static Font FittingFont(Graphics g, string text, float pixels, FontStyle style, SizeF area)
    {
        for (var ratio = 1f; ; ratio -= 0.05f)
        {
            var font = Font(pixels * ratio, style);
            if (ratio <= 0.7f || g.MeasureString(text, font, (int)area.Width).Height <= area.Height) return font;
            font.Dispose();
        }
    }

    /// <summary>震度の数字入りの角丸バッジ。「5弱」などは数字を大きく、強弱を小さく描く。</summary>
    public static void DrawBadge(Graphics g, RectangleF bounds, int scale)
    {
        var (back, fore) = ForScale(scale);
        using var path = RoundedRectangle(bounds, bounds.Height * 0.18f);
        using var backBrush = new SolidBrush(back);
        using var foreBrush = new SolidBrush(fore);
        g.FillPath(backBrush, path);

        var label = Intensity.ShortLabel(scale);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        if (label.Length == 1)
        {
            using var font = Font(bounds.Height * 0.72f, FontStyle.Bold);
            g.DrawString(label, font, foreBrush, bounds, format);
            return;
        }
        using var digit = Font(bounds.Height * 0.66f, FontStyle.Bold);
        using var suffix = Font(bounds.Height * 0.38f, FontStyle.Bold);
        g.DrawString(label[..1], digit, foreBrush,
            new RectangleF(bounds.X, bounds.Y, bounds.Width * 0.62f, bounds.Height), format);
        g.DrawString(label[1..], suffix, foreBrush,
            new RectangleF(bounds.X + bounds.Width * 0.5f, bounds.Y + bounds.Height * 0.12f, bounds.Width * 0.46f, bounds.Height), format);
    }

    /// <summary>短い言葉の入った角丸バッジ。</summary>
    public static void DrawBadge(Graphics g, RectangleF bounds, StripBadge badge)
    {
        using var path = RoundedRectangle(bounds, bounds.Height * 0.18f);
        using var back = new SolidBrush(badge.Back);
        using var fore = new SolidBrush(badge.Fore);
        using var font = FittingFont(g, badge.Text, bounds.Height * 0.62f, FontStyle.Bold, bounds.Width);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        g.FillPath(back, path);
        g.DrawString(badge.Text, font, fore, bounds, format);
    }

    public static System.Drawing.Drawing2D.GraphicsPath RoundedRectangle(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
