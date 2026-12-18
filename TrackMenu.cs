using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Extensions.Logging;
using OpenWigi.Sdk;

namespace SpotifyWidget;

// Segurar uma música numa lista (playlist, álbum, Curtidas, artista, fila): menu com fila, curtir, salvar em, tirar da
// playlist, letra, ir para o artista/álbum e copiar o link. O "Salvar em" e a letra abrem por cima da lista e, ao
// fechar, a lista continua onde estava.

/// <summary>Onde a música foi segurada: o que dá para fazer ali.</summary>
/// <param name="PlaylistUri">Playlist aberta (para "Tirar desta playlist", se ela for sua).</param>
/// <param name="InLiked">A lista é das Curtidas (já se sabe que está curtida; tirar some da lista).</param>
/// <param name="Open">Abre artista ou álbum na tela da playlist (uri, nome, capa); nulo = sem "Ir para".</param>
/// <param name="Removed">A música saiu da lista aberta (tirada da playlist ou das Curtidas).</param>
/// <param name="Editable">Já se sabe se a playlist é sua (nulo = pergunta ao Spotify).</param>
/// <param name="Move">Abre o "mover na playlist" desta música (nulo = a lista não deixa mover).</param>
/// <param name="Select">Entra no modo de seleção com esta música marcada.</param>
public sealed record TrackMenuOptions(string? PlaylistUri = null, string? PlaylistName = null, bool InLiked = false,
    Func<string, string, string?, Task>? Open = null, Action<string>? Removed = null, bool? Editable = null,
    Action<ListItem>? Move = null, Action<ListItem>? Select = null);

/// <summary>Letra de uma música qualquer, página por página (sem tempo: não é a que está tocando).</summary>
public sealed record LyricsPageState(NowPlaying Track, string? ImageUrl, int Page);

public sealed class LyricsPageLayout
{
    public float S { get; private init; }
    public RectangleF Close { get; private init; }
    public RectangleF Cover { get; private init; }
    public RectangleF Head { get; private init; }
    public RectangleF Body { get; private init; }
    public int Columns { get; private init; }
    public int LinesPerColumn { get; private init; }
    public float LineH { get; private init; }
    public RectangleF Prev { get; private init; }
    public RectangleF Next { get; private init; }
    public RectangleF Counter { get; private init; }
    public float FooterTop { get; private init; }

    public int PerPage => Columns * LinesPerColumn;

    public static LyricsPageLayout For(PixelSize size)
    {
        float w = size.Width, h = size.Height;
        var s = BrowseLayout.ScaleFor(size);
        var pad = 24 * s;
        var close = new RectangleF(w - 20 * s - 40 * s, 14 * s, 40 * s, 40 * s);
        var cover = new RectangleF(20 * s, 18 * s, 64 * s, 64 * s);
        var head = RectangleF.FromLTRB(cover.Right + 16 * s, cover.Y, close.Left - 12 * s, cover.Bottom);
        var btn = 52 * s;
        var footerY = h - 12 * s - btn;
        var prev = new RectangleF(w / 2 - 150 * s - btn, footerY, btn, btn);
        var next = new RectangleF(w / 2 + 150 * s, footerY, btn, btn);
        var counter = RectangleF.FromLTRB(prev.Right, footerY, next.Left, footerY + btn);
        var body = RectangleF.FromLTRB(pad, cover.Bottom + 18 * s, w - pad, footerY - 12 * s);
        var lineH = 36 * s;
        var columns = w >= 700 * s ? 2 : 1;
        return new LyricsPageLayout
        {
            S = s, Close = close, Cover = cover, Head = head, Body = body, Columns = columns, LineH = lineH,
            LinesPerColumn = Math.Max(1, (int)(body.Height / lineH)), Prev = prev, Next = next, Counter = counter,
            FooterTop = footerY - 8 * s,
        };
    }

    public float ColumnWidth => (Body.Width - (Columns - 1) * 30 * S) / Columns;

    public float FontPx => 23 * S;

