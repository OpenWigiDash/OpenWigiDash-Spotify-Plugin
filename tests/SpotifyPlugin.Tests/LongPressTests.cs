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
}
