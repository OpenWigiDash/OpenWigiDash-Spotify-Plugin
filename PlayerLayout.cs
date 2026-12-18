using System.Drawing;
using OpenWigi.Sdk;

namespace SpotifyWidget;

/// <summary>Parte do card que o dedo tocou.</summary>
public enum Hit
{
    None, Prev, Play, Next, Seek, VolumeIcon, VolumeBar,
    Like, Add, Lyrics, Queue, Devices, Expand, Shuffle, Repeat,
}

/// <summary>
/// Onde fica cada parte do player. O mesmo cálculo serve para desenhar e para achar o toque, em qualquer tamanho:
/// do 4x2 até a tela cheia (os controles crescem junto, para ficar fácil de acertar com o dedo). No 3x4 (quase
/// quadrado, ~300 px) o player fica <see cref="Compact"/>: ícones do alto espalhados pela largura, controles
/// centralizados e o volume numa linha própria; a capa também abre a tela cheia.
/// </summary>
public sealed record PlayerLayout(
    bool Full,
    bool Wide,
    float Scale,
    RectangleF Art,
    RectangleF Text,
    RectangleF Header,
    RectangleF Like,
    RectangleF Add,
    RectangleF LyricsButton,
    RectangleF Queue,
    RectangleF Devices,
    RectangleF Expand,
    RectangleF LyricsArea,
    RectangleF Seek,
    RectangleF Shuffle,
    RectangleF Prev,
    RectangleF Play,
    RectangleF Next,
    RectangleF Repeat,
    RectangleF VolumeIcon,
    RectangleF VolumeBar,
    RectangleF VolumeText)
{
    public bool TimesBelow => !Wide;

    /// <summary>Player do 3x4: menos largura que o grande, então o volume desce para uma linha só dele.</summary>
    public bool Compact { get; init; }

    private static readonly PlayerLayout Empty = new(false, false, 1, default, default, default, default, default, default, default,
        default, default, default, default, default, default, default, default, default, default, default, default);

    public static PlayerLayout For(PixelSize size)
    {
        float w = size.Width, h = size.Height;
        var wide = w >= h * 1.8f && h < 220;
        // 3x4 e os em pé (3x6, 4x6, 4x8): tudo empilhado, com a capa grande em cima quando sobra altura.
        if (!wide && h >= 220 && w >= 240 && (w < 300 || h > w * 1.05f))
            return CompactFor(w, h);
        var full = wide || (h >= 220 && w >= 300);
        if (!full)
            return Empty;

        float s, pad, play, icon, small, gap, ic, igap;
        RectangleF art;
        float x0, right, cy;
        if (wide)
        {
            s = h / 143f;
            pad = 8 * s;
            var side = h - pad * 2;
            art = new RectangleF(pad, pad, side, side);
            x0 = art.Right + pad * 1.5f;
            right = w - pad;
            play = 40 * s;
            icon = 17 * s;
            small = 15 * s;
            gap = 9 * s;
            ic = 17 * s;
            igap = 9 * s;
            cy = h - pad - play / 2;
        }
        else
        {
            s = Math.Min(h / 290f, w / 402f);
            pad = 16 * s;
            var side = Math.Min(h * 0.42f, w * 0.34f);
            art = new RectangleF(pad, pad, side, side);
            x0 = pad;
            right = w - pad;
            play = 58 * s;
            icon = 24 * s;
            small = 21 * s;
            gap = 14 * s;
            ic = 24 * s;
            igap = 14 * s;
            cy = h - pad - play / 2;
        }

        // Controles: aleatório, anterior, play, próxima, repetir; depois o volume.
        var shuffle = new RectangleF(x0 + (wide ? 0 : 2 * s), cy - small / 2, small, small);
        var prev = new RectangleF(shuffle.Right + gap, cy - icon / 2, icon, icon);
        var playRect = new RectangleF(prev.Right + gap, cy - play / 2, play, play);
        var next = new RectangleF(playRect.Right + gap, cy - icon / 2, icon, icon);
        var repeat = new RectangleF(next.Right + gap, cy - small / 2, small, small);
        var spk = icon * 0.9f;
        var volIcon = new RectangleF(repeat.Right + gap * 1.6f, cy - spk / 2, spk, spk);
        var barLeft = volIcon.Right + 10 * s;
        var withNumber = right - barLeft >= 130 * s;
        var volText = withNumber ? new RectangleF(right - 30 * s, cy - 10 * s, 30 * s, 20 * s) : new RectangleF(right, cy, 0, 0);
        var volBar = RectangleF.FromLTRB(barLeft, cy - 2.5f * s, withNumber ? volText.Left - 10 * s : right, cy + 2.5f * s);

        // Ícones do alto, da direita para a esquerda: tela cheia, dispositivos, fila, letra, playlist, curtir.
        var top = pad;
        var expand = new RectangleF(right - ic, top, ic, ic);
        var devices = new RectangleF(expand.Left - igap - ic, top, ic, ic);
        var queue = new RectangleF(devices.Left - igap - ic, top, ic, ic);
        var lyrics = new RectangleF(queue.Left - igap - ic, top, ic, ic);
        var add = new RectangleF(lyrics.Left - igap - ic, top, ic, ic);
        var like = new RectangleF(add.Left - igap - ic, top, ic, ic);
        var textLeft = wide ? x0 : art.Right + pad;
        var header = RectangleF.FromLTRB(textLeft, top, like.Left - igap, top + ic);

        RectangleF seek, text, lyricsArea;
        if (wide)
        {
            seek = RectangleF.FromLTRB(x0, playRect.Top - 10 * s, right, playRect.Top - 7 * s);
            text = RectangleF.FromLTRB(x0, header.Bottom + 2 * s, right, seek.Top - 4 * s);
            lyricsArea = text;
        }
        else
        {
            var timesHeight = 16 * s;
            var seekY = Math.Max(art.Bottom + 18 * s, playRect.Top - timesHeight - 24 * s);
            seek = new RectangleF(pad, seekY, w - pad * 2, 5 * s);
            text = RectangleF.FromLTRB(textLeft, header.Bottom + 4 * s, right, art.Bottom);
            // Com a letra aberta a capa some e a letra ocupa a largura toda, do cabeçalho até a barra.
            lyricsArea = RectangleF.FromLTRB(pad, header.Bottom + 8 * s, right, seek.Top - 12 * s);
        }
        return new PlayerLayout(true, wide, s, art, text, header, like, add, lyrics, queue, devices, expand, lyricsArea,
            seek, shuffle, prev, playRect, next, repeat, volIcon, volBar, volText);
    }

    /// <summary>
    /// Layout do 3x4 (~299x290). De cima para baixo: os seis ícones espalhados pela largura (alvos maiores que
    /// no grande, sem o rótulo SPOTIFY), capa com a música do lado, progresso com os tempos, controles
    /// centralizados e o volume embaixo.
    /// </summary>
    private static PlayerLayout CompactFor(float w, float h)
    {
        var s = Math.Min(h / 290f, w / 299f);
        var pad = 14 * s;
        var right = w - pad;

        // Ícones do alto, da esquerda para a direita: curtir, playlist, letra, fila, dispositivos, tela cheia.
        var ic = 24 * s;
        var igap = (w - pad * 2 - ic * 6) / 5;
        var top = pad - 2 * s;
        RectangleF Icon(int i) => new(pad + i * (ic + igap), top, ic, ic);
        var like = Icon(0);
        var add = Icon(1);
        var lyrics = Icon(2);
        var queue = Icon(3);
        var devices = Icon(4);
        var expand = Icon(5);
        var header = new RectangleF(pad, top, 0, ic);

        var side = Math.Min(92 * s, (w - pad * 3) * 0.4f);
        var art = new RectangleF(pad, header.Bottom + 10 * s, side, side);
        var text = RectangleF.FromLTRB(art.Right + 12 * s, art.Top, right, art.Bottom);

        // Volume na última linha; os controles logo acima; o progresso entre a capa e os controles.
        var vy = h - pad - 9 * s;
        var spk = 18 * s;
        var volIcon = new RectangleF(pad, vy - spk / 2, spk, spk);
        var volText = new RectangleF(right - 30 * s, vy - 10 * s, 30 * s, 20 * s);
        var volBar = RectangleF.FromLTRB(volIcon.Right + 10 * s, vy - 2.5f * s, volText.Left - 10 * s, vy + 2.5f * s);

        float play = 48 * s, icon = 22 * s, small = 19 * s, gap = 18 * s;
        var cy = vy - 22 * s - play / 2;
        var x = (w - (small * 2 + icon * 2 + play + gap * 4)) / 2;
        var shuffle = new RectangleF(x, cy - small / 2, small, small);
        var prev = new RectangleF(shuffle.Right + gap, cy - icon / 2, icon, icon);
        var playRect = new RectangleF(prev.Right + gap, cy - play / 2, play, play);
        var next = new RectangleF(playRect.Right + gap, cy - icon / 2, icon, icon);
        var repeat = new RectangleF(next.Right + gap, cy - small / 2, small, small);

        var seekY = Math.Max(art.Bottom + 16 * s, playRect.Top - 16 * s - 24 * s);
        // Em pé (3x6, 4x6, 4x8): sobra altura. A capa cresce centralizada e a música vai para baixo dela.
        var textH = 46 * s;
        var tallTop = header.Bottom + 12 * s;
        var tallSide = Math.Min(w - pad * 2, playRect.Top - 40 * s - 14 * s - textH - tallTop);
        if (h > w * 1.05f && tallSide > side * 1.4f)
        {
            art = new RectangleF((w - tallSide) / 2, tallTop, tallSide, tallSide);
            text = new RectangleF(pad, art.Bottom + 8 * s, w - pad * 2, textH);
            seekY = Math.Max(text.Bottom + 6 * s, playRect.Top - 16 * s - 24 * s);
        }
        var seek = new RectangleF(pad, seekY, w - pad * 2, 5 * s);
        var lyricsArea = RectangleF.FromLTRB(pad, header.Bottom + 8 * s, right, seek.Top - 12 * s);

        return new PlayerLayout(true, false, s, art, text, header, like, add, lyrics, queue, devices, expand, lyricsArea,
            seek, shuffle, prev, playRect, next, repeat, volIcon, volBar, volText) { Compact = true };
    }

    /// <summary>
    /// Qual controle fica em (x, y), com uma folga em volta para o dedo. No 3x4 a capa também é o botão de tela
    /// cheia (<paramref name="artExpands"/>: só quando a capa aparece, sem a letra aberta e com algo tocando).
    /// </summary>
    public Hit HitTest(int x, int y, bool artExpands = false)
    {
        if (!Full)
            return Hit.None;
        var slack = Math.Max(10, 10 * Scale);
        var iconSlack = Math.Min(slack, 7 * Scale); // os ícones do alto são vizinhos: folga menor para não pegar o do lado
        if (Grow(Play, slack).Contains(x, y)) return Hit.Play;
        if (Grow(Prev, slack).Contains(x, y)) return Hit.Prev;
        if (Grow(Next, slack).Contains(x, y)) return Hit.Next;
        if (Grow(Shuffle, slack).Contains(x, y)) return Hit.Shuffle;
        if (Grow(Repeat, slack).Contains(x, y)) return Hit.Repeat;
        if (Grow(Like, iconSlack).Contains(x, y)) return Hit.Like;
        if (Grow(Add, iconSlack).Contains(x, y)) return Hit.Add;
        if (Grow(LyricsButton, iconSlack).Contains(x, y)) return Hit.Lyrics;
        if (Grow(Queue, iconSlack).Contains(x, y)) return Hit.Queue;
        if (Grow(Devices, iconSlack).Contains(x, y)) return Hit.Devices;
        if (Grow(Expand, iconSlack).Contains(x, y)) return Hit.Expand;
        if (Grow(VolumeIcon, slack).Contains(x, y)) return Hit.VolumeIcon;
        if (RectangleF.FromLTRB(VolumeBar.Left - 6, VolumeBar.Top - 22 * Scale, Math.Max(VolumeBar.Right, VolumeText.Right) + 6, VolumeBar.Bottom + 22 * Scale).Contains(x, y)) return Hit.VolumeBar;
        if (RectangleF.FromLTRB(Seek.Left - 6, Seek.Top - 22 * Scale, Seek.Right + 6, Seek.Bottom + 24 * Scale).Contains(x, y)) return Hit.Seek;
        if (Compact && artExpands && Art.Contains(x, y)) return Hit.Expand;
        return Hit.None;
    }

    /// <summary>Fração (0..1) de uma barra na posição <paramref name="x"/>.</summary>
    public static float Fraction(RectangleF bar, int x) => bar.Width <= 0 ? 0 : Math.Clamp((x - bar.X) / bar.Width, 0f, 1f);

    internal static RectangleF Grow(RectangleF r, float by)
    {
        r.Inflate(by, by);
        return r;
    }
}

/// <summary>Tudo o que o player precisa para desenhar um quadro.</summary>
public sealed record PlayerView(
    NowPlaying Np,
    DateTimeOffset Now,
    VolumeState Volume,
    Hit Pressed,
    bool ShowLyrics,
    LyricsResult? Lyrics,
    bool? Liked,
    bool Connected,
    bool Fullscreen,
    string? Toast,
    bool? Shuffle = null,
    string? Repeat = null,
    string? RemoteDevice = null);