    private static readonly Lock MeasureGate = new();
    private static readonly Graphics Measure = MeasureGraphics();

    // Mede com o mesmo modo de texto do desenho, senão a quebra das linhas da letra não bate com o que aparece.
    private static Graphics MeasureGraphics()
    {
        var g = Graphics.FromImage(new Bitmap(1, 1));
        g.TextRenderingHint = Renderer.TextHint;
        return g;
    }
    private static (string Key, IReadOnlyList<string> Lines) _wrapped = ("", []);

    /// <summary>Linhas da letra como aparecem: linha longa quebra em duas (em vez de cortar com "…").</summary>
    public IReadOnlyList<string> Lines(LyricsResult lyrics, WidgetTheme theme)
    {
        var raw = lyrics.Lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0).ToList();
        var key = $"{lyrics.Key}|{raw.Count}|{ColumnWidth}|{FontPx}";
        lock (MeasureGate)
        {
            if (_wrapped.Key == key)
                return _wrapped.Lines;
            using var font = Renderer.LyricsFont(theme, FontPx);
            var max = ColumnWidth - 14 * S;
            var output = new List<string>();
            foreach (var line in raw)
            {
                var current = "";
                foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trial = current.Length == 0 ? word : current + " " + word;
                    if (current.Length > 0 && Measure.MeasureString(trial, font).Width > max)
                    {
                        output.Add(current);
                        current = "   " + word; // continuação: um pouco para dentro
                    }
                    else
                    {
                        current = trial;
                    }
                }
                if (current.Length > 0)
                    output.Add(current);
            }
            _wrapped = (key, output);
            return output;
        }
    }

    public int Pages(int lines) => Math.Max(1, (lines + PerPage - 1) / PerPage);

    /// <summary>-1 = fechar, 1 = página anterior, 2 = próxima, 0 = nada. A faixa de baixo vai até a borda.</summary>
    public int HitTest(int x, int y, float width)
    {
        var close = Close;
        close.Inflate(10 * S, 10 * S);
        if (close.Contains(x, y))
            return -1;
        if (y >= FooterTop)
            return x < width / 2 ? 1 : 2;
        return 0;
    }
}

public static partial class Renderer
{
    internal static Font LyricsFont(WidgetTheme theme, float px) => Font(theme, px, bold: true);

    public static WidgetFrame RenderLyricsPage(PixelSize size, WidgetTheme theme, LyricsPageState st, LyricsResult lyrics, int pressed, string? toast)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var l = LyricsPageLayout.For(size);
        var s = l.S;
        g.Clear(Background);
        var art = ImageCache.Shared.Get(st.ImageUrl);
        var tint = TintFor(st.ImageUrl) ?? (art is not null ? TintOf(art) : Color.FromArgb(83, 83, 83));
        using (var grad = new LinearGradientBrush(new RectangleF(0, 0, w, size.Height), Mix(tint, Color.Black, 0.35f), Mix(tint, Color.Black, 0.8f), LinearGradientMode.Vertical))
            g.FillRectangle(grad, 0, 0, w, size.Height);

        DrawArt(g, art, Rectangle.Round(l.Cover), (int)(5 * s));
        using (var title = Font(theme, 24 * s, bold: true))
        using (var sub = Font(theme, BodyPx * s))
        {
            var hy = l.Head.Y + (l.Head.Height - title.Height - sub.Height) / 2;
            DrawText(g, st.Track.Title, title, Text, new RectangleF(l.Head.X - 2 * s, hy, l.Head.Width, title.Height + 4));
            DrawText(g, "Letra · " + st.Track.Artist, sub, Color.FromArgb(225, 225, 225), new RectangleF(l.Head.X, hy + title.Height, l.Head.Width, sub.Height + 2));
        }
        using (var circle = new SolidBrush(Color.FromArgb(pressed == -1 ? 200 : 110, 0, 0, 0)))
            g.FillEllipse(circle, l.Close);
        DrawGlyph(g, Glyph.Close, Inset(l.Close, 0.32f), Text);

