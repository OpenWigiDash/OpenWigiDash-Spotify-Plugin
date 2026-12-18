using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using OpenWigi.Sdk;

namespace SpotifyWidget;

// Tela da playlist/álbum/artista do atalho, no jeito do Spotify: cabeçalho com a capa e a cor dela, botão verde, aleatório,
// lista numerada com álbum e duração; mais ordenar, filtrar, modos de exibição (lista, compacta, capas) e páginas.

public enum BrowseSort { Custom, Title, Artist, Album, Added, Duration, Date }

public enum BrowseMode { List, Compact, Grid }

public enum BrowseMenu { None, Sort, Filter, View }

public enum BrowseHit
{
    None, Back, Close, Play, Shuffle, Locate, Sort, Filter, View, Row, Prev, Next, PageNum, MenuItem, MenuOutside,
    SelAll, SelSave, SelLike, SelQueue, SelRemove, // barra do modo de seleção
}

public sealed record BrowseOption(string Key, string Label, string? Detail = null, bool Selected = false);

/// <summary>O que está aberto na tela. <see cref="Page"/> nulo = carregando.</summary>
public sealed record BrowseState(string Uri, string Title, string? ImageUrl, ContextPage? Page, string? Error,
    BrowseSort Sort = BrowseSort.Custom, bool Descending = false, string? Filter = null, BrowseMode Mode = BrowseMode.List,
    int PageIndex = 0, BrowseMenu Menu = BrowseMenu.None, IReadOnlySet<string>? Selected = null, bool Editable = false)
{
    /// <summary>Modo de seleção: tocar numa linha marca ou desmarca, e a barra no lugar dos botões age em todas.</summary>
    public bool Selecting => Selected is not null;

    public bool Artist => Page?.Artist ?? Uri.Contains(":artist:", StringComparison.Ordinal);
    public bool IsQueue => Uri == SpotifyInstanceBase.QueueUri;
    public bool IsDevices => Uri == SpotifyInstanceBase.DevicesUri;

    /// <summary>Fila ou aparelhos: a ordem é a do player, sem ordenar nem filtrar.</summary>
    public bool Plain => IsQueue || IsDevices;
    public bool Album => Uri.Contains(":album:", StringComparison.Ordinal);
    public bool Liked => SpotifyAccount.IsLiked(Uri);
}

/// <summary>Tudo o que um quadro da tela precisa.</summary>
public sealed record BrowseFrame(BrowseState State, string? CurrentUri, bool ContextPlaying, bool Paused, bool Shuffle,
    BrowseHit Pressed, int PressedArg, string? Toast);

public static class BrowseLogic
{
    /// <summary>A linha é uma música (segurar abre o menu dela).</summary>
    public static bool IsTrack(BrowseState st, ListItem item) => item.Kind == "track" || (st.IsQueue && item.Kind is "history" or "current" or "queue");

    /// <summary>Dá para marcar no modo de seleção (músicas do Spotify; podcast e arquivo local não).</summary>
    public static bool IsSelectable(BrowseState st, ListItem item) =>
        IsTrack(st, item) && (!st.IsQueue || item.Id.StartsWith("spotify:track:", StringComparison.Ordinal));

    /// <summary>Tela da fila: a música tocando no cabeçalho; na lista, as que tocaram, a atual e as próximas.</summary>
    public static ContextPage QueuePage(IReadOnlyList<ListItem> items, TrackInfo? track)
    {
        ListItem? current = null;
        foreach (var i in items)
            if (i.Kind == "current")
                current = i;
        var next = items.Where(i => i.Kind == "queue").ToList();
        var played = items.Count(i => i.Kind == "history");
        var ms = next.Sum(i => i.Meta?.DurationMs ?? 0);
        var t = TimeSpan.FromMilliseconds(ms);
        var time = ms <= 0 ? "" : t.TotalHours >= 1 ? $", cerca de {(int)t.TotalHours} h {t.Minutes} min" : $", {Math.Max(1, t.Minutes)} min";
        var parts = new List<string> { (next.Count == 1 ? "1 próxima" : $"{next.Count} próximas") + time };
        if (played > 0)
            parts.Add(played == 1 ? "1 já tocou" : $"{played} já tocaram");
        var cover = current is not null && track?.Uri == current.Id ? track.ImageUrl ?? current.ImageUrl : current?.ImageUrl;
        var artists = current?.Meta is { Artists.Count: > 0 } m ? string.Join(", ", m.Artists) : null;
        return current is null
            ? new ContextPage("Fila", "Nada tocando agora", null, string.Join(" · ", parts), null, items.Count, items, Plain: true)
            : new ContextPage("Fila · tocando agora", current.Title, artists, string.Join(" · ", parts), cover, items.Count, items, Plain: true);
    }

    /// <summary>Tela dos aparelhos: onde está tocando no cabeçalho e os aparelhos com o Spotify aberto.</summary>
    public static ContextPage DevicesPage(IReadOnlyList<ListItem> items)
    {
        ListItem? active = null;
        foreach (var i in items)
            if (i.Active)
                active ??= i;
        var count = items.Count == 1 ? "1 aparelho com o Spotify aberto" : $"{items.Count} aparelhos com o Spotify aberto";
        return active is null
            ? new ContextPage("Tocar em", "Escolha o aparelho", null, count, null, items.Count, items, Plain: true)
            : new ContextPage("Tocando em", active.Title, null, count, null, items.Count, items, Plain: true);
    }

    /// <summary>
    /// Nova ordem depois de mover a música da posição <paramref name="from"/> para antes de <paramref name="before"/>
    /// (posições reais da playlist, como o Spotify conta).
    /// </summary>
    public static List<ListItem> ApplyMove(IEnumerable<ListItem> items, int from, int before)
    {
        int Shift(int x)
        {
            if (x == from)
                return before > from ? before - 1 : before;
            if (before < from && x >= before && x < from)
                return x + 1;
            if (before > from && x > from && x < before)
                return x - 1;
            return x;
        }
        return items
            .Select(i => i.Meta is { } m ? i with { Meta = m with { Position = Shift(m.Position) } } : i)
            .OrderBy(i => i.Meta?.Position ?? 0)
            .ToList();
    }

