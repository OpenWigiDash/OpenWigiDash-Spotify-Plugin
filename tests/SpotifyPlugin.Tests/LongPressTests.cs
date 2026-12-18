using System.Reflection;
using OpenWigi.Sdk;
using SpotifyWidget;
using Xunit;

namespace SpotifyPlugin.Tests;

/// <summary>Painel de mentira: responde só ao que os widgets usam (tamanho, tema, relógio, tela cheia, redesenhar).</summary>
public class FakePanel : DispatchProxy
{
    public PixelSize Size = new(198, 143);
    public List<bool> FullscreenRequests = [];
    public int Renders;

    public static (IWidgetContext Context, FakePanel Panel) Create(PixelSize size)
    {
        var context = Create<IWidgetContext, FakePanel>();
        var panel = (FakePanel)(object)context;
        panel.Size = size;
        return (context, panel);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_PixelSize": return Size;
            case "get_Theme": return new WidgetTheme();
            case "get_Stopping": return CancellationToken.None;
            case "get_Host": return HostProxy.Make();
            case "RequestRender": Renders++; return null;
            case "RequestFullscreenAsync":
                FullscreenRequests.Add((bool)args![0]!);
                return ValueTask.FromResult(true);
            case "OpenPluginSettingsAsync": return ValueTask.FromResult(false);
        }
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(ValueTask)) return ValueTask.CompletedTask;
        if (type == typeof(Task)) return Task.CompletedTask;
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public class HostProxy : DispatchProxy
{
    public static object Make()
    {
        var hostType = typeof(IWidgetContext).GetProperty("Host")!.PropertyType;
        return typeof(DispatchProxy).GetMethod(nameof(Create), 2, Type.EmptyTypes)!.MakeGenericMethod(hostType, typeof(HostProxy)).Invoke(null, null)!;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Time") return TimeProvider.System;
        var type = method.ReturnType;
        return type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public class LongPressTests
{
    private static TouchEvent Touch(TouchKind kind, int x, int y, double progress = 0) =>
        new() { Kind = kind, X = x, Y = y, Progress = progress };

    private static byte[] Pixels(WidgetFrame f) => f.Pixels.ToArray();

    [Fact]
    public async Task Segurar_mostra_o_anel_abre_o_menu_e_o_toque_que_abriu_nao_vale()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(198, 143));
        IWidgetInstance widget = new ShuffleInstance(context);
        var normal = Pixels(await widget.RenderAsync(RenderReason.Requested, default));

        await widget.OnTouchAsync(Touch(TouchKind.PressStarted, 99, 70), default);
        await widget.OnTouchAsync(Touch(TouchKind.PressProgress, 99, 70, 0.7), default);
        var holding = Pixels(await widget.RenderAsync(RenderReason.Requested, default));
        Assert.NotEqual(normal, holding); // o anel aparece

        await widget.OnTouchAsync(Touch(TouchKind.LongPress, 99, 70, 1), default);
        Assert.Equal([true], panel.FullscreenRequests); // menu em tela cheia
        panel.Size = new PixelSize(1016, 592);
        var menu = await widget.RenderAsync(RenderReason.Requested, default);
        Assert.Equal(1016, menu.Size.Width);

        await widget.OnTouchAsync(Touch(TouchKind.PressEnded, 99, 70), default);
        await widget.OnTouchAsync(Touch(TouchKind.Tap, 99, 70), default);
        Assert.Equal([true], panel.FullscreenRequests); // o toque que abriu não fechou nem escolheu nada

        // "Fechar", lá embaixo perto da borda
        await widget.OnTouchAsync(Touch(TouchKind.PressStarted, 500, 590), default);
        await widget.OnTouchAsync(Touch(TouchKind.PressEnded, 500, 590), default);
        await widget.OnTouchAsync(Touch(TouchKind.Tap, 500, 590), default);
        Assert.Equal([true, false], panel.FullscreenRequests);
    }

    [Fact]
    public async Task Toque_rapido_nao_abre_menu()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(198, 143));
        IWidgetInstance widget = new ShuffleInstance(context);
        await widget.OnTouchAsync(Touch(TouchKind.PressStarted, 99, 70), default);
        await widget.OnTouchAsync(Touch(TouchKind.PressProgress, 99, 70, 0.1), default);
        await widget.OnTouchAsync(Touch(TouchKind.PressEnded, 99, 70), default);
        await widget.OnTouchAsync(Touch(TouchKind.Tap, 99, 70), default);
        Assert.Empty(panel.FullscreenRequests);
    }

    [Fact]
    public void Menu_acha_cada_botao_e_fecha_pela_borda()
    {
        var l = ActionSheetLayout.For(new PixelSize(1016, 592), 8);
        for (var i = 0; i < 8; i++)
            Assert.Equal(i, l.HitTest((int)(l.Buttons[i].X + l.Buttons[i].Width / 2), (int)(l.Buttons[i].Y + l.Buttons[i].Height / 2)));
        Assert.Equal(-1, l.HitTest(500, 591));
        Assert.Equal(-1, l.HitTest((int)l.Close.X + 20, (int)l.Close.Y + 20));
    }

    /// <summary>Widget de teste: "fica" continua em tela cheia (como Letra), "volta" não (como Curtir).</summary>
    private sealed class Probe(IWidgetContext context) : SpotifyInstanceBase(context)
    {
        public bool Full;
        public List<string> Ran = [];
        public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, Glyph.Play, "x", null, false));
        public override ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken) { Full = fullscreen; return ValueTask.CompletedTask; }
        protected override IReadOnlyList<SheetAction>? LongPressActions() => [new("fica", "Fica", Glyph.Lyrics), new("volta", "Volta", Glyph.Heart)];
        protected override bool SheetStaysFullscreen(string key) => key == "fica";
        protected override Task<string?> RunSheetActionAsync(string key) { Ran.Add(key + (Full ? ":cheia" : ":pequena")); return Task.FromResult<string?>(null); }
    }

    private static async Task<(Probe, FakePanel, IWidgetInstance)> OpenMenu()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(198, 143));
        var probe = new Probe(context);
        IWidgetInstance w = probe;
        await w.OnTouchAsync(Touch(TouchKind.PressStarted, 50, 50), default);
        await w.OnTouchAsync(Touch(TouchKind.LongPress, 50, 50, 1), default);
        await w.OnFullscreenChangedAsync(true, default); // o painel avisa: entrou em tela cheia (do menu)
        Assert.False(probe.Full); // o widget por baixo não acha que é dele
        panel.Size = new PixelSize(1016, 592);
        await w.OnTouchAsync(Touch(TouchKind.PressEnded, 50, 50), default);
        await w.OnTouchAsync(Touch(TouchKind.Tap, 50, 50), default);
        return (probe, panel, w);
    }

    private static async Task Choose(IWidgetInstance w, int index)
    {
        var b = ActionSheetLayout.For(new PixelSize(1016, 592), 2).Buttons[index];
        var (x, y) = ((int)(b.X + b.Width / 2), (int)(b.Y + b.Height / 2));
        await w.OnTouchAsync(Touch(TouchKind.PressStarted, x, y), default);
        await w.OnTouchAsync(Touch(TouchKind.PressEnded, x, y), default);
        await w.OnTouchAsync(Touch(TouchKind.Tap, x, y), default);
    }

    [Fact]
    public async Task Acao_em_tela_cheia_herda_a_tela_do_menu_sem_sair_e_entrar()
    {
        var (probe, panel, w) = await OpenMenu();
        await Choose(w, 0);
        Assert.Equal(["fica:cheia"], probe.Ran);
        Assert.Equal([true], panel.FullscreenRequests); // nenhum "sair" que chegaria atrasado
        Assert.True(probe.Full);
        await w.OnFullscreenChangedAsync(false, default); // minimizar depois é com o widget
        Assert.False(probe.Full);
    }

    [Fact]
    public async Task Acao_rapida_fecha_a_tela_cheia_antes()
    {
        var (probe, panel, w) = await OpenMenu();
        await Choose(w, 1);
        Assert.Equal(["volta:pequena"], probe.Ran);
        Assert.Equal([true, false], panel.FullscreenRequests);
        await w.OnFullscreenChangedAsync(false, default); // o aviso atrasado não muda nada
        Assert.False(probe.Full);
    }

    /// <summary>Lista de teste: segurar uma linha abre o menu do item por cima, já em tela cheia.</summary>
    private sealed class ListProbe(IWidgetContext context) : SpotifyInstanceBase(context)
    {
        public List<string> Ran = [];
        public int Taps;
        public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, Glyph.Queue, "lista", null, false));
        public override ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
        {
            if (touch.Kind == TouchKind.LongPress)
                ShowItemSheet(new ActionSheetState("Música", "Artista", null, null,
                    [new("a", "A", Glyph.Heart), new("b", "B", Glyph.Plus)]), key => { Ran.Add(key); return Task.FromResult<string?>(null); });
            else if (touch.Kind == TouchKind.Tap)
                Taps++;
            return ValueTask.CompletedTask;
        }
        public bool Open => LayerOpen;
    }

    [Fact]
    public async Task Segurar_linha_abre_menu_do_item_sem_mexer_na_tela_cheia()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(1016, 592));
        var probe = new ListProbe(context);
        IWidgetInstance w = probe;
        await w.OnTouchAsync(Touch(TouchKind.PressStarted, 300, 300), default);
        await w.OnTouchAsync(Touch(TouchKind.LongPress, 300, 300, 1), default);
        Assert.True(probe.Open);
        await w.OnTouchAsync(Touch(TouchKind.PressEnded, 300, 300), default);
        await w.OnTouchAsync(Touch(TouchKind.Tap, 300, 300), default); // o toque que abriu
        Assert.Empty(probe.Ran);
        Assert.Equal(0, probe.Taps); // não tocou a música por baixo

        await Choose(w, 1);
        Assert.Equal(["b"], probe.Ran);
        Assert.False(probe.Open); // menu fechou: a lista continua
        Assert.Empty(panel.FullscreenRequests); // a lista já estava em tela cheia: nada de sair e entrar
    }

    [Fact]
    public async Task Fechar_o_menu_do_item_volta_para_a_lista()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(1016, 592));
        var probe = new ListProbe(context);
        IWidgetInstance w = probe;
        await w.OnTouchAsync(Touch(TouchKind.LongPress, 300, 300, 1), default);
        foreach (var k in new[] { TouchKind.PressStarted, TouchKind.PressEnded, TouchKind.Tap })
            await w.OnTouchAsync(Touch(k, 500, 590), default);
        Assert.False(probe.Open);
        Assert.Empty(probe.Ran);
        Assert.Empty(panel.FullscreenRequests);
        await w.OnTouchAsync(Touch(TouchKind.LongPress, 300, 300, 1), default);
        await w.OnFullscreenChangedAsync(false, default); // o painel saiu da tela cheia: o menu some junto
        Assert.False(probe.Open);
    }

    /// <summary>Widget de teste que abre a tela da lista (como a Fila do player) pelo menu ou num toque.</summary>
    private sealed class BrowseProbe(IWidgetContext context) : SpotifyInstanceBase(context)
    {
        public bool Full;
        public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, Glyph.Queue, "fila", null, false));
        public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
        {
            if (touch.Kind == TouchKind.Tap)
                await OpenBrowseRootAsync(DevicesUri, "Tocar em", null, Full);
        }
        public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken) { Full = fullscreen; return ValueTask.CompletedTask; }
        protected override IReadOnlyList<SheetAction>? LongPressActions() => BrowseOpen || Full ? null : [new("fila", "Fila", Glyph.Queue), new("x", "X", Glyph.Heart)];
        protected override bool SheetStaysFullscreen(string key) => key == "fila";
        protected override async Task<string?> RunSheetActionAsync(string key)
        {
            await OpenBrowseRootAsync(DevicesUri, "Tocar em", null, Full);
            return null;
        }
        public bool Browsing => BrowseOpen;
    }

    private static async Task TapAt(IWidgetInstance w, int x, int y)
    {
        foreach (var k in new[] { TouchKind.PressStarted, TouchKind.PressEnded, TouchKind.Tap })
            await w.OnTouchAsync(Touch(k, x, y), default);
    }

    [Fact]
    public async Task Fila_pelo_menu_abre_na_tela_da_playlist_e_fechar_volta_ao_tamanho_pequeno()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(198, 143));
        var probe = new BrowseProbe(context);
        IWidgetInstance w = probe;
        await w.OnTouchAsync(Touch(TouchKind.PressStarted, 50, 50), default);
        await w.OnTouchAsync(Touch(TouchKind.LongPress, 50, 50, 1), default);
        await w.OnFullscreenChangedAsync(true, default);
        panel.Size = new PixelSize(1016, 592);
        await w.OnTouchAsync(Touch(TouchKind.PressEnded, 50, 50), default);
        await w.OnTouchAsync(Touch(TouchKind.Tap, 50, 50), default);
        await Choose(w, 0);
        Assert.True(probe.Browsing);
        Assert.Equal([true], panel.FullscreenRequests); // a tela cheia do menu passou para a lista
        var frame = await w.RenderAsync(RenderReason.Requested, default);
        Assert.Equal(1016, frame.Size.Width);

        await TapAt(w, 976, 34); // X no canto
        Assert.False(probe.Browsing);
        Assert.Equal([true, false], panel.FullscreenRequests);
        Assert.False(probe.Full);
    }

    [Fact]
    public async Task Lista_aberta_do_player_em_tela_cheia_fecha_e_continua_em_tela_cheia()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(1016, 592));
        var probe = new BrowseProbe(context) { Full = true };
        IWidgetInstance w = probe;
        await TapAt(w, 500, 300);
        Assert.True(probe.Browsing);
        await TapAt(w, 40, 34); // voltar
        Assert.False(probe.Browsing);
        Assert.Empty(panel.FullscreenRequests);
        Assert.True(probe.Full);
    }

    [Fact]
    public async Task Lista_aberta_num_toque_no_card_pequeno_entra_e_sai_da_tela_cheia()
    {
        var (context, panel) = FakePanel.Create(new PixelSize(198, 143));
        var probe = new BrowseProbe(context);
        IWidgetInstance w = probe;
        await TapAt(w, 50, 50);
        Assert.True(probe.Browsing);
        Assert.True(probe.Full);
        panel.Size = new PixelSize(1016, 592);
        await w.OnFullscreenChangedAsync(false, default); // saiu pelo painel: a lista some junto
        Assert.False(probe.Browsing);
    }

    [Fact]
    public void Letra_quebra_linha_longa_e_pagina()
    {
        var l = LyricsPageLayout.For(new PixelSize(1016, 592));
        var longLine = string.Join(" ", Enumerable.Repeat("palavra", 30));
        var lyrics = new LyricsResult("t|a", [new(null, "curta"), new(null, ""), new(null, longLine)], false, false, false);
        var lines = l.Lines(lyrics, new WidgetTheme());
        Assert.Equal("curta", lines[0]);
        Assert.True(lines.Count > 2); // a longa virou várias, a vazia saiu
        Assert.Equal(1, l.HitTest(200, 591, 1016));
        Assert.Equal(2, l.HitTest(800, 591, 1016));
        Assert.Equal(-1, l.HitTest((int)l.Close.X + 20, (int)l.Close.Y + 20, 1016));
    }
}