        var lines = l.Lines(lyrics, theme);
        var pages = l.Pages(lines.Count);
        var page = Math.Clamp(st.Page, 0, pages - 1);
        using var font = LyricsFont(theme, l.FontPx);
        if (lines.Count == 0)
        {
            var text = lyrics.Loading ? "Procurando a letra…" : lyrics.Instrumental ? "Instrumental: esta música não tem letra" : "Não achei a letra desta música";
            DrawText(g, text, font, Color.FromArgb(230, 230, 230), l.Body, center: true, vcenter: true);
        }
        else
        {
            var colW = l.ColumnWidth;
            for (var i = 0; i < l.PerPage; i++)
            {
                var index = page * l.PerPage + i;
                if (index >= lines.Count)
                    break;
                var col = i / l.LinesPerColumn;
                var row = i % l.LinesPerColumn;
                DrawText(g, lines[index], font, Text, new RectangleF(l.Body.X + col * (colW + 30 * s), l.Body.Y + row * l.LineH, colW, l.LineH), vcenter: true);
            }
        }

        if (pages > 1)
        {
            foreach (var (rect, glyph, key, enabled) in new[] { (l.Prev, Glyph.ChevronLeft, 1, page > 0), (l.Next, Glyph.ChevronRight, 2, page < pages - 1) })
            {
                using (var b = new SolidBrush(Color.FromArgb(pressed == key && enabled ? 120 : enabled ? 60 : 22, 255, 255, 255)))
                    g.FillEllipse(b, rect);
                DrawGlyph(g, glyph, Inset(rect, 0.3f), enabled ? Text : Color.FromArgb(110, 255, 255, 255));
            }
            using var counter = Font(theme, 17 * s, bold: true);
            DrawText(g, $"{page + 1} de {pages}", counter, Text, l.Counter, center: true, vcenter: true);
        }
        DrawToast(g, theme, toast, new RectangleF(0, size.Height * 0.68f, w, size.Height * 0.14f), s * 1.6f);
        return ToFrame(bmp);
    }
}

public abstract partial class SpotifyInstanceBase
{
    // ------------------------------------------------------------------ Menu de uma música (listas)

    private Func<string, Task<string?>>? _sheetRun; // menu de um item da lista: quem faz a ação
    private int _sheetGeneration;

    /// <summary>Alguma camada (menu, "Salvar em", letra) está por cima da tela do widget.</summary>
    protected bool LayerOpen => _sheet is not null || _save is not null || _lyricsPage is not null || _browse is not null;

    /// <summary>Abre o menu de um item por cima da tela (que já está em tela cheia); fechar volta para ela.</summary>
    protected void ShowItemSheet(ActionSheetState state, Func<string, Task<string?>> run)
    {
        _sheet = state;
        _sheetRun = run;
        _sheetPressed = -2;
        _sheetDownIndex = -2;
        _swallowTap = true; // o toque longo que abriu
        _sheetTouchedAt = Context.Host.Time.GetUtcNow();
        Context.RequestRender();
        _ = AutoCloseAsync(++_sheetGeneration);
    }

    private void ClearLayers()
    {
        _sheet = null;
        _sheetRun = null;
        lock (_saveGate)
            _save = null;
        _saveClosed = null;
        _saveManyDone = null;
        _lyricsPage = null;
        _browse = null;
        _browseBack.Clear();
        _browseExitOnClose = false;
    }

    private static string? WebLink(string uri)
    {
        var parts = uri.Split(':');
        return parts.Length == 3 && parts[0] == "spotify" ? $"https://open.spotify.com/{parts[1]}/{parts[2]}" : null;
    }

    protected static async Task<string?> CopyLinkAsync(string uri) =>
        WebLink(uri) is not { } link ? "Não deu para montar o link"
        : await Task.Run(() => WinClipboard.SetText(link)).ConfigureAwait(false) ? "Link copiado! É só colar"
        : "Não deu para copiar, tente de novo";