    private static readonly StringComparer Text = StringComparer.Create(new CultureInfo("pt-BR"), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

    private static readonly object Gate = new();
    private static (ContextPage? Page, BrowseSort Sort, bool Desc, string? Filter, IReadOnlyList<ListItem> Items) _last;

    /// <summary>Itens na ordem e com o filtro escolhidos (guarda o último cálculo: o quadro redesenha várias vezes).</summary>
    public static IReadOnlyList<ListItem> Visible(BrowseState st)
    {
        if (st.Page is not { } page)
            return [];
        lock (Gate)
            if (ReferenceEquals(_last.Page, page) && _last.Sort == st.Sort && _last.Desc == st.Descending && _last.Filter == st.Filter)
                return _last.Items;
        IEnumerable<ListItem> items = page.Items;
        if (st.Filter is { } filter)
            items = filter.StartsWith("a:", StringComparison.Ordinal)
                ? items.Where(i => i.Meta?.Artists.Contains(filter[2..]) == true)
                : items.Where(i => i.Meta?.Group == filter);
        IEnumerable<ListItem> sorted = st.Sort switch
        {
            BrowseSort.Title => items.OrderBy(i => i.Title, Text),
            BrowseSort.Artist => items.OrderBy(i => i.Meta?.Artists.FirstOrDefault() ?? "", Text).ThenBy(i => i.Meta?.Album ?? "", Text),
            BrowseSort.Album => items.OrderBy(i => i.Meta?.Album ?? "", Text).ThenBy(i => i.Meta?.Position ?? 0),
            BrowseSort.Added => items.OrderBy(i => i.Meta?.AddedAt ?? DateTimeOffset.MinValue),
            BrowseSort.Duration => items.OrderBy(i => i.Meta?.DurationMs ?? 0),
            BrowseSort.Date => items.OrderBy(i => i.Meta?.Date ?? "", StringComparer.Ordinal),
            _ => items,
        };
        var list = sorted.ToList();
        if (st.Descending)
            list.Reverse();
        lock (Gate)
            _last = (page, st.Sort, st.Descending, st.Filter, list);
        return list;
    }

    public static string SortLabel(BrowseState st, BrowseSort sort) => sort switch
    {
        BrowseSort.Custom when st.Artist => "Padrão",
        BrowseSort.Custom when st.Liked => "Adicionadas recentemente",
        BrowseSort.Custom when st.Album => "Ordem do álbum",
        BrowseSort.Custom => "Ordem personalizada",
        BrowseSort.Title => st.Artist ? "Nome" : "Título",
        BrowseSort.Artist => "Artista",
        BrowseSort.Album => "Álbum",
        BrowseSort.Added => "Data de adição",
        BrowseSort.Duration => "Duração",
        BrowseSort.Date => "Data de lançamento",
        _ => "",
    };

    public static IReadOnlyList<BrowseSort> Sorts(BrowseState st)
    {
        if (st.Artist)
            return [BrowseSort.Custom, BrowseSort.Date, BrowseSort.Title];
        var list = new List<BrowseSort> { BrowseSort.Custom, BrowseSort.Title, BrowseSort.Artist };
        if (!st.Album)
            list.Add(BrowseSort.Album);
        if (!st.Liked && !st.Album && st.Page?.Items.Any(i => i.Meta?.AddedAt is not null) == true)
            list.Add(BrowseSort.Added);
        list.Add(BrowseSort.Duration);
        return list;
    }

    /// <summary>Primeira vez numa ordem: do jeito que se espera (A→Z, mais novas primeiro); de novo inverte.</summary>
    public static bool DefaultDescending(BrowseSort sort) => sort is BrowseSort.Added or BrowseSort.Date;

    public static IReadOnlyList<BrowseOption> SortOptions(BrowseState st) =>
        Sorts(st).Select(s => new BrowseOption(s.ToString(), SortLabel(st, s),
            s == st.Sort && s != BrowseSort.Custom ? (st.Descending ? "↓" : "↑") : null, s == st.Sort)).ToList();

    /// <summary>Filtros: na playlist, os artistas que mais aparecem; no artista, playlists, álbuns e singles.</summary>
    public static IReadOnlyList<BrowseOption> FilterOptions(BrowseState st)
    {
        var items = st.Page?.Items ?? [];
        var list = new List<BrowseOption>();
        if (st.Artist)
        {
            list.Add(new BrowseOption("", "Tudo", items.Count.ToString(CultureInfo.InvariantCulture), st.Filter is null));
            foreach (var (key, label) in new[] { ("playlist", "Playlists"), ("album", "Álbuns"), ("single", "Singles e EPs"), ("compilation", "Coletâneas") })
            {
                var n = items.Count(i => i.Meta?.Group == key);
                if (n > 0)
                    list.Add(new BrowseOption(key, label, n.ToString(CultureInfo.InvariantCulture), st.Filter == key));
            }
            return list;
        }
        list.Add(new BrowseOption("", "Todas as músicas", items.Count.ToString(CultureInfo.InvariantCulture), st.Filter is null));
        var top = items.SelectMany(i => i.Meta?.Artists ?? []).Where(a => a.Length > 0)
            .GroupBy(a => a).Select(g => (Name: g.Key, Count: g.Count())).Where(a => a.Count >= 2)
            .OrderByDescending(a => a.Count).ThenBy(a => a.Name, Text).Take(st.Filter is null ? 8 : 7).ToList();
        if (st.Filter is { } f && f.StartsWith("a:", StringComparison.Ordinal) && top.All(a => a.Name != f[2..]))
            top.Insert(0, (f[2..], items.Count(i => i.Meta?.Artists.Contains(f[2..]) == true)));
        foreach (var (name, count) in top)
            list.Add(new BrowseOption("a:" + name, name, count.ToString(CultureInfo.InvariantCulture), st.Filter == "a:" + name));
        return list;
    }

    public static IReadOnlyList<BrowseOption> ViewOptions(BrowseState st) =>
    [
        new("List", "Lista", null, st.Mode == BrowseMode.List),
        new("Compact", "Compacta", null, st.Mode == BrowseMode.Compact),
        new("Grid", "Capas", null, st.Mode == BrowseMode.Grid),
    ];

    public static IReadOnlyList<BrowseOption> MenuOptions(BrowseState st) => st.Menu switch
    {
        BrowseMenu.Sort => SortOptions(st),
        BrowseMenu.Filter => FilterOptions(st),
        BrowseMenu.View => ViewOptions(st),
        _ => [],
    };

    public static string FilterLabel(BrowseState st)
    {
        if (st.Filter is null)
            return st.Artist ? "Tudo" : "Todas";
        return st.Filter.StartsWith("a:", StringComparison.Ordinal)
            ? st.Filter[2..]
            : FilterOptions(st).FirstOrDefault(o => o.Key == st.Filter)?.Label ?? st.Filter;
    }

    /// <summary>"74 músicas, cerca de 4 h 30 min", como no cabeçalho do Spotify.</summary>
    public static string Summary(ContextPage page)
    {
        if (page.Artist || page.Plain)
            return page.Details ?? "";
        var count = page.Total == 1 ? "1 música" : $"{page.Total} músicas";
        var ms = page.Items.Sum(i => i.Meta?.DurationMs ?? 0);
        if (page.Items.Count < page.Total && page.Items.Count > 0)
            ms = ms * page.Total / page.Items.Count;
        var t = TimeSpan.FromMilliseconds(ms);
        var time = ms <= 0 ? "" : t.TotalHours >= 1 ? $"cerca de {(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min {t.Seconds} s";
        return string.Join(" · ", new[] { page.Details, count + (time.Length > 0 ? ", " + time : "") }.Where(x => !string.IsNullOrEmpty(x)));
    }
}

public enum BrowseGestureKind { Tap, Ignore, Next, Prev }

/// <summary>Separa "rolar" de "tocar numa música" pelo caminho do dedo.</summary>
public static class BrowseGesture
{
    /// <summary>Andou mais que isso (em pixels na escala 1): é arrastar, não tocar.</summary>
    public const float Slop = 14;

    /// <summary>Por quanto tempo, depois de trocar de página deslizando, um toque é ignorado.</summary>
    public static readonly TimeSpan AfterSwipe = TimeSpan.FromMilliseconds(600);

    public static bool IsDrag(float moved, float scale) => moved > Slop * scale;