public class MoveAndSelectTests
{
    private static ListItem T(string id, int pos) => new(id, id, "", null, Kind: "track", Meta: new TrackMeta(new List<string> { "A" }, "Al", 1000, null, pos));


    // Posições reais com um "buraco" (arquivo local na posição 2, que não aparece).
    private static readonly List<ListItem> List = new() { T("a", 0), T("b", 1), T("c", 3), T("d", 4), T("e", 5) };

    [Fact]
    public void Mover_faz_a_mesma_conta_do_Spotify()
    {
        Check(4, 0, "dabce"); // d pro topo
        Check(3, 1, "acbde"); // c sobe acima de b (passa por cima do buraco)
        Check(1, 4, "acbde"); // b desce abaixo de c (antes da posição 3 + 1)
        Check(0, 6, "bcdea"); // a pro fim
        Check(3, 3, "abcde"); // no mesmo lugar: nada muda
    }

    private static void Check(int from, int before, string expected)
    {
        var moved = BrowseLogic.ApplyMove(List, from, before);
        var ids = "";
        var seen = new HashSet<int>();
        foreach (var item in moved)
        {
            ids += item.Id;
            Assert.True(seen.Add(item.Meta!.Position)); // posições não se repetem
        }
        Assert.Equal(expected, ids);
    }