    /// <summary>Segurou uma música numa lista: mostra o que dá para fazer com ela.</summary>
    protected async Task OpenTrackMenuAsync(ListItem item, TrackMenuOptions options)
    {
        if (!item.Id.StartsWith("spotify:track:", StringComparison.Ordinal))
            return; // podcast ou música local: o Spotify não deixa curtir nem salvar por aqui
        if (!await RequireAccountAsync().ConfigureAwait(false))
            return;

        // Curtida e "a playlist é sua?" antes de mostrar, para os botões não mudarem de lugar debaixo do dedo.
        var likedTask = options.InLiked ? Task.FromResult<bool?>(true) : Account.LikedAsync(item.Id);
        var editTask = options.Editable is { } known ? Task.FromResult(known)
            : options.PlaylistUri is { } pl ? Account.CanEditPlaylistAsync(pl) : Task.FromResult(false);
        await Task.WhenAny(Task.WhenAll(likedTask, editTask), Task.Delay(1500)).ConfigureAwait(false);
        bool? liked = likedTask.IsCompletedSuccessfully ? likedTask.Result : null;
        var editable = editTask.IsCompletedSuccessfully && editTask.Result;

        var meta = item.Meta;
        var artists = meta?.Artists is { Count: > 0 } names ? string.Join(", ", names) : item.Subtitle;
        var artistUri = meta?.ArtistUris?.FirstOrDefault(u => u.Length > 0);
        var actions = new List<SheetAction>
        {
            new("queue", "Tocar em seguida", Glyph.QueueAdd, false, "Entra na fila depois da atual"),
            liked switch
            {
                true => new SheetAction("unlike", "Curtida", Glyph.HeartFilled, true, "Toque para tirar das Curtidas"),
                false => new SheetAction("like", "Curtir", Glyph.Heart, false, "Salvar nas Músicas Curtidas"),
                _ => new SheetAction("like?", "Curtir", Glyph.Heart, false, "Ou tirar, se já estiver curtida"),
            },
            new("save", "Salvar em", Glyph.Plus, false, "Outra playlist"),
        };
        if (editable)
            actions.Add(new SheetAction("remove", "Tirar desta playlist", Glyph.Remove, false, options.PlaylistName));
        if (editable && options.Move is not null)
            actions.Add(new SheetAction("move", "Mover na playlist", Glyph.Move, false, "Pro topo, subir, descer..."));
        actions.Add(new SheetAction("lyrics", "Ver a letra", Glyph.Lyrics));
        if (options.Open is not null && artistUri is not null)
            actions.Add(new SheetAction("artist", "Ir para o artista", Glyph.Artist, false, meta!.Artists.FirstOrDefault()));
        if (options.Open is not null && meta?.AlbumUri is { Length: > 0 } && !string.IsNullOrEmpty(meta.Album))
            actions.Add(new SheetAction("album", "Ir para o álbum", Glyph.Album, false, meta.Album));
        actions.Add(new SheetAction("copy", "Copiar o link", Glyph.Link, false, "Para mandar no WhatsApp"));
        if (options.Select is not null)
            actions.Add(new SheetAction("select", "Selecionar várias", Glyph.Select, false, "Salvar, curtir ou tirar várias"));
        var subtitle = string.Join(" · ", new[] { artists, meta?.Album ?? "" }.Where(x => x.Length > 0));
        ShowItemSheet(new ActionSheetState(item.Title, subtitle, item.ImageUrl, null, actions), key => RunTrackActionAsync(key, item, options, artists));
    }