    public static BrowseGestureKind Classify(float dx, float dy, float moved, float scale, TimeSpan sinceSwipe)
    {
        if (sinceSwipe >= TimeSpan.Zero && sinceSwipe < AfterSwipe)
            return BrowseGestureKind.Ignore;
        if (!IsDrag(Math.Max(moved, MathF.Sqrt(dx * dx + dy * dy)), scale))
            return BrowseGestureKind.Tap;
        // Arrastou: se foi um movimento claro, troca de página (dedo para cima/esquerda = próxima); senão só ignora.
        var (main, other) = Math.Abs(dy) >= Math.Abs(dx) ? (dy, dx) : (dx, dy);
        if (Math.Abs(main) < 30 * scale || Math.Abs(main) < Math.Abs(other) * 1.2f)
            return BrowseGestureKind.Ignore;
        return main < 0 ? BrowseGestureKind.Next : BrowseGestureKind.Prev;
    }
}

/// <summary>Onde fica cada parte da tela. O mesmo cálculo serve para desenhar e para achar o toque.</summary>
public sealed class BrowseLayout
{
    public float S { get; private init; }
    public float Pad { get; private init; }
    public bool Header { get; private init; }
    public RectangleF Back { get; private init; }
    public RectangleF Close { get; private init; }
    public RectangleF TopTitle { get; private init; }
    public RectangleF Cover { get; private init; }
    public RectangleF HeaderText { get; private init; }
    public RectangleF Play { get; private init; }
    public RectangleF Shuffle { get; private init; }
    public RectangleF Locate { get; private init; }
    public RectangleF Sort { get; private init; }
    public RectangleF Filter { get; private init; }
    public RectangleF View { get; private init; }
    public RectangleF Columns { get; private init; }
    public RectangleF Body { get; private init; }
    public IReadOnlyList<RectangleF> Cells { get; private init; } = [];
    public int FirstPage { get; private init; }
    public int PerPage { get; private init; }
    public int Pages { get; private init; }
    public RectangleF Range { get; private init; }
    public RectangleF Prev { get; private init; }
    public RectangleF Next { get; private init; }
    public IReadOnlyList<(RectangleF Rect, int Page)> PageButtons { get; private init; } = [];
    public RectangleF Menu { get; private init; }
    public float FooterTop { get; private init; }
    public IReadOnlyList<RectangleF> MenuRows { get; private init; } = [];
    public IReadOnlyList<(RectangleF Rect, BrowseHit Hit, string Label)> SelectBar { get; private init; } = [];
    public RectangleF SelectCount { get; private init; }

    public int Start(int page) => page <= 0 ? 0 : FirstPage + (page - 1) * PerPage;

    public static float ScaleFor(PixelSize size) => Math.Clamp(Math.Min(size.Height / 592f, size.Width / 1016f), 0.5f, 2f);

    public static BrowseLayout For(PixelSize size, BrowseState st, int count, bool locate)
    {
        float w = size.Width, h = size.Height;
        var s = ScaleFor(size);
        var pad = 20 * s;
        var header = st.PageIndex == 0;
        var back = new RectangleF(pad, 14 * s, 40 * s, 40 * s);
        var close = new RectangleF(w - pad - 40 * s, 14 * s, 40 * s, 40 * s);
        var cover = header ? new RectangleF(pad, 64 * s, 128 * s, 128 * s) : RectangleF.Empty;
        var headerText = header ? RectangleF.FromLTRB(cover.Right + 22 * s, cover.Y, w - pad, cover.Bottom) : RectangleF.Empty;

        float ActionY(bool withHeader) => withHeader ? 64 * s + 128 * s + 12 * s : 62 * s;
        var ay = ActionY(header);
        var play = new RectangleF(pad, ay, 52 * s, 52 * s);
        // Fila e aparelhos: sem ordenar nem filtrar (a ordem é a do player); aparelhos sem aleatório nem modo de exibição.
        var shuffle = st.IsDevices ? RectangleF.Empty : new RectangleF(play.Right + 14 * s, ay + 9 * s, 34 * s, 34 * s);
        var locateRect = locate && !shuffle.IsEmpty ? new RectangleF(shuffle.Right + 16 * s, ay + 10 * s, 176 * s, 32 * s) : RectangleF.Empty;
        var view = st.IsDevices ? RectangleF.Empty : new RectangleF(w - pad - 52 * s, ay + 10 * s, 52 * s, 32 * s);
        var filter = st.Plain ? RectangleF.Empty : new RectangleF(view.Left - 10 * s - 190 * s, ay + 10 * s, 190 * s, 32 * s);
        var sort = st.Plain ? RectangleF.Empty : new RectangleF(filter.Left - 10 * s - 250 * s, ay + 10 * s, 250 * s, 32 * s);

        var footerY = h - 14 * s - 48 * s;
        var columnsShown = st.Mode != BrowseMode.Grid && !st.Artist && !st.IsDevices;

        List<RectangleF> CellsFor(bool withHeader)
        {
            var top = ActionY(withHeader) + 60 * s + (columnsShown ? 32 * s : 0);
            var bottom = footerY - 6 * s;
            var width = w - pad * 2;
            var cells = new List<RectangleF>();
            if (st.Mode == BrowseMode.Grid)
            {
                var gap = 14 * s;
                var cols = Math.Max(2, (int)((width + gap) / (150 * s + gap)));
                var tw = (width - gap * (cols - 1)) / cols;
                var th = tw + 50 * s;
                var rows = Math.Max(1, (int)((bottom - top + gap) / (th + gap)));
                for (var r = 0; r < rows; r++)
                    for (var c = 0; c < cols; c++)
                        cells.Add(new RectangleF(pad + c * (tw + gap), top + r * (th + gap), tw, th));
                return cells;
            }
            var rh = (st.Mode == BrowseMode.Compact ? 36 : 54) * s;
            var n = Math.Max(1, (int)((bottom - top) / rh));
            for (var i = 0; i < n; i++)
                cells.Add(new RectangleF(pad, top + i * rh, width, rh));
            return cells;
        }

        var first = CellsFor(true);
        var rest = CellsFor(false);
        var pages = count <= first.Count ? 1 : 1 + (count - first.Count + rest.Count - 1) / rest.Count;
        var current = header ? first : rest;
        var columns = columnsShown ? new RectangleF(pad, ay + 60 * s, w - pad * 2, 28 * s) : RectangleF.Empty;
        var body = RectangleF.FromLTRB(pad, ay + 60 * s, w - pad, footerY - 6 * s);

        // Rodapé: "1–5 de 74" à esquerda e as páginas no meio (‹ 1 2 3 … ›).
        var btn = 48 * s;
        var gapB = 6 * s;
        var page = Math.Clamp(st.PageIndex, 0, pages - 1);
        var from = Math.Max(0, Math.Min(page - 3, pages - 7));
        var to = Math.Min(pages - 1, from + 6);
        var numbers = to - from + 1;
        var total = (numbers + 2) * btn + (numbers + 1) * gapB;
        var x = (w - total) / 2;
        var prev = new RectangleF(x, footerY, btn, btn);
        var buttons = new List<(RectangleF, int)>();
        for (var p = from; p <= to; p++)
            buttons.Add((new RectangleF(x + (p - from + 1) * (btn + gapB), footerY, btn, btn), p));
        var next = new RectangleF(x + (numbers + 1) * (btn + gapB), footerY, btn, btn);
        var range = RectangleF.FromLTRB(pad, footerY, Math.Max(pad, prev.Left - 10 * s), footerY + btn);

        // Menu aberto: painel embaixo do botão que abriu.
        var menu = RectangleF.Empty;
        var menuRows = new List<RectangleF>();
        var options = BrowseLogic.MenuOptions(st).Count;
        if (st.Menu != BrowseMenu.None && options > 0)
        {
            var anchor = st.Menu switch { BrowseMenu.Sort => sort, BrowseMenu.Filter => filter, _ => view };
            var rh = 40 * s;
            var mw = 300 * s;
            var mh = options * rh + 12 * s;
            var mx = Math.Clamp(anchor.Right - mw, pad, w - pad - mw);
            var my = anchor.Bottom + 6 * s;
            if (my + mh > h - 8 * s)
                my = Math.Max(8 * s, h - 8 * s - mh);
            menu = new RectangleF(mx, my, mw, mh);
            for (var i = 0; i < options; i++)
                menuRows.Add(new RectangleF(mx + 6 * s, my + 6 * s + i * rh, mw - 12 * s, rh));
        }

        // Modo de seleção: no lugar do botão verde, ordenar e filtrar, a contagem e os botões que agem nas marcadas.
        var selectBar = new List<(RectangleF, BrowseHit, string)>();
        var selectCount = RectangleF.Empty;
        if (st.Selecting)
        {
            var chips = new List<(BrowseHit, string, float)>
            {
                (BrowseHit.SelAll, "Marcar todas", 150), (BrowseHit.SelSave, "Salvar em", 128), (BrowseHit.SelLike, "Curtir", 104),
                (BrowseHit.SelQueue, "Na fila", 110),
            };
            if (st.Editable)
                chips.Add((BrowseHit.SelRemove, "Tirar daqui", 136));
            var cx = w - pad;
            for (var i = chips.Count - 1; i >= 0; i--)
            {
                var cw = chips[i].Item3 * s;
                cx -= cw;
                selectBar.Insert(0, (new RectangleF(cx, ay + 6 * s, cw, 40 * s), chips[i].Item1, chips[i].Item2));
                cx -= 10 * s;
            }
            selectCount = RectangleF.FromLTRB(pad, ay, cx, ay + 52 * s);
        }

        return new BrowseLayout
        {
            SelectBar = selectBar, SelectCount = selectCount,
            S = s, Pad = pad, Header = header, Back = back, Close = close,
            TopTitle = RectangleF.FromLTRB(back.Right + 14 * s, back.Y, close.Left - 14 * s, back.Bottom),
            Cover = cover, HeaderText = headerText, Play = play, Shuffle = shuffle, Locate = locateRect,
            Sort = sort, Filter = filter, View = view, Columns = columns, Body = body, Cells = current,
            FirstPage = first.Count, PerPage = rest.Count, Pages = pages,
            Range = range, Prev = prev, Next = next, FooterTop = footerY, PageButtons = buttons, Menu = menu, MenuRows = menuRows,
        };
    }