    [Fact]
    public void Barra_de_selecao_troca_os_botoes_e_so_mostra_Tirar_na_playlist_sua()
    {
        var page = new ContextPage("Playlist", "P", null, null, null, 5, List);
        var st = new BrowseState("spotify:playlist:x", "P", null, page, null, Selected: new HashSet<string>(), Editable: false);
        var size = new OpenWigi.Sdk.PixelSize(1016, 592);
        var l = BrowseLayout.For(size, st, 5, false);
        Assert.False(l.SelectBar.Any(b => b.Hit == BrowseHit.SelRemove));
        var save = l.SelectBar.First(b => b.Hit == BrowseHit.SelSave).Rect;
        Assert.Equal(BrowseHit.SelSave, l.HitTest((int)(save.X + save.Width / 2), (int)(save.Y + save.Height / 2), st).Hit);
        // No lugar do botão verde não tem mais "tocar".
        Assert.NotEqual(BrowseHit.Play, l.HitTest((int)(l.Play.X + 10), (int)(l.Play.Y + 10), st).Hit);
        var cell = l.Cells[0];
        Assert.Equal(BrowseHit.Row, l.HitTest((int)(cell.X + cell.Width / 2), (int)(cell.Y + cell.Height / 2), st).Hit);

        var mine = st with { Editable = true };
        Assert.True(BrowseLayout.For(size, mine, 5, false).SelectBar.Any(b => b.Hit == BrowseHit.SelRemove));
        Assert.Equal(0, BrowseLayout.For(size, st with { Selected = null }, 5, false).SelectBar.Count);
    }