    private async Task<string?> RunTrackActionAsync(string key, ListItem item, TrackMenuOptions options, string artists)
    {
        var meta = item.Meta;
        switch (key)
        {
            case "queue":
                return await Account.AddToQueueAsync(item.Id).ConfigureAwait(false);
            case "like" or "unlike" or "like?":
                var like = key == "like" || (key == "like?" && await Account.LikedAsync(item.Id).ConfigureAwait(false) != true);
                var result = await Account.SetLikedAsync(item.Id, like).ConfigureAwait(false);
                if (!like && options.InLiked && result == "Removida das Curtidas")
                    options.Removed?.Invoke(item.Id);
                return result;
            case "save":
                var duration = TimeSpan.FromMilliseconds(meta?.DurationMs ?? 0);
                await OpenSavePanelAsync(new TrackInfo(item.Id, item.Title, artists, meta?.Album ?? "", duration, item.ImageUrl, null, null), null)
                    .ConfigureAwait(false);
                return null;
            case "remove" when options.PlaylistUri is { } playlist:
                var removed = await Account.RemoveFromPlaylistAsync(playlist, options.PlaylistName ?? "playlist", item.Id).ConfigureAwait(false);
                if (removed?.StartsWith("Tirada", StringComparison.Ordinal) == true)
                    options.Removed?.Invoke(item.Id);
                return removed;
            case "lyrics":
                var np = new NowPlaying(true, true, item.Title, artists, false, TimeSpan.Zero, TimeSpan.FromMilliseconds(meta?.DurationMs ?? 0),
                    DateTimeOffset.MinValue, null, meta?.Album ?? "");
                _lyricsPage = new LyricsPageState(np, item.ImageUrl, 0);
                Context.RequestRender();
                return null;
            case "artist" when options.Open is { } open && meta?.ArtistUris?.FirstOrDefault(u => u.Length > 0) is { } artist:
                await open(artist, meta.Artists.FirstOrDefault() ?? "Artista", null).ConfigureAwait(false);
                return null;
            case "album" when options.Open is { } open && meta?.AlbumUri is { } album:
                await open(album, meta.Album, item.ImageUrl).ConfigureAwait(false);
                return null;
            case "copy":
                return await CopyLinkAsync(item.Id).ConfigureAwait(false);
            case "move":
                options.Move?.Invoke(item);
                return null;
            case "select":
                options.Select?.Invoke(item);
                return null;
        }
        return null;
    }

    // ------------------------------------------------------------------ Letra de uma música da lista

    private LyricsPageState? _lyricsPage;
    private int _lyricsPressed;
    private int _lyricsDownX, _lyricsDownY;

    private WidgetFrame RenderLyricsLayer(LyricsPageState page) =>
        Renderer.RenderLyricsPage(Context.PixelSize, Context.Theme, page, Lyrics.Shared.For(page.Track), _lyricsPressed, Toast);