    public (BrowseHit Hit, int Arg) HitTest(int x, int y, BrowseState st)
    {
        if (st.Menu != BrowseMenu.None)
        {
            for (var i = 0; i < MenuRows.Count; i++)
                if (MenuRows[i].Contains(x, y))
                    return (BrowseHit.MenuItem, i);
            return (BrowseHit.MenuOutside, -1);
        }
        var slack = 8 * S;
        if (Grow(Back, slack).Contains(x, y)) return (BrowseHit.Back, -1);
        if (Grow(Close, slack).Contains(x, y)) return (BrowseHit.Close, -1);
        if (st.Selecting)
        {
            foreach (var (rect, hit, _) in SelectBar)
                if (Grow(rect, slack / 2).Contains(x, y))
                    return (hit, -1);
            return RowsAndFooter(x, y);
        }
        if (Grow(Play, slack).Contains(x, y)) return (BrowseHit.Play, -1);
        if (!Shuffle.IsEmpty && Grow(Shuffle, slack).Contains(x, y)) return (BrowseHit.Shuffle, -1);
        if (!Locate.IsEmpty && Grow(Locate, slack / 2).Contains(x, y)) return (BrowseHit.Locate, -1);
        if (!Sort.IsEmpty && Grow(Sort, slack / 2).Contains(x, y)) return (BrowseHit.Sort, -1);
        if (!Filter.IsEmpty && Grow(Filter, slack / 2).Contains(x, y)) return (BrowseHit.Filter, -1);
        if (!View.IsEmpty && Grow(View, slack / 2).Contains(x, y)) return (BrowseHit.View, -1);
        return RowsAndFooter(x, y);
    }

    private (BrowseHit Hit, int Arg) RowsAndFooter(int x, int y)
    {
        for (var i = 0; i < Cells.Count; i++)
            if (Cells[i].Contains(x, y))
                return (BrowseHit.Row, i);
        if (Pages > 1 && y >= FooterTop - 12 * S)
        {
            // Faixa de baixo até a borda da tela: vale o botão mais perto na horizontal (a borda do painel é menos precisa).
            if (x < Prev.Right + 3 * S && x > Prev.Left - 60 * S) return (BrowseHit.Prev, -1);
            if (x > Next.Left - 3 * S && x < Next.Right + 60 * S) return (BrowseHit.Next, -1);
            foreach (var (rect, page) in PageButtons)
                if (x >= rect.Left - 3 * S && x <= rect.Right + 3 * S)
                    return (BrowseHit.PageNum, page);
        }
        return (BrowseHit.None, -1);
    }

    private static RectangleF Grow(RectangleF r, float by)
    {
        r.Inflate(by, by);
        return r;
    }
}

public static partial class Renderer
{
    private static readonly ConcurrentDictionary<string, Color> Tints = new();

    private static Color? TintFor(string? url)
    {
        if (url is null)
            return null;
        if (Tints.TryGetValue(url, out var known))
            return known;
        if (ImageCache.Shared.Get(url) is not { } image)
            return null;
        var tint = TintOf(image);
        Tints[url] = tint;
        return tint;
    }

    private static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static WidgetFrame RenderBrowse(PixelSize size, WidgetTheme theme, BrowseFrame f)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        var st = f.State;
        var items = BrowseLogic.Visible(st);
        var locate = f.CurrentUri is { } cur && items.Any(i => i.Id == cur) || f.CurrentUri is { } c2 && st.Filter is not null &&
                     st.Page?.Items.Any(i => i.Id == c2) == true;
        var l = BrowseLayout.For(size, st, items.Count, locate);
        var s = l.S;
        g.Clear(Background);

        // Cor da capa no alto, sumindo no fundo escuro (o Spotify faz igual).
        var cover = st.Page?.ImageUrl ?? st.ImageUrl;
        var tint = TintFor(cover) ?? Color.FromArgb(83, 83, 83);
        var top = Mix(tint, Color.Black, 0.35f);
        var fade = (l.Header ? l.Play.Bottom + 40 * s : l.Play.Bottom + 10 * s);
        using (var grad = new LinearGradientBrush(new RectangleF(0, 0, w, fade + 1), top, Background, LinearGradientMode.Vertical))
            g.FillRectangle(grad, 0, 0, w, fade);