    [Fact]
    public void Salvar_varias_so_adiciona_o_que_foi_marcado()
    {
        var targets = new[] { new SaveTarget("p1", "Um", "", null), new SaveTarget("p2", "Dois", "", null) };
        var st = new SaveState(Guid.NewGuid(), "u1", "2 músicas", "", null, targets, new Dictionary<string, bool>(), new Dictionary<string, bool>(),
            Uris: new List<string> { "u1", "u2" });
        st = targets.Aggregate(st, (acc, t) => acc.WithHas(t.Id, false)).Toggle("p2");
        Assert.True(st.Many);
        var changes = st.Changes();
        Assert.Equal(1, changes.Count);
        Assert.Equal("p2", changes[0].Target.Id);
        Assert.True(changes[0].Add);
    }
}

public class QueueAndDevicesScreenTests
{
    private static ListItem Q(string id, string kind, int index, long ms = 180000) =>
        new("spotify:track:" + id, id, "", null, kind == "current", kind, index, null, new TrackMeta(new List<string> { "Art" }, "Al", ms, null, 0));

    private static readonly OpenWigi.Sdk.PixelSize Full = new(1016, 592);

    [Fact]
    public void Fila_mostra_a_atual_no_cabecalho_e_conta_as_proximas()
    {
        var items = new List<ListItem> { Q("h1", "history", -1), Q("h2", "history", -1), Q("agora", "current", -1), Q("n1", "queue", 0), Q("n2", "queue", 1) };
        var page = BrowseLogic.QueuePage(items, null);
        Assert.Equal("agora", page.Title);
        Assert.Equal("Art", page.Owner);
        Assert.Equal("2 próximas, 6 min · 2 já tocaram", BrowseLogic.Summary(page));
        Assert.Equal("Nada tocando agora", BrowseLogic.QueuePage(new List<ListItem>(), null).Title);
    }