    private void OnLyricsTouch(TouchEvent touch)
    {
        var page = _lyricsPage!;
        var layout = LyricsPageLayout.For(Context.PixelSize);
        var pages = layout.Pages(layout.Lines(Lyrics.Shared.For(page.Track), Context.Theme).Count);
        var hit = layout.HitTest(touch.X, touch.Y, Context.PixelSize.Width);
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                (_lyricsDownX, _lyricsDownY, _lyricsPressed) = (touch.X, touch.Y, hit);
                break;
            case TouchKind.PressEnded:
                _lyricsPressed = 0;
                break;
            case TouchKind.SwipeLeft or TouchKind.SwipeUp:
                _lyricsPage = page with { Page = Math.Min(page.Page + 1, pages - 1) };
                break;
            case TouchKind.SwipeRight or TouchKind.SwipeDown:
                _lyricsPage = page with { Page = Math.Max(page.Page - 1, 0) };
                break;
            case TouchKind.Tap when _swallowTap:
                _swallowTap = false;
                break;
            case TouchKind.Tap when hit == -1:
                _lyricsPage = null;
                break;
            case TouchKind.Tap when hit == 1:
                _lyricsPage = page with { Page = Math.Max(page.Page - 1, 0) };
                break;
            case TouchKind.Tap when hit == 2:
                _lyricsPage = page with { Page = Math.Min(page.Page + 1, pages - 1) };
                break;
        }
        Context.RequestRender();
    }

    // ------------------------------------------------------------------ Salvar em (player e listas)

    private SaveState? _save;
    private readonly object _saveGate = new();
    private SaveHit _saveHit;
    private int _saveArg = -1;
    private int _saveDownX, _saveDownY;
    private float _saveMoved;
    private (SaveHit Hit, int Arg) _saveDownHit;
    private DateTimeOffset _saveSwipedAt;
    private Func<Task>? _saveClosed;

    protected bool SaveOpen => _save is not null;

    private void UpdateSave(Guid id, Func<SaveState, SaveState> change)
    {
        lock (_saveGate)
            if (_save is { } save && save.Id == id)
                _save = change(save);
        Context.RequestRender();
    }

    /// <summary>
    /// Abre o "Salvar em" da música por cima da tela (que já está em tela cheia). <paramref name="onClosed"/> roda ao fechar
    /// (o player volta para o tamanho pequeno se abriu a tela cheia só para isso).
    /// </summary>
    protected async Task OpenSavePanelAsync(TrackInfo track, Func<Task>? onClosed)
    {
        var id = Guid.NewGuid();
        _saveClosed = onClosed;
        lock (_saveGate)
            _save = new SaveState(id, track.Uri, track.Title, track.Artists, track.ImageUrl, null,
                new Dictionary<string, bool>(), new Dictionary<string, bool>());
        Context.RequestRender();
        IReadOnlyList<SaveTarget> targets;
        try
        {
            targets = await Account.GetSaveTargetsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateSave(id, s => s with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar suas playlists" });
            return;
        }
        // As Curtidas o plugin já sabe (da música tocando): entram marcadas na hora.
        UpdateSave(id, s => track.Liked is { } liked
            ? (s with { Targets = targets }).WithHas(SpotifyAccount.LikedUri, liked)
            : s with { Targets = targets });
        // Confere cada lugar (3 por vez); o círculo aparece quando chega a resposta.
        await Parallel.ForEachAsync(targets.Where(t => !(t.Liked && track.Liked is not null)), new ParallelOptions { MaxDegreeOfParallelism = 3 },
            async (t, _) =>
            {
                try
                {
                    var has = await Account.ContainsAsync(t, track.Uri).ConfigureAwait(false);
                    UpdateSave(id, s => s.WithHas(t.Id, has));
                }
                catch (Exception)
                {
                    // Sem resposta: fica "conferindo"; ao salvar, o plugin confere de novo antes de adicionar.
                }
            }).ConfigureAwait(false);
    }

    /// <summary>"Salvar em" de várias músicas (modo de seleção): marca os lugares e todas entram (sem repetir).</summary>
    protected async Task OpenSaveManyAsync(IReadOnlyList<string> uris, string subtitle, string? imageUrl, Func<Task>? onSaved)
    {
        var id = Guid.NewGuid();
        _saveClosed = null;
        _saveManyDone = onSaved;
        var title = uris.Count == 1 ? "1 música" : $"{uris.Count} músicas";
        lock (_saveGate)
            _save = new SaveState(id, uris[0], title, subtitle, imageUrl, null, new Dictionary<string, bool>(), new Dictionary<string, bool>(), Uris: uris);
        Context.RequestRender();
        try
        {
            var targets = await Account.GetSaveTargetsAsync().ConfigureAwait(false);
            // Várias de uma vez: não confere lugar por lugar (seriam muitas perguntas); marcar = salvar lá.
            UpdateSave(id, s => targets.Aggregate(s with { Targets = targets }, (acc, t) => acc.WithHas(t.Id, false)));
        }
        catch (Exception ex)
        {
            UpdateSave(id, s => s with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar suas playlists" });
        }
    }

    private Func<Task>? _saveManyDone;

    private async Task CloseSavePanelAsync(string? toast)
    {
        lock (_saveGate)
            _save = null;
        (_saveHit, _saveArg) = (SaveHit.None, -1);
        var closed = _saveClosed;
        _saveClosed = null;
        if (closed is not null)
            await closed().ConfigureAwait(false);
        ShowToast(toast);
        Context.RequestRender();
    }

    private async Task OnSaveTouchAsync(TouchEvent touch)
    {
        var st = _save!;
        var targets = st.Targets ?? [];
        var layout = SaveLayout.For(Context.PixelSize, targets.Count, st.Page);
        var (hit, arg) = layout.HitTest(touch.X, touch.Y);
        var now = Context.Host.Time.GetUtcNow();
        if (touch.Kind != TouchKind.PressStarted)
            _saveMoved = Math.Max(_saveMoved, MathF.Sqrt(MathF.Pow(touch.X - _saveDownX, 2) + MathF.Pow(touch.Y - _saveDownY, 2)));
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _swallowTap = false;
                (_saveDownX, _saveDownY, _saveMoved, _saveDownHit) = (touch.X, touch.Y, 0, (hit, arg));
                (_saveHit, _saveArg) = (hit, arg);
                Context.RequestRender();
                return;
            case TouchKind.PressProgress:
                if (_saveHit != SaveHit.None && BrowseGesture.IsDrag(_saveMoved, layout.S))
                {
                    (_saveHit, _saveArg) = (SaveHit.None, -1);
                    Context.RequestRender();
                }
                return;
            case TouchKind.PressEnded:
                (_saveHit, _saveArg) = (SaveHit.None, -1);
                Context.RequestRender();
                return;
            case TouchKind.SwipeLeft or TouchKind.SwipeUp:
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Min(s.Page + 1, layout.Pages - 1) });
                return;
            case TouchKind.SwipeRight or TouchKind.SwipeDown:
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Max(s.Page - 1, 0) });
                return;
            case TouchKind.Tap when _swallowTap:
                _swallowTap = false;
                return;
            case TouchKind.Tap:
                break;
            default:
                return;
        }
        // Arrastar não marca playlist sem querer (mesma regra da tela da playlist).
        var gesture = BrowseGesture.Classify(touch.X - _saveDownX, touch.Y - _saveDownY, _saveMoved, layout.S, now - _saveSwipedAt);
        if (gesture != BrowseGestureKind.Tap)
        {
            if (gesture is BrowseGestureKind.Next or BrowseGestureKind.Prev)
            {
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Clamp(s.Page + (gesture == BrowseGestureKind.Next ? 1 : -1), 0, layout.Pages - 1) });
            }
            return;
        }
        if (st.Saving)
            return;
        switch (hit)
        {
            case SaveHit.Close or SaveHit.Cancel:
                await CloseSavePanelAsync(null).ConfigureAwait(false);
                break;
            case SaveHit.Prev:
                UpdateSave(st.Id, s => s with { Page = Math.Max(s.Page - 1, 0) });
                break;
            case SaveHit.Next:
                UpdateSave(st.Id, s => s with { Page = Math.Min(s.Page + 1, layout.Pages - 1) });
                break;
            case SaveHit.PageNum:
                UpdateSave(st.Id, s => s with { Page = arg });
                break;
            case SaveHit.Row when _saveDownHit == (hit, arg):
                var index = Math.Clamp(st.Page, 0, layout.Pages - 1) * layout.Rows.Count + arg;
                if (index < targets.Count)
                    UpdateSave(st.Id, s => s.Toggle(targets[index].Id));
                break;
            case SaveHit.Done:
                var changes = st.Changes();
                if (changes.Count == 0)
                {
                    await CloseSavePanelAsync(null).ConfigureAwait(false);
                    break;
                }
                UpdateSave(st.Id, s => s with { Saving = true });
                if (st.Many)
                {
                    var many = await Account.SaveManyAsync(st.Uris!, changes.Where(c => c.Add).Select(c => c.Target).ToList()).ConfigureAwait(false);
                    var done = _saveManyDone;
                    _saveManyDone = null;
                    await CloseSavePanelAsync(many).ConfigureAwait(false);
                    if (done is not null)
                        await done().ConfigureAwait(false);
                    break;
                }
                var result = await Account.ApplySaveAsync(st.Uri, changes).ConfigureAwait(false);
                await CloseSavePanelAsync(result).ConfigureAwait(false);
                break;
        }
    }

    private void LogLayerError(Exception ex) => Session.Logger?.LogDebug(ex, "Ação da lista falhou.");
}
