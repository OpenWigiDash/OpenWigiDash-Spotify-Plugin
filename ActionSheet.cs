using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OpenWigi.Sdk;

namespace SpotifyWidget;

// Toque longo nos widgets pequenos: enquanto o dedo segura, um anel verde enche; completo, abre em tela cheia um menu
// de ações (como o "segurar" do Spotify no celular). Cada widget diz quais ações aparecem.

/// <summary>Um botão do menu. <see cref="On"/> = estado ligado (verde), como aleatório ou curtida.</summary>
public sealed record SheetAction(string Key, string Label, Glyph Glyph, bool On = false, string? Detail = null);

public sealed record ActionSheetState(string Title, string Subtitle, string? ImageUrl, Bitmap? Art, IReadOnlyList<SheetAction> Actions);

public sealed class ActionSheetLayout
{
    public float S { get; private init; }
    public RectangleF Close { get; private init; }
    public RectangleF Cover { get; private init; }
    public RectangleF Head { get; private init; }
    public IReadOnlyList<RectangleF> Buttons { get; private init; } = [];
    public RectangleF Dismiss { get; private init; }

    public static ActionSheetLayout For(PixelSize size, int count)
    {
        float w = size.Width, h = size.Height;
        var s = BrowseLayout.ScaleFor(size);
        var pad = 20 * s;
        var close = new RectangleF(w - pad - 40 * s, 14 * s, 40 * s, 40 * s);
        var cover = new RectangleF(pad, 18 * s, 72 * s, 72 * s);
        var head = RectangleF.FromLTRB(cover.Right + 18 * s, cover.Y, close.Left - 12 * s, cover.Bottom);
        var dismiss = new RectangleF(pad, h - 14 * s - 50 * s, w - pad * 2, 50 * s);
        var top = cover.Bottom + 20 * s;
        var bottom = dismiss.Top - 14 * s;
        var gap = 12 * s;
        var cols = count <= 1 ? 1 : 2;
        var rows = Math.Max(1, (count + cols - 1) / cols);
        var rowH = Math.Min(84 * s, (bottom - top - gap * (rows - 1)) / rows);
        var colW = (w - pad * 2 - gap * (cols - 1)) / cols;
        var buttons = new List<RectangleF>();
        for (var i = 0; i < count; i++)
            buttons.Add(new RectangleF(pad + i % cols * (colW + gap), top + i / cols * (rowH + gap), colW, rowH));
        return new ActionSheetLayout { S = s, Close = close, Cover = cover, Head = head, Buttons = buttons, Dismiss = dismiss };
    }

    /// <summary>Índice do botão; -1 = fechar (X, "Fechar" ou a faixa de baixo até a borda); -2 = nada.</summary>
    public int HitTest(int x, int y)
    {
        var close = Close;
        close.Inflate(8 * S, 8 * S);
        if (close.Contains(x, y) || y >= Dismiss.Top - 6 * S)
            return -1;
        for (var i = 0; i < Buttons.Count; i++)
            if (Buttons[i].Contains(x, y))
                return i;
        return -2;
    }
}

public static partial class Renderer
{
    public static WidgetFrame RenderActionSheet(PixelSize size, WidgetTheme theme, ActionSheetState st, int pressed, string? toast)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        var l = ActionSheetLayout.For(size, st.Actions.Count);
        var s = l.S;
        g.Clear(Background);
        var art = st.Art ?? ImageCache.Shared.Get(st.ImageUrl);
        var tint = (st.ImageUrl is not null ? TintFor(st.ImageUrl) : null) ?? (art is not null ? TintOf(art) : Color.FromArgb(83, 83, 83));
        using (var grad = new LinearGradientBrush(new RectangleF(0, 0, w, l.Cover.Bottom + 80 * s), Mix(tint, Color.Black, 0.4f), Background, LinearGradientMode.Vertical))
            g.FillRectangle(grad, 0, 0, w, l.Cover.Bottom + 80 * s);