    [Fact]
    public void Fila_e_aparelhos_nao_tem_ordenar_nem_filtrar()
    {
        var items = new List<ListItem> { Q("agora", "current", -1), Q("n1", "queue", 0) };
        var queue = new BrowseState(SpotifyInstanceBase.QueueUri, "Fila", null, BrowseLogic.QueuePage(items, null), null);
        var l = BrowseLayout.For(Full, queue, 2, true);
        Assert.True(l.Sort.IsEmpty);
        Assert.True(l.Filter.IsEmpty);
        Assert.False(l.View.IsEmpty);   // lista, compacta ou capas
        Assert.False(l.Shuffle.IsEmpty);
        Assert.True(BrowseLogic.IsSelectable(queue, items[1]));

        var devices = new List<ListItem> { new("d1", "iPhone", "Celular", null, true, "Smartphone"), new("d2", "PC", "Este PC", null, false, "local") };
        var dpage = BrowseLogic.DevicesPage(devices);
        Assert.Equal("iPhone", dpage.Title);
        Assert.Equal("Tocando em", dpage.Label);
        var dst = new BrowseState(SpotifyInstanceBase.DevicesUri, "Tocar em", null, dpage, null);
        var dl = BrowseLayout.For(Full, dst, 2, false);
        Assert.True(dl.Sort.IsEmpty && dl.Filter.IsEmpty && dl.View.IsEmpty && dl.Shuffle.IsEmpty);
        Assert.True(dl.Columns.IsEmpty);
        // Um toque perto do canto de cima à esquerda (onde um retângulo vazio "cresceria") não vira botão.
        Assert.Equal(BrowseHit.None, dl.HitTest(2, 2, dst).Hit);
        var row = dl.Cells[1];
        Assert.Equal(BrowseHit.Row, dl.HitTest((int)(row.X + row.Width / 2), (int)(row.Y + row.Height / 2), dst).Hit);
        Assert.False(BrowseLogic.IsTrack(dst, devices[0]));
    }