        // Voltar e fechar.
        using (var circle = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
        using (var circlePressed = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
        {
            g.FillEllipse(f.Pressed == BrowseHit.Back ? circlePressed : circle, l.Back);
            g.FillEllipse(f.Pressed == BrowseHit.Close ? circlePressed : circle, l.Close);
        }
        DrawGlyph(g, Glyph.ChevronLeft, Inset(l.Back, 0.3f), Text);
        DrawGlyph(g, Glyph.Close, Inset(l.Close, 0.32f), Text);

        var page = st.Page;
        if (l.Header)
        {
            // Capa grande (redonda no artista), tipo, título enorme e a linha de detalhes.
            using (var shadow = new SolidBrush(Color.FromArgb(90, 0, 0, 0)))
                FillRound(g, shadow, new RectangleF(l.Cover.X + 3 * s, l.Cover.Y + 5 * s, l.Cover.Width, l.Cover.Height), st.Artist ? l.Cover.Width / 2 : 6 * s);
            if (st.IsDevices)
                DrawDeviceBox(g, l.Cover, page?.Items.FirstOrDefault(i => i.Active)?.Kind, true, s);
            else
                DrawArt(g, ImageCache.Shared.Get(cover), Rectangle.Round(l.Cover), st.Artist ? (int)(l.Cover.Width / 2) : (int)(5 * s));
            var t = l.HeaderText;
            using var labelFont = Font(theme, CaptionPx * s, bold: true);
            DrawText(g, page?.Label ?? (st.Artist ? "Artista" : st.Album ? "Álbum" : "Playlist"), labelFont, Text,
                new RectangleF(t.X, t.Y + 8 * s, t.Width, labelFont.Height + 2));
            var title = StripEmoji(page?.Title ?? st.Title);
            Font? titleFont = null;
            foreach (var px in new[] { 52f, 44f, 38f, 32f, 27f, 23f })
            {
                titleFont?.Dispose();
                titleFont = Font(theme, px * s, bold: true);
                if (g.MeasureString(title, titleFont).Width <= t.Width)
                    break;
            }
            using (titleFont)
                DrawText(g, title, titleFont!, Text, new RectangleF(t.X - 3 * s, t.Y + 8 * s + labelFont.Height, t.Width + 3 * s, titleFont!.Height + 4));
            if (page is not null)
            {
                using var ownerFont = Font(theme, BodyPx * s, bold: true);
                using var detailFont = Font(theme, CaptionPx * s);
                var y = t.Bottom - detailFont.Height - 4 * s;
                var x = t.X;
                if (!string.IsNullOrEmpty(page.Owner))
                {
                    var owner = StripEmoji(page.Owner);
                    DrawText(g, owner, ownerFont, Text, new RectangleF(x, y, t.Width * 0.6f, ownerFont.Height + 2));
                    x += Math.Min(t.Width * 0.6f, g.MeasureString(owner, ownerFont).Width) + 2 * s;
                }
                var summary = BrowseLogic.Summary(page);
                if (summary.Length > 0)
                    DrawText(g, (x > t.X ? "· " : "") + summary, detailFont, Text,
                        RectangleF.FromLTRB(x, y, t.Right, y + detailFont.Height + 2));
            }
        }
        else
        {
            using var topFont = Font(theme, 21 * s, bold: true);
            DrawText(g, page?.Title ?? st.Title, topFont, Text, l.TopTitle, vcenter: true);
        }

        if (st.Selecting)
        {
            // Modo de seleção: quantas marcadas e os botões que agem nelas.
            using var countFont = Font(theme, 22 * s, bold: true);
            var n = st.Selected!.Count;
            DrawText(g, n == 0 ? "Toque nas músicas" : n == 1 ? "1 selecionada" : $"{n} selecionadas", countFont, Text, l.SelectCount, vcenter: true);
            using var selFont = Font(theme, CaptionPx * s, bold: true);
            foreach (var (rect, hit, label) in l.SelectBar)
            {
                var enabled = hit == BrowseHit.SelAll || n > 0;
                var danger = hit == BrowseHit.SelRemove;
                var fill = f.Pressed == hit ? Color.FromArgb(90, 255, 255, 255)
                    : hit == BrowseHit.SelSave && enabled ? Accent : Color.FromArgb(enabled ? 34 : 14, 255, 255, 255);
                using (var b = new SolidBrush(fill))
                    FillRound(g, b, rect, rect.Height / 2);
                var color = !enabled ? Color.FromArgb(90, 255, 255, 255) : hit == BrowseHit.SelSave ? Background
                    : danger ? Color.FromArgb(255, 160, 80) : Text;
                DrawText(g, label, selFont, color, rect, center: true, vcenter: true);
            }
        }
        else
        {
            // Botão verde, aleatório, "tocando agora" e os botões de ordenar, filtrar e exibir.
            DrawPlayBadge(g, l.Play, f.ContextPlaying && !f.Paused, f.Pressed == BrowseHit.Play);
            if (!l.Shuffle.IsEmpty)
            {
            if (f.Pressed == BrowseHit.Shuffle)
                using (var p = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
                    g.FillEllipse(p, Inset(l.Shuffle, -0.15f));
            DrawGlyph(g, Glyph.Shuffle, Inset(l.Shuffle, 0.1f), f.Shuffle ? Accent : Muted);
            if (f.Shuffle)
                using (var dot = new SolidBrush(Accent))
                    g.FillEllipse(dot, l.Shuffle.X + l.Shuffle.Width / 2 - 2.5f * s, l.Shuffle.Bottom + 1 * s, 5 * s, 5 * s);
            }

            using var chipFont = Font(theme, CaptionPx * s, bold: true);
            if (!l.Locate.IsEmpty)
            {
                DrawChip(g, l.Locate, f.Pressed == BrowseHit.Locate, false, s);
                DrawBars(g, new RectangleF(l.Locate.X + 12 * s, l.Locate.Y + 9 * s, 14 * s, 14 * s), true);
                DrawText(g, "Tocando agora", chipFont, Accent, RectangleF.FromLTRB(l.Locate.X + 32 * s, l.Locate.Y, l.Locate.Right - 8 * s, l.Locate.Bottom), vcenter: true);
            }
            if (!l.Sort.IsEmpty)
            {
            var sortText = BrowseLogic.SortLabel(st, st.Sort) + (st.Sort == BrowseSort.Custom ? "" : st.Descending ? " ↓" : " ↑");
            DrawChip(g, l.Sort, f.Pressed == BrowseHit.Sort || st.Menu == BrowseMenu.Sort, false, s);
            DrawSortIcon(g, new RectangleF(l.Sort.X + 11 * s, l.Sort.Y + 9 * s, 14 * s, 14 * s), Text);
            DrawText(g, sortText, chipFont, Text, RectangleF.FromLTRB(l.Sort.X + 32 * s, l.Sort.Y, l.Sort.Right - 26 * s, l.Sort.Bottom), vcenter: true);
            DrawCaret(g, l.Sort, Text, s);

            var filtered = st.Filter is not null;
            DrawChip(g, l.Filter, f.Pressed == BrowseHit.Filter || st.Menu == BrowseMenu.Filter, filtered, s);
            var filterColor = filtered ? Background : Text;
            DrawFunnel(g, new RectangleF(l.Filter.X + 11 * s, l.Filter.Y + 9 * s, 14 * s, 14 * s), filterColor);
            DrawText(g, BrowseLogic.FilterLabel(st), chipFont, filterColor, RectangleF.FromLTRB(l.Filter.X + 32 * s, l.Filter.Y, l.Filter.Right - 26 * s, l.Filter.Bottom), vcenter: true);
            DrawCaret(g, l.Filter, filterColor, s);
            }

            if (!l.View.IsEmpty)
            {
                DrawChip(g, l.View, f.Pressed == BrowseHit.View || st.Menu == BrowseMenu.View, false, s);
                DrawModeIcon(g, new RectangleF(l.View.X + 10 * s, l.View.Y + 8 * s, 16 * s, 16 * s), st.Mode, Text, s);
                DrawCaret(g, l.View, Text, s);
            }
        }

        using var rowFont = Font(theme, BodyPx * s, bold: true);
        using var subFont = Font(theme, CaptionPx * s);
        using var smallFont = Font(theme, CaptionPx * s);
        if (st.Error is { } error)
        {
            DrawText(g, error, rowFont, Muted, l.Body, center: true, vcenter: true, wrap: true);
        }
        else if (page is null)
        {
            DrawText(g, "Carregando...", rowFont, Muted, l.Body, center: true, vcenter: true);
        }
        else if (items.Count == 0)
        {
            var empty = st.IsQueue ? "A fila está vazia. Toque algo no Spotify."
                : st.IsDevices ? "Nenhum aparelho com o Spotify aberto. Abra o Spotify no celular ou no PC."
                : st.Filter is null ? "Nada para mostrar aqui." : "Nada com esse filtro.";
            DrawText(g, empty, rowFont, Muted, l.Body, center: true, vcenter: true, wrap: true);
        }
        else
        {
            var pageIndex = Math.Clamp(st.PageIndex, 0, l.Pages - 1);
            var start = l.Start(pageIndex);
            var cols = TrackColumns(l, st, w);
            if (!l.Columns.IsEmpty)
            {
                using var headFont = Font(theme, CaptionPx * s);
                var c = l.Columns;
                DrawText(g, "#", headFont, Muted, new RectangleF(c.X, c.Y, cols.Num - 10 * s, c.Height), right: true, vcenter: true);
                DrawText(g, "Título", headFont, Muted, new RectangleF(cols.Text, c.Y, cols.TitleW, c.Height), vcenter: true);
                if (cols.ArtistW > 0)
                    DrawText(g, "Artista", headFont, Muted, new RectangleF(cols.ArtistX, c.Y, cols.ArtistW, c.Height), vcenter: true);
                if (cols.AlbumW > 0)
                    DrawText(g, st.Sort == BrowseSort.Added ? "Adicionada em" : "Álbum", headFont, Muted,
                        new RectangleF(cols.AlbumX, c.Y, cols.AlbumW, c.Height), vcenter: true);
                DrawClock(g, new RectangleF(c.Right - 30 * s, c.Y + (c.Height - 15 * s) / 2, 15 * s, 15 * s), Muted, s);
                using var line = new Pen(Color.FromArgb(40, 255, 255, 255), Math.Max(1, s));
                g.DrawLine(line, c.X, c.Bottom, c.Right, c.Bottom);
            }
            for (var i = 0; i < l.Cells.Count && start + i < items.Count; i++)
            {
                var item = items[start + i];
                var active = st.IsDevices ? item.Active : st.IsQueue ? item.Kind == "current" : item.Id == f.CurrentUri;
                var pressed = f.Pressed == BrowseHit.Row && f.PressedArg == i;
                if (st.Mode == BrowseMode.Grid)
                    DrawTile(g, theme, l.Cells[i], item, active, pressed, f, st, s);
                else
                    DrawRow(g, l.Cells[i], item, start + i, active, pressed, f, st, cols, rowFont, subFont, s);
            }

            using var rangeFont = Font(theme, CaptionPx * s);
            var last = Math.Min(items.Count, start + l.Cells.Count);
            var noun = st.Artist ? "" : st.IsDevices ? (items.Count == 1 ? " aparelho" : " aparelhos") : " músicas";
            DrawText(g, $"{start + 1}–{last} de {items.Count}{noun}", rangeFont, Muted, l.Range, vcenter: true);
            if (l.Pages > 1)
            {
                using var numFont = Font(theme, BodyPx * s, bold: true);
                DrawPageArrow(g, l.Prev, Glyph.ChevronLeft, pageIndex > 0, f.Pressed == BrowseHit.Prev);
                DrawPageArrow(g, l.Next, Glyph.ChevronRight, pageIndex < l.Pages - 1, f.Pressed == BrowseHit.Next);
                foreach (var (rect, p) in l.PageButtons)
                {
                    var on = p == pageIndex;
                    if (on || (f.Pressed == BrowseHit.PageNum && f.PressedArg == p))
                        using (var b = new SolidBrush(on ? Text : Color.FromArgb(50, 255, 255, 255)))
                            g.FillEllipse(b, Inset(rect, 0.06f));
                    DrawText(g, (p + 1).ToString(CultureInfo.InvariantCulture), numFont, on ? Background : Muted, rect, center: true, vcenter: true);
                }
            }
        }

        if (st.Menu != BrowseMenu.None && !l.Menu.IsEmpty)
            DrawMenu(g, theme, l, BrowseLogic.MenuOptions(st), f, s);

        DrawToast(g, theme, f.Toast, new RectangleF(0, h * 0.74f, w, h * 0.14f), s * 1.6f);
        return ToFrame(bmp);
    }

    private readonly record struct Cols(float Num, float Cover, float Text, float TitleW, float ArtistX, float ArtistW, float AlbumX, float AlbumW, float Dur);

    /// <summary>Colunas da lista: # · capa · título (e artista) · álbum · duração.</summary>
    private static Cols TrackColumns(BrowseLayout l, BrowseState st, float w)
    {
        var s = l.S;
        var x = l.Pad;
        var right = w - l.Pad;
        var num = st.Artist || st.IsDevices ? 0 : 48 * s;
        var coverW = st.Mode == BrowseMode.Compact ? 0 : 42 * s;
        var text = x + num + (coverW > 0 ? coverW + 12 * s : 0);
        var dur = st.Artist || st.IsDevices ? 0 : 64 * s;
        var avail = right - dur - text - 12 * s;
        var albumW = st.Artist || st.Album || st.IsDevices ? 0 : avail * (st.Mode == BrowseMode.Compact ? 0.3f : 0.36f);
        var artistW = st.Mode == BrowseMode.Compact && !st.Artist ? avail * 0.28f : 0;
        var titleW = avail - albumW - artistW - (albumW > 0 ? 16 * s : 0) - (artistW > 0 ? 16 * s : 0);
        var artistX = text + titleW + 16 * s;
        var albumX = right - dur - albumW - 4 * s;
        return new Cols(num, coverW, text, titleW, artistX, artistW, albumX, albumW, dur);
    }

    /// <summary>Círculo de seleção: verde com o "✓" quando marcada, só o contorno quando não.</summary>
    private static void DrawCheck(Graphics g, RectangleF r, bool on, float s)
    {
        if (on)
        {
            using var green = new SolidBrush(Accent);
            g.FillEllipse(green, r);
            using var pen = new Pen(Background, Math.Max(2, r.Width * 0.12f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, [new PointF(r.X + r.Width * 0.27f, r.Y + r.Height * 0.52f), new PointF(r.X + r.Width * 0.44f, r.Y + r.Height * 0.68f),
                new PointF(r.X + r.Width * 0.74f, r.Y + r.Height * 0.36f)]);
        }
        else
        {
            using var ring = new Pen(Color.FromArgb(200, 255, 255, 255), Math.Max(1.5f, 2 * s));
            g.DrawEllipse(ring, r);
        }
    }

    /// <summary>Quadrado com o desenho do aparelho (celular, PC, caixa, TV) no lugar da capa.</summary>
    private static void DrawDeviceBox(Graphics g, RectangleF r, string? kind, bool active, float s)
    {
        using (var b = new SolidBrush(active ? Color.FromArgb(40, 30, 215, 96) : Color.FromArgb(40, 255, 255, 255)))
            FillRound(g, b, r, Math.Max(4 * s, r.Width * 0.06f));
        DrawGlyph(g, DeviceGlyph(kind), Inset(r, 0.24f), active ? Accent : Text);
    }

    private static void DrawRow(Graphics g, RectangleF r, ListItem item, int index, bool active, bool pressed, BrowseFrame f,
        BrowseState st, Cols c, Font rowFont, Font subFont, float s)
    {
        var selected = st.Selected?.Contains(item.Id) == true;
        if (pressed || selected)
            using (var b = new SolidBrush(Color.FromArgb(selected ? 30 : 40, selected ? 30 : 255, selected ? 215 : 255, selected ? 96 : 255)))
                FillRound(g, b, r, 6 * s);
        var played = st.IsQueue && item.Kind == "history";
        var title = active ? Accent : played ? Muted : Text;
        if (st.Selecting && c.Num > 0)
        {
            var d = Math.Min(r.Height * 0.5f, 24 * s);
            DrawCheck(g, new RectangleF(r.X + c.Num - 10 * s - d, r.Y + (r.Height - d) / 2, d, d), selected, s);
        }
        else if (c.Num > 0)
        {
            var numBox = new RectangleF(r.X, r.Y, c.Num - 10 * s, r.Height);
            // Na fila o número é a posição entre as próximas (1 = a seguinte); as que tocaram ficam sem número.
            var number = !st.IsQueue ? (index + 1).ToString(CultureInfo.InvariantCulture)
                : item.Kind == "queue" ? (item.Index + 1).ToString(CultureInfo.InvariantCulture) : "";
            if (active && ((f.ContextPlaying && !f.Paused) || st.IsQueue))
                DrawBars(g, new RectangleF(numBox.Right - 16 * s, r.Y + (r.Height - 16 * s) / 2, 16 * s, 16 * s), true);
            else
                DrawText(g, number, subFont, active ? Accent : Muted, numBox, right: true, vcenter: true);
        }
        if (c.Cover > 0)
        {
            var box = new RectangleF(r.X + c.Num, r.Y + (r.Height - c.Cover) / 2, c.Cover, c.Cover);
            if (st.IsDevices)
                DrawDeviceBox(g, box, item.Kind, active, s);
            else
                DrawArt(g, ImageCache.Shared.Get(item.ImageUrl), Rectangle.Round(box), (int)(4 * s));
        }
        var artists = item.Meta is { Artists.Count: > 0 } m && !st.Artist ? string.Join(", ", m.Artists) : item.Subtitle;
        if (played)
            artists = "Já tocou · " + artists;
        var titleRight = c.Text + c.TitleW;
        if (st.Artist)
        {
            // Item da página do artista: abre outra lista, seta à direita.
            var cs = r.Height * 0.3f;
            DrawGlyph(g, Glyph.ChevronRight, new RectangleF(r.Right - cs - 10 * s, r.Y + (r.Height - cs) / 2, cs, cs), Muted);
            titleRight = r.Right - cs - 24 * s;
        }
        if (st.Mode == BrowseMode.Compact)
        {
            DrawText(g, item.Title, rowFont, title, new RectangleF(c.Text, r.Y, titleRight - c.Text, r.Height), vcenter: true);
            if (c.ArtistW > 0)
                DrawText(g, artists, subFont, Muted, new RectangleF(c.ArtistX, r.Y, c.ArtistW, r.Height), vcenter: true);
        }
        else
        {
            var ty = r.Y + (r.Height - rowFont.Height - subFont.Height) / 2;
            DrawText(g, item.Title, rowFont, title, new RectangleF(c.Text, ty, titleRight - c.Text, rowFont.Height + 2));
            DrawText(g, artists, subFont, Muted, new RectangleF(c.Text, ty + rowFont.Height, titleRight - c.Text, subFont.Height + 2));
        }
        if (c.AlbumW > 0)
        {
            var text = st.Sort == BrowseSort.Added && item.Meta?.AddedAt is { } at
                ? at.ToLocalTime().ToString("d 'de' MMM. 'de' yyyy", new CultureInfo("pt-BR"))
                : item.Meta?.Album ?? "";
            DrawText(g, text, subFont, Muted, new RectangleF(c.AlbumX, r.Y, c.AlbumW, r.Height), vcenter: true);
        }
        if (c.Dur > 0 && item.Meta?.DurationMs is > 0 and var ms)
            DrawText(g, $"{ms / 60000}:{ms / 1000 % 60:00}", subFont, Muted, new RectangleF(r.Right - c.Dur, r.Y, c.Dur - 12 * s, r.Height), right: true, vcenter: true);
    }

    private static void DrawTile(Graphics g, WidgetTheme theme, RectangleF r, ListItem item, bool active, bool pressed, BrowseFrame f,
        BrowseState st, float s)
    {
        var selected = st.Selected?.Contains(item.Id) == true;
        using (var card = new SolidBrush(pressed ? Color.FromArgb(60, 255, 255, 255) : selected ? Color.FromArgb(50, 30, 215, 96) : Color.FromArgb(16, 255, 255, 255)))
            FillRound(g, card, r, 8 * s);

        var side = r.Width - 20 * s;
        var box = new RectangleF(r.X + 10 * s, r.Y + 10 * s, side, Math.Min(side, r.Height - 60 * s));
        box.Width = box.Height;
        box.X = r.X + (r.Width - box.Width) / 2;
        DrawArt(g, ImageCache.Shared.Get(item.ImageUrl), Rectangle.Round(box), (int)(6 * s));
        if (active)
        {
            var b = 30 * s;
            DrawPlayBadge(g, new RectangleF(box.Right - b - 6 * s, box.Bottom - b - 6 * s, b, b), f.ContextPlaying && !f.Paused, false);
        }
        using var titleFont = Font(theme, CaptionPx * s, bold: true);
        using var subFont = Font(theme, CaptionPx * s);
        var tx = new RectangleF(r.X + 10 * s, box.Bottom + 6 * s, r.Width - 20 * s, titleFont.Height + 2);
        DrawText(g, item.Title, titleFont, active ? Accent : Text, tx);
        var sub = item.Meta is { Artists.Count: > 0 } m && !st.Artist ? string.Join(", ", m.Artists) : item.Subtitle;
        DrawText(g, sub, subFont, Muted, new RectangleF(tx.X, tx.Bottom - 2, tx.Width, subFont.Height + 2));
        if (st.Selecting)
        {
            // Por cima da capa, no canto, com uma sombra para aparecer em capa clara.
            var check = new RectangleF(r.Right - 40 * s, r.Y + 14 * s, 28 * s, 28 * s);
            using (var shade = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
                g.FillEllipse(shade, Inset(check, -0.12f));
            DrawCheck(g, check, selected, s);
        }
    }

    private static void DrawMenu(Graphics g, WidgetTheme theme, BrowseLayout l, IReadOnlyList<BrowseOption> options, BrowseFrame f, float s)
    {
        using (var dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
            g.FillRectangle(dim, 0, 0, g.VisibleClipBounds.Width, g.VisibleClipBounds.Height);
        using (var shadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
            FillRound(g, shadow, new RectangleF(l.Menu.X + 2 * s, l.Menu.Y + 6 * s, l.Menu.Width, l.Menu.Height), 8 * s);
        using (var panel = new SolidBrush(Color.FromArgb(40, 40, 40)))
            FillRound(g, panel, l.Menu, 8 * s);
        using var font = Font(theme, BodyPx * s);
        using var detail = Font(theme, CaptionPx * s);
        for (var i = 0; i < options.Count && i < l.MenuRows.Count; i++)
        {
            var o = options[i];
            var r = l.MenuRows[i];
            if (f.Pressed == BrowseHit.MenuItem && f.PressedArg == i)
                using (var b = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
                    FillRound(g, b, r, 4 * s);
            var color = o.Selected ? Accent : Text;
            var textR = RectangleF.FromLTRB(r.X + 12 * s, r.Y, r.Right - 70 * s, r.Bottom);
            if (f.State.Menu == BrowseMenu.View)
            {
                var mode = Enum.Parse<BrowseMode>(o.Key);
                DrawModeIcon(g, new RectangleF(r.X + 12 * s, r.Y + 12 * s, 16 * s, 16 * s), mode, color, s);
                textR.X += 28 * s;
                textR.Width -= 28 * s;
            }
            DrawText(g, o.Label, font, color, textR, vcenter: true);
            if (o.Detail is { } d)
                DrawText(g, d, detail, o.Selected ? Accent : Muted, RectangleF.FromLTRB(r.Right - 66 * s, r.Y, r.Right - (o.Selected ? 34 : 12) * s, r.Bottom), right: true, vcenter: true);
            if (o.Selected)
                DrawCheck(g, new RectangleF(r.Right - 30 * s, r.Y + 12 * s, 16 * s, 16 * s), Accent, s);
        }
    }

    // ------------------------------------------------------------------ peças pequenas

    private static RectangleF Inset(RectangleF r, float frac)
    {
        r.Inflate(-r.Width * frac, -r.Height * frac);
        return r;
    }

    private static void DrawChip(Graphics g, RectangleF r, bool pressed, bool selected, float s)
    {
        var color = selected ? (pressed ? Color.FromArgb(25, 170, 75) : Accent) : pressed ? Color.FromArgb(80, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255);
        using var b = new SolidBrush(color);
        FillRound(g, b, r, r.Height / 2);
    }

    private static void DrawCaret(Graphics g, RectangleF chip, Color color, float s)
    {
        var cx = chip.Right - 15 * s;
        var cy = chip.Y + chip.Height / 2 + 1 * s;
        using var b = new SolidBrush(color);
        g.FillPolygon(b, [new PointF(cx - 5 * s, cy - 3 * s), new PointF(cx + 5 * s, cy - 3 * s), new PointF(cx, cy + 3 * s)]);
    }

    /// <summary>Três barrinhas verdes: "tocando agora" no lugar do número, como no Spotify.</summary>
    private static void DrawBars(Graphics g, RectangleF r, bool on)
    {
        using var b = new SolidBrush(Accent);
        var bw = r.Width / 4.2f;
        float[] heights = [0.55f, 1f, 0.75f];
        for (var i = 0; i < 3; i++)
        {
            var bh = r.Height * heights[i];
            g.FillRectangle(b, r.X + i * bw * 1.55f, r.Bottom - bh, bw, bh);
        }
    }

    private static void DrawSortIcon(Graphics g, RectangleF r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.5f, r.Width / 8)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, r.X, r.Y + r.Height * 0.15f, r.Right, r.Y + r.Height * 0.15f);
        g.DrawLine(pen, r.X, r.Y + r.Height * 0.5f, r.X + r.Width * 0.7f, r.Y + r.Height * 0.5f);
        g.DrawLine(pen, r.X, r.Y + r.Height * 0.85f, r.X + r.Width * 0.4f, r.Y + r.Height * 0.85f);
    }

    private static void DrawFunnel(Graphics g, RectangleF r, Color color)
    {
        using var b = new SolidBrush(color);
        g.FillPolygon(b,
        [
            new PointF(r.X, r.Y + r.Height * 0.08f), new PointF(r.Right, r.Y + r.Height * 0.08f),
            new PointF(r.X + r.Width * 0.6f, r.Y + r.Height * 0.52f), new PointF(r.X + r.Width * 0.6f, r.Bottom),
            new PointF(r.X + r.Width * 0.4f, r.Y + r.Height * 0.86f), new PointF(r.X + r.Width * 0.4f, r.Y + r.Height * 0.52f),
        ]);
    }

    private static void DrawModeIcon(Graphics g, RectangleF r, BrowseMode mode, Color color, float s)
    {
        using var b = new SolidBrush(color);
        switch (mode)
        {
            case BrowseMode.Grid:
                var q = r.Width * 0.44f;
                foreach (var (x, y) in new[] { (0f, 0f), (1f, 0f), (0f, 1f), (1f, 1f) })
                    g.FillRectangle(b, r.X + x * (r.Width - q), r.Y + y * (r.Height - q), q, q);
                break;
            case BrowseMode.Compact:
                for (var i = 0; i < 4; i++)
                    g.FillRectangle(b, r.X, r.Y + i * r.Height / 3.4f, r.Width, Math.Max(1.5f, 2 * s));
                break;
            default:
                for (var i = 0; i < 3; i++)
                {
                    var y = r.Y + i * r.Height / 2.4f;
                    g.FillRectangle(b, r.X, y, r.Width * 0.25f, r.Width * 0.25f);
                    g.FillRectangle(b, r.X + r.Width * 0.38f, y + r.Width * 0.06f, r.Width * 0.62f, Math.Max(1.5f, 2 * s));
                }
                break;
        }
    }

    private static void DrawClock(Graphics g, RectangleF r, Color color, float s)
    {
        using var pen = new Pen(color, Math.Max(1.2f, 1.5f * s));
        g.DrawEllipse(pen, r);
        var c = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
        g.DrawLine(pen, c, new PointF(c.X, r.Y + r.Height * 0.22f));
        g.DrawLine(pen, c, new PointF(r.X + r.Width * 0.72f, c.Y));
    }

    private static void DrawCheck(Graphics g, RectangleF r, Color color, float s)
    {
        using var pen = new Pen(color, Math.Max(2, 2.4f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new PointF(r.X, r.Y + r.Height * 0.55f), new PointF(r.X + r.Width * 0.38f, r.Bottom - r.Height * 0.1f), new PointF(r.Right, r.Y + r.Height * 0.12f)]);
    }

    private static void DrawPageArrow(Graphics g, RectangleF r, Glyph glyph, bool enabled, bool pressed)
    {
        if (pressed && enabled)
            using (var b = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
                g.FillEllipse(b, r);
        DrawGlyph(g, glyph, Inset(r, 0.3f), enabled ? Text : Dim);
    }
}