        DrawArt(g, art, Rectangle.Round(l.Cover), (int)(5 * s));
        using (var title = Font(theme, 26 * s, bold: true))
        using (var sub = Font(theme, BodyPx * s))
        {
            var hy = l.Head.Y + (l.Head.Height - title.Height - sub.Height) / 2;
            DrawText(g, st.Title, title, Text, new RectangleF(l.Head.X - 2 * s, hy, l.Head.Width, title.Height + 4));
            DrawText(g, st.Subtitle, sub, Color.FromArgb(220, 220, 220), new RectangleF(l.Head.X, hy + title.Height, l.Head.Width, sub.Height + 2));
        }
        using (var circle = new SolidBrush(Color.FromArgb(pressed == -1 ? 200 : 120, 0, 0, 0)))
            g.FillEllipse(circle, l.Close);
        DrawGlyph(g, Glyph.Close, Inset(l.Close, 0.32f), Text);

        using var label = Font(theme, 19 * s, bold: true);
        using var detail = Font(theme, CaptionPx * s);
        for (var i = 0; i < st.Actions.Count; i++)
        {
            var a = st.Actions[i];
            var r = l.Buttons[i];
            var color = pressed == i ? Color.FromArgb(70, 255, 255, 255) : a.On ? Color.FromArgb(40, 30, 215, 96) : Color.FromArgb(22, 255, 255, 255);
            using (var b = new SolidBrush(color))
                FillRound(g, b, r, 10 * s);
            var icon = Math.Min(34 * s, r.Height * 0.5f);
            DrawGlyph(g, a.Glyph, new RectangleF(r.X + 20 * s, r.Y + (r.Height - icon) / 2, icon, icon), a.On ? Accent : Text);
            var tx = r.X + 20 * s + icon + 18 * s;
            var tw = r.Right - tx - 14 * s;
            if (a.Detail is { } d)
            {
                var ty = r.Y + (r.Height - label.Height - detail.Height) / 2;
                DrawText(g, a.Label, label, Text, new RectangleF(tx, ty, tw, label.Height + 2));
                DrawText(g, d, detail, a.On ? Accent : Muted, new RectangleF(tx, ty + label.Height, tw, detail.Height + 2));
            }
            else
            {
                DrawText(g, a.Label, label, Text, new RectangleF(tx, r.Y, tw, r.Height), vcenter: true);
            }
        }
        using (var gray = new SolidBrush(pressed == -1 ? Color.FromArgb(90, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255)))
            FillRound(g, gray, l.Dismiss, l.Dismiss.Height / 2);
        using (var btn = Font(theme, 17 * s, bold: true))
            DrawText(g, "Fechar", btn, Text, l.Dismiss, center: true, vcenter: true);
        DrawToast(g, theme, toast, new RectangleF(0, h * 0.68f, w, h * 0.14f), s * 1.6f);
        return ToFrame(bmp);
    }

    /// <summary>Anel verde por cima do widget enquanto o dedo segura (enche até abrir o menu).</summary>
    public static WidgetFrame WithHoldRing(WidgetFrame frame, float progress)
    {
        var size = frame.Size;
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, size.Width, size.Height);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var src = frame.Pixels.ToArray();
            for (var y = 0; y < size.Height; y++)
                Marshal.Copy(src, y * frame.Stride, data.Scan0 + y * data.Stride, Math.Min(frame.Stride, data.Stride));
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        using (var g = Setup(bmp))
        {
            var p = Math.Clamp(progress, 0f, 1f);
            using (var dim = new SolidBrush(Color.FromArgb((int)(210 * p), 0, 0, 0)))
                g.FillRectangle(dim, rect);
            var d = Math.Min(size.Width, size.Height) * 0.5f;
            var ring = new RectangleF((size.Width - d) / 2, (size.Height - d) / 2, d, d);
            var thick = Math.Max(3, d * 0.09f);
            using (var track = new Pen(Color.FromArgb(90, 255, 255, 255), thick))
                g.DrawEllipse(track, ring);
            using (var arc = new Pen(Accent, thick) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arc, ring, -90, 360 * p);
            var dots = ring;
            dots.Inflate(-d * 0.3f, -d * 0.3f);
            using var white = new SolidBrush(Color.FromArgb((int)(255 * p), 255, 255, 255));
            var r = dots.Width * 0.16f;
            for (var i = -1; i <= 1; i++)
                g.FillEllipse(white, dots.X + dots.Width / 2 + i * r * 2.4f - r, dots.Y + dots.Height / 2 - r, r * 2, r * 2);
        }
        return ToFrame(bmp);
    }
}