    [Fact]
    public void Telas_da_fila_e_aparelhos_desenham_sem_erro()
    {
        var items = new List<ListItem> { Q("h1", "history", -1), Q("agora", "current", -1), Q("n1", "queue", 0) };
        var queue = new BrowseState(SpotifyInstanceBase.QueueUri, "Fila", null, BrowseLogic.QueuePage(items, null), null);
        foreach (var mode in new[] { BrowseMode.List, BrowseMode.Compact, BrowseMode.Grid })
        {
            var frame = Renderer.RenderBrowse(Full, new OpenWigi.Sdk.WidgetTheme(), new BrowseFrame(queue with { Mode = mode }, "spotify:track:agora", true, false, false, BrowseHit.None, -1, null));
            Assert.Equal(1016, frame.Size.Width);
        }
        var devices = new BrowseState(SpotifyInstanceBase.DevicesUri, "Tocar em", null, BrowseLogic.DevicesPage(new List<ListItem>()), null);
        Assert.Equal(592, Renderer.RenderBrowse(Full, new OpenWigi.Sdk.WidgetTheme(), new BrowseFrame(devices, null, true, true, false, BrowseHit.None, -1, null)).Size.Height);
    }
}

public class ButtonThemeAndMuteTests
{
    private static int Gray(WidgetFrame f, int x, int y) => f.Pixels.Span[y * f.Stride + x * 4 + 1];
    private static int Red(WidgetFrame f, int x, int y) => f.Pixels.Span[y * f.Stride + x * 4 + 2];

    [Fact]
    public void Buttons_carry_the_Spotify_symbol_in_the_corner()
    {
        var size = new PixelSize(198, 143);
        var theme = new OpenWigi.Sdk.WidgetTheme();
        var frames = new List<WidgetFrame>
        {
            Renderer.RenderButton(size, theme, Glyph.Next, "Próxima", null, false),
            Renderer.RenderDeviceCard(size, theme, "Smartphone", "iPhone", true, false),
            Renderer.RenderQr(size, theme, null, "Jam", null, null),
        };
        foreach (var f in frames)
        {
            Assert.Equal(Renderer.Card.G, Gray(f, 2, 2)); // canto de cima à esquerda: só o fundo
            // Dentro do símbolo, acima da primeira onda: verde liso, escuro o bastante para não brigar com o texto.
            Assert.InRange(Gray(f, 194, 40), 90, 120);
            Assert.True(Gray(f, 194, 40) - Red(f, 194, 40) > 50);
        }
    }

    private static PlayerState Player(string type, bool local, int? volume) =>
        new("id", "PC", type, local, true, false, "off", volume, true, TimeSpan.Zero, DateTimeOffset.UtcNow, null, null);

    [Fact]
    public void Muting_in_the_Spotify_app_shows_muted_on_the_Dash()
    {
        var mixer = new VolumeState(0.16f, false);
        Assert.True(NowPlayingInstance.LocalVolume(mixer, Player("Computer", true, 0)).Muted);
        Assert.False(NowPlayingInstance.LocalVolume(mixer, Player("Computer", true, 35)).Muted);
        // A barra é a do app (50% no app = metade da barra), não o volume do Spotify no mixer do Windows.
        Assert.Equal(0.5f, NowPlayingInstance.LocalVolume(mixer, Player("Computer", true, 50)).Level);
        // Celular em 0 não é o Spotify deste PC: vale o mixer.
        Assert.False(NowPlayingInstance.LocalVolume(mixer, Player("Smartphone", false, 0)).Muted);
        Assert.Equal(0.16f, NowPlayingInstance.LocalVolume(mixer, Player("Smartphone", false, 0)).Level);
        Assert.Equal(mixer, NowPlayingInstance.LocalVolume(mixer, null));
        // Mudo do mixer continua valendo.
        Assert.True(NowPlayingInstance.LocalVolume(mixer with { Muted = true }, Player("Computer", true, 35)).Muted);
    }
}
