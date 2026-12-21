using Microsoft.Extensions.Logging;
using OpenWigi.Sdk;
using SpotifyWidget;

[assembly: OpenWigiWidget(typeof(NowPlayingWidget))]
[assembly: OpenWigiWidget(typeof(PlayPauseWidget))]
[assembly: OpenWigiWidget(typeof(NextWidget))]
[assembly: OpenWigiWidget(typeof(PreviousWidget))]
[assembly: OpenWigiWidget(typeof(ShortcutWidget))]
[assembly: OpenWigiWidget(typeof(QrWidget))]
[assembly: OpenWigiWidget(typeof(ShuffleWidget))]
[assembly: OpenWigiWidget(typeof(LyricsWidget))]
[assembly: OpenWigiWidget(typeof(DevicesWidget))]
[assembly: OpenWigiPluginSettings(typeof(SpotifyPluginSettings))]

namespace SpotifyWidget;

/// <summary>Ficha e fábrica comuns. Cada widget é uma classe pequena por cima desta.</summary>
public abstract class SpotifyWidgetBase : IWidget
{
    private IWidgetHost? _host;

    public abstract WidgetManifest Manifest { get; }

    /// <summary>Tamanhos dos botões (Aleatório, Tocar, Próxima, Anterior, Aparelhos): em pé, deitado e quadrado.</summary>
    protected static readonly WidgetSize[] ButtonSizes =
    [
        WidgetSize.Mini, new(2, 1), new(1, 2), WidgetSize.Small, new(3, 2), new(2, 3), new(3, 3), WidgetSize.Wide,
        new(2, 4), new(3, 4), WidgetSize.Large, new(6, 2),
    ];

    protected static WidgetManifest CreateManifest(Guid id, string name, string description, params WidgetSize[] sizes) => new()
    {
        Id = id,
        Name = name,
        Version = new Version(1, 2, 0),
        Author = "Pedro + Claude",
        Description = description,
        SupportedSizes = sizes,
    };

    public ValueTask LoadAsync(IWidgetHost host, CancellationToken cancellationToken)
    {
        _host = host;
        MediaSession.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify");
        SpotifyAccount.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Conta");
        Lyrics.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Letra");
        ImageCache.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Capas");
        return ValueTask.CompletedTask;
    }

    protected WidgetTheme Theme => _host?.Theme ?? new WidgetTheme();

    public abstract ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken);

    public abstract ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken);
}

internal static class ManifestExtensions
{
    public static WidgetManifest WithFullscreen(this WidgetManifest m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        Version = m.Version,
        Author = m.Author,
        Description = m.Description,
        SupportedSizes = m.SupportedSizes,
        SupportsFullscreen = true,
    };
}

/// <summary>Instância que redesenha sempre que a música, a conta ou uma capa muda.</summary>
public abstract partial class SpotifyInstanceBase : IWidgetInstance
{
    private string? _toast;
    private DateTimeOffset _toastUntil;

    protected SpotifyInstanceBase(IWidgetContext context)
    {
        Context = context;
        Session.Changed += OnChanged;
        Account.Changed += OnOtherChanged;
        ImageCache.Shared.Changed += OnOtherChanged;
        Lyrics.Shared.Changed += OnLyricsChanged;
        _ = Session.EnsureStartedAsync();
    }

    protected IWidgetContext Context { get; }
    protected static MediaSession Session => MediaSession.Shared;
    protected static SpotifyAccount Account => SpotifyAccount.Shared;
    protected bool Asleep { get; private set; }

    /// <summary>Aviso curto no card (3 s).</summary>
    protected string? Toast => _toast is not null && Context.Host.Time.GetUtcNow() < _toastUntil ? _toast : null;

    protected void ShowToast(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        _toast = text;
        _toastUntil = Context.Host.Time.GetUtcNow() + TimeSpan.FromSeconds(3);
        Context.RequestRender();
        _ = Task.Delay(TimeSpan.FromSeconds(3.1)).ContinueWith(_ => Context.RequestRender(), TaskScheduler.Default);
    }

    /// <summary>Sem conta: abre a página do plugin no Manager e avisa no card.</summary>
    protected async Task<bool> RequireAccountAsync()
    {
        if (Account.Connected && !Account.NeedsReconnect)
            return true;
        // Conectada numa versão antiga: falta permissão (repetir, aleatório, fila...). Só conectando de novo.
        bool opened;
        try
        {
            opened = await Context.OpenPluginSettingsAsync(Context.Stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            opened = false;
        }
        ShowToast(Account.Connected
            ? (opened ? "No Manager do PC, clique em Conectar de novo" : "Conecte de novo na página do plugin")
            : (opened ? "Abri a conexão do Spotify no Manager do PC" : "Conecte o Spotify na página do plugin"));
        return false;
    }

    protected virtual void OnChanged()
    {
        if (!Asleep)
            Context.RequestRender();
    }

    private void OnLyricsChanged()
    {
        if (_lyricsPage is not null)
            OnOtherChanged();
    }

    private void OnOtherChanged()
    {
        if (!Asleep)
            Context.RequestRender();
    }

    public abstract ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken);

    public abstract ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken);

    // ------------------------------------------------------------------ Toque longo: menu de ações

    private ActionSheetState? _sheet;
    private bool _sheetMadeFullscreen;
    private int _sheetPressed = -2;
    private int _sheetDownIndex = -2;
    private DateTimeOffset _sheetTouchedAt;
    private float _hold;          // 0..1 enquanto o dedo segura (o anel)
    private bool _swallowTap;     // o toque que abriu o menu não vale como toque no widget

    /// <summary>Ações do toque longo agora; <c>null</c> = este widget (ou o estado atual) não tem menu.</summary>
    protected virtual IReadOnlyList<SheetAction>? LongPressActions() => null;

    /// <summary>
    /// Ações que continuam em tela cheia (letra, fila, lista da playlist...): a tela cheia do menu passa direto para
    /// a ação, sem sair e entrar de novo (o aviso atrasado de "saiu da tela cheia" fechava a tela da ação).
    /// </summary>
    protected virtual bool SheetStaysFullscreen(string key) => false;

    /// <summary>Conta conectada e com todas as permissões (sem ela a ação só avisa, e a tela cheia não fica).</summary>
    protected static bool HasAccount => Account.Connected && !Account.NeedsReconnect;

    /// <summary>Faz a ação escolhida (o menu já fechou). Devolve o aviso para o card.</summary>
    protected virtual Task<string?> RunSheetActionAsync(string key) => CommonActionAsync(key);

    /// <summary>Capa, título e subtítulo no alto do menu: a música tocando.</summary>
    protected virtual ActionSheetState SheetHeader(IReadOnlyList<SheetAction> actions)
    {
        if (Account.Track is { } t)
            return new ActionSheetState(t.Title, t.Artists, t.ImageUrl, null, actions);
        var np = Session.Current;
        return np.HasSession
            ? new ActionSheetState(np.Title, np.Artist, null, np.Art, actions)
            : new ActionSheetState("Spotify", "Nada tocando agora", null, null, actions);
    }

    /// <summary>Ações que vários widgets usam.</summary>
    protected async Task<string?> CommonActionAsync(string key)
    {
        switch (key)
        {
            case "playpause":
                if (Account.Connected && Account.Player is { IsLocal: false })
                    return await Account.PlayPauseAsync().ConfigureAwait(false);
                await Session.TogglePlayPauseAsync().ConfigureAwait(false);
                return null;
            case "openpc":
                return OpenUri("spotify:") ? "Abri o Spotify no PC" : "Não deu para abrir o Spotify";
        }
        if (!await RequireAccountAsync().ConfigureAwait(false))
            return null;
        return key switch
        {
            "like" => await Account.ToggleLikeAsync().ConfigureAwait(false),
            "shuffle" => await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false),
            "repeat" => await Account.CycleRepeatAsync().ConfigureAwait(false),
            "repeat:off" or "repeat:context" or "repeat:track" => await Account.SetRepeatAsync(key[7..]).ConfigureAwait(false),
            _ => null,
        };
    }

    protected static bool OpenUri(string uri)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    protected static SheetAction LikeAction() => Account.Track?.Liked == true
        ? new SheetAction("like", "Curtida", Glyph.HeartFilled, true, "Toque para tirar das Curtidas")
        : new SheetAction("like", "Curtir", Glyph.Heart, false, "Salvar nas Músicas Curtidas");

    protected static SheetAction ShuffleAction() => new("shuffle", "Aleatório", Glyph.Shuffle, Account.Player?.Shuffle == true,
        Account.Player?.Shuffle == true ? "Ligado" : "Desligado");

    protected static SheetAction RepeatAction() => Account.Player?.Repeat switch
    {
        "track" => new SheetAction("repeat", "Repetir", Glyph.RepeatOne, true, "Esta música"),
        "context" => new SheetAction("repeat", "Repetir", Glyph.Repeat, true, "Tudo"),
        _ => new SheetAction("repeat", "Repetir", Glyph.Repeat, false, "Desligado"),
    };

    protected static SheetAction PlayPauseAction() => Session.Current.IsPlaying || Account.Player?.IsPlaying == true
        ? new SheetAction("playpause", "Pausar", Glyph.Pause)
        : new SheetAction("playpause", "Tocar", Glyph.Play);

    async ValueTask<WidgetFrame> IWidgetInstance.RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        if (_save is { } save)
            return Renderer.RenderSave(Context.PixelSize, Context.Theme, new SaveFrame(save, _saveHit, _saveArg, Toast));
        if (_lyricsPage is { } lyrics)
            return RenderLyricsLayer(lyrics);
        if (_sheet is { } sheet)
            return Renderer.RenderActionSheet(Context.PixelSize, Context.Theme, sheet, _sheetPressed, Toast);
        if (_browse is { } browse)
            return RenderBrowseLayer(browse);
        var frame = await RenderAsync(reason, cancellationToken).ConfigureAwait(false);
        return _hold > 0.2f ? Renderer.WithHoldRing(frame, (_hold - 0.2f) / 0.8f) : frame;
    }

    async ValueTask IWidgetInstance.OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        // Mexeram no painel: confere a conta agora (entre um toque e outro ela é lida bem devagar, para poupar a cota).
        if (touch.Kind == TouchKind.PressStarted)
            _ = Account.PollAsync(minAge: TimeSpan.FromSeconds(3));
        if (_save is not null)
        {
            await OnSaveTouchAsync(touch).ConfigureAwait(false);
            return;
        }
        if (_lyricsPage is not null)
        {
            OnLyricsTouch(touch);
            return;
        }
        if (_sheet is not null)
        {
            await OnSheetTouchAsync(touch, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (_browse is not null)
        {
            await OnBrowseTouchAsync(touch).ConfigureAwait(false);
            return;
        }
        if (LongPressActions() is { Count: > 0 } actions)
        {
            switch (touch.Kind)
            {
                case TouchKind.PressStarted:
                    _swallowTap = false;
                    _hold = 0;
                    break;
                case TouchKind.PressProgress:
                    _hold = (float)touch.Progress;
                    if (_hold > 0.2f)
                        Context.RequestRender();
                    break;
                case TouchKind.PressEnded:
                    if (_hold > 0)
                    {
                        _hold = 0;
                        Context.RequestRender();
                    }
                    break;
                case TouchKind.LongPress:
                    _hold = 0;
                    _swallowTap = true;
                    // Solta o "apertado" do widget agora, ainda no tamanho pequeno (em tela cheia a posição seria outra).
                    await OnTouchAsync(new TouchEvent { Kind = TouchKind.PressEnded, X = touch.X, Y = touch.Y }, cancellationToken).ConfigureAwait(false);
                    await OpenSheetAsync(actions).ConfigureAwait(false);
                    return;
                case TouchKind.Tap when _swallowTap:
                    _swallowTap = false;
                    return;
            }
        }
        await OnTouchAsync(touch, cancellationToken).ConfigureAwait(false);
    }

    async ValueTask IWidgetInstance.OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        if ((_sheet is not null && _sheetRun is null) || _sheetOwnsFullscreen)
        {
            // A tela cheia é do menu: o widget por baixo continua achando que está pequeno.
            if (!fullscreen)
            {
                _sheet = null;
                _sheetMadeFullscreen = false;
                _sheetOwnsFullscreen = false;
            }
            Context.RequestRender();
            return;
        }
        if (!fullscreen && LayerOpen)
        {
            // Saiu da tela cheia: menu da lista, "Salvar em" e letra só existem lá.
            var closed = _saveClosed;
            ClearLayers();
            if (closed is not null)
                await closed().ConfigureAwait(false);
        }
        await OnFullscreenChangedAsync(fullscreen, cancellationToken).ConfigureAwait(false);
        Context.RequestRender();
    }

    private bool _sheetOwnsFullscreen;

    private async Task OpenSheetAsync(IReadOnlyList<SheetAction> actions)
    {
        _sheet = SheetHeader(actions);
        _sheetRun = null;
        _sheetPressed = -2;
        _sheetTouchedAt = Context.Host.Time.GetUtcNow();
        Context.RequestRender();
        _sheetOwnsFullscreen = true;
        _sheetMadeFullscreen = await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false);
        if (!_sheetMadeFullscreen)
            _sheetOwnsFullscreen = false;
        Context.RequestRender();
        _ = AutoCloseAsync(++_sheetGeneration);
    }

    /// <summary>Sem toque por 12 s, o menu fecha sozinho (o painel fica na parede, ninguém vai fechar).</summary>
    private async Task AutoCloseAsync(int generation)
    {
        try
        {
            while (_sheet is not null && generation == _sheetGeneration)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), Context.Host.Time, Context.Stopping).ConfigureAwait(false);
                if (_sheet is not null && generation == _sheetGeneration && Context.Host.Time.GetUtcNow() - _sheetTouchedAt > TimeSpan.FromSeconds(12))
                {
                    await CloseSheetAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CloseSheetAsync()
    {
        _sheet = null;
        _sheetRun = null;
        _sheetPressed = -2;
        if (_sheetMadeFullscreen)
        {
            _sheetMadeFullscreen = false;
            await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false);
        }
        _sheetOwnsFullscreen = false;
        Context.RequestRender();
    }

    /// <summary>Fecha o menu deixando a tela cheia para a ação: o widget passa a saber que está em tela cheia.</summary>
    private async Task HandOverFullscreenAsync()
    {
        _sheet = null;
        _sheetPressed = -2;
        var had = _sheetMadeFullscreen;
        _sheetMadeFullscreen = false;
        _sheetOwnsFullscreen = false;
        if (had)
            await OnFullscreenChangedAsync(true, Context.Stopping).ConfigureAwait(false);
        Context.RequestRender();
    }

    /// <summary>A ação começou com a tela cheia que veio do menu (para voltar ao tamanho pequeno ao fechar).</summary>
    protected bool FromSheet { get; private set; }

    private async Task OnSheetTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        var sheet = _sheet!;
        var layout = ActionSheetLayout.For(Context.PixelSize, sheet.Actions.Count);
        var hit = layout.HitTest(touch.X, touch.Y);
        _sheetTouchedAt = Context.Host.Time.GetUtcNow();
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _swallowTap = false;
                (_sheetPressed, _sheetDownIndex) = (hit, hit);
                Context.RequestRender();
                return;
            case TouchKind.PressEnded:
                _sheetPressed = -2;
                Context.RequestRender();
                return;
            case TouchKind.Tap when _swallowTap:
                _swallowTap = false; // o toque longo que abriu o menu
                return;
            case TouchKind.Tap when hit == -1:
                await CloseSheetAsync().ConfigureAwait(false);
                return;
            case TouchKind.Tap when hit >= 0 && hit == _sheetDownIndex && _sheetRun is { } run:
                // Menu de um item da lista: fecha e a ação roda (a lista continua por baixo).
                var itemKey = sheet.Actions[hit].Key;
                await CloseSheetAsync().ConfigureAwait(false);
                try
                {
                    ShowToast(await run(itemKey).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogLayerError(ex);
                    ShowToast("Não deu certo, tente de novo");
                }
                return;
            case TouchKind.Tap when hit >= 0 && hit == _sheetDownIndex:
                var key = sheet.Actions[hit].Key;
                // Fecha antes de agir: toque duplo não repete a ação.
                var stays = SheetStaysFullscreen(key) && _sheetMadeFullscreen;
                if (stays)
                    await HandOverFullscreenAsync().ConfigureAwait(false);
                else
                    await CloseSheetAsync().ConfigureAwait(false);
                try
                {
                    FromSheet = stays;
                    ShowToast(await RunSheetActionAsync(key).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Session.Logger?.LogDebug(ex, "Ação do menu falhou.");
                    ShowToast("Não deu certo, tente de novo");
                }
                finally
                {
                    FromSheet = false;
                }
                return;
        }
    }

    public ValueTask OnSleepAsync(CancellationToken cancellationToken)
    {
        Asleep = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask OnWakeAsync(CancellationToken cancellationToken)
    {
        Asleep = false;
        _ = Account.PollAsync();
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Tela de configurações do widget no Manager; <c>null</c> = sem configurações.</summary>
    public virtual Type? SettingsComponent => null;

    public virtual ValueTask DisposeAsync()
    {
        Session.Changed -= OnChanged;
        Account.Changed -= OnOtherChanged;
        ImageCache.Shared.Changed -= OnOtherChanged;
        Lyrics.Shared.Changed -= OnLyricsChanged;
        return ValueTask.CompletedTask;
    }

    /// <summary>A cada <paramref name="period"/>: confere o player na conta e chama <paramref name="onTick"/>.</summary>
    protected async Task LoopAsync(TimeSpan period, Func<Task> onTick)
    {
        try
        {
            while (!Context.Stopping.IsCancellationRequested)
            {
                if (!Asleep)
                {
                    _ = Account.PollAsync();
                    try
                    {
                        await onTick().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Um erro numa volta não pode parar o widget para sempre.
                        Session.Logger?.LogDebug(ex, "Erro numa volta do widget.");
                    }
                }
                await Task.Delay(period, Context.Host.Time, Context.Stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Session.Logger?.LogWarning(ex, "Laço do widget parou.");
        }
    }
}

// ---------------------------------------------------------------------- Tocando agora

public sealed class NowPlayingWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("5b0f1d3e-7a42-4c8e-9f61-2d8e4b7c1a90"),
        "Spotify: Tocando agora",
        "Player do Spotify: capa, música, progresso, aleatório, anterior, tocar/pausar, próxima, repetir e volume. " +
        "No alto: curtir, adicionar em playlist, letra sincronizada, fila, trocar o aparelho que toca e tela cheia. " +
        "Mostra e controla também o que toca no celular ou em outro aparelho. Curtir, playlist, fila, aparelhos, " +
        "aleatório e repetir pedem a conta (Premium) conectada na página do plugin.",
        WidgetSize.Small, new WidgetSize(2, 3), new WidgetSize(3, 3), WidgetSize.Wide, new WidgetSize(6, 2), new WidgetSize(3, 4), WidgetSize.Large, new WidgetSize(6, 3), new WidgetSize(6, 4), new WidgetSize(8, 4), new WidgetSize(10, 4),
        new WidgetSize(3, 6), new WidgetSize(4, 6), new WidgetSize(6, 6), new WidgetSize(8, 6), new WidgetSize(10, 6), new WidgetSize(3, 8), new WidgetSize(4, 8), new WidgetSize(6, 8), new WidgetSize(10, 8)).WithFullscreen();

    private static readonly NowPlaying Sample = new(true, true, "Nome da música", "Artista", false,
        TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(214), DateTimeOffset.MinValue, null, "Álbum");

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderNowPlaying(pixelSize, Theme, new PlayerView(Sample, DateTimeOffset.UtcNow,
            new VolumeState(0.42f, false), Hit.None, false, null, false, true, false, null, true, "context")));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new NowPlayingInstance(context));
}

public sealed class NowPlayingInstance : SpotifyInstanceBase
{
    private Hit _pressed;
    private bool _showLyrics;
    private bool _fullscreen;
    private bool _overlayMadeFullscreen;
    private int _volumeBeforeMute = 50;

    public NowPlayingInstance(IWidgetContext context) : base(context)
    {
        Lyrics.Shared.Changed += OnLyricsChanged;
        _ = LoopAsync(TimeSpan.FromMilliseconds(250), TickAsync);
    }

    private void OnLyricsChanged()
    {
        if (!Asleep && _showLyrics)
            Context.RequestRender();
    }

    private (string, string, bool)? _localKey;

    protected override void OnChanged()
    {
        base.OnChanged();
        // Música trocou ou pausou no PC: confere na conta (curtida etc.). Só nessas horas: o Windows avisa também a cada
        // segundo que a música anda, e ler a conta em todos esses avisos gastava a cota diária da API.
        var np = Session.Current;
        var key = (np.Title, np.Artist, np.IsPlaying);
        if (_localKey == key)
            return;
        _localKey = key;
        _ = Account.PollAsync(minAge: TimeSpan.FromSeconds(1));
    }

    private DateTimeOffset _lastVolume;
    private int? _lastAppVolume;

    /// <summary>
    /// Anda a barra enquanto toca e confere o volume do Spotify (que pode mudar no próprio Spotify ou no mixer).
    /// Com a letra aberta atualiza 4x por segundo, para a linha trocar no tempo certo.
    /// </summary>
    private async Task TickAsync()
    {
        var now = Context.Host.Time.GetUtcNow();
        var render = false;
        // Lê a conta no ritmo normal (a barra anda sozinha entre as leituras). Antes eram 1,5 s, o dia todo com o painel
        // ligado: mais de 50 mil pedidos por dia, e o Spotify corta o app ao passar da cota.
        _ = Account.PollAsync();
        // Guarda o volume do app enquanto não está mudo, para o toque no alto-falante voltar a ele.
        if (Account.Player is { VolumePercent: int appVolume } p && IsThisPc(p))
        {
            if (appVolume > 0)
                _volumeBeforeMute = appVolume;
            // O som voltou pelo app (saiu do 0): se o mixer do Windows estava mudo, solta também, senão o app
            // mostra som e nada sai.
            if (_lastAppVolume == 0 && appVolume > 0 && SpotifyVolume.Current.Muted)
            {
                await Task.Run(SpotifyVolume.ToggleMute).ConfigureAwait(false);
                render = true;
            }
            _lastAppVolume = appVolume;
        }
        if (now - _lastVolume >= TimeSpan.FromSeconds(1))
        {
            _lastVolume = now;
            render |= await Task.Run(() => SpotifyVolume.Refresh(TimeSpan.FromMilliseconds(900))).ConfigureAwait(false);
            render |= Current(now).np is { IsPlaying: true, Duration.Ticks: > 0 };
        }
        if (_showLyrics && !BrowseOpen && Current(now).np.IsPlaying)
            render = true;
        if (render)
            Context.RequestRender();
    }

    /// <summary>
    /// O que mostrar: a sessão de mídia do Windows (Spotify deste PC) ou, se a conta diz que toca em outro aparelho
    /// (celular, caixa, TV), o que a API do Spotify conta.
    /// </summary>
    public static (NowPlaying np, PlayerState? remote) Current(DateTimeOffset now)
    {
        var local = Session.Current;
        var player = Account.Player;
        if (player?.Track is not { } track)
            return (local, null);
        var sameAsPc = player.DeviceType == "Computer" && local.HasSession && local.Title == track.Title;
        // "Este PC" sem o Spotify tocando neste usuário do Windows: é o Spotify de outro usuário do mesmo PC
        // (mesma conta). Aí vale o que a conta diz, como se fosse outro aparelho.
        if ((player.IsLocal && local.HasSession && (local.Title == track.Title || local.IsPlaying)) || sameAsPc)
            return (local, null);
        if (local.HasSession && local.IsPlaying && !player.IsPlaying)
            return (local, null); // o PC toca e o outro aparelho está parado
        var art = ImageCache.Shared.TryGet(track.ImageUrl);
        var np = new NowPlaying(true, true, track.Title, track.Artists, player.IsPlaying, player.Progress, track.Duration,
            player.ReadAt, art?.Image, track.Album, art?.Tint);
        return (np, player);
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var now = Context.Host.Time.GetUtcNow();
        var (np, remote) = Current(now);
        var lyrics = _showLyrics && np.HasSession ? Lyrics.Shared.For(np) : null;
        var player = Account.Player;
        var volume = remote is null
            ? LocalVolume(SpotifyVolume.Current, player)
            : new VolumeState(remote.SupportsVolume && remote.VolumePercent is { } v ? v / 100f : null, false);
        var view = new PlayerView(np, now, volume, _pressed, _showLyrics, lyrics, Account.Track?.Liked, Account.Connected, _fullscreen,
            Toast, player?.Shuffle, player?.Repeat, remote?.DeviceName);
        return ValueTask.FromResult(Renderer.RenderNowPlaying(Context.PixelSize, Context.Theme, view));
    }

    private bool _lyricsFromSheet;

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        if (!fullscreen)
        {
            if (_lyricsFromSheet)
                _showLyrics = false;
            _lyricsFromSheet = false;
            _overlayMadeFullscreen = false;
        }
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        // O aparelho só conta onde o dedo encostou (PressStarted) e onde saiu (PressEnded, com a posição de saída;
        // num arraste longo, a posição de quando ele virou swipe). As barras usam esse ponto de saída: toque ou
        // arraste, o valor vai para onde o dedo soltou. Deslizar não faz nada sozinho: só os botões agem.
        var layout = PlayerLayout.For(Context.PixelSize);
        // No 3x4 a capa abre a tela cheia, mas só quando ela aparece: sem a letra aberta e com algo tocando.
        var artExpands = layout.Compact && !_showLyrics && (Session.Current.HasSession || IsRemote);
        var hit = layout.HitTest(touch.X, touch.Y, artExpands);
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = hit;
                if (hit != Hit.None)
                    Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                var started = _pressed;
                if (_pressed != Hit.None)
                {
                    _pressed = Hit.None;
                    Context.RequestRender();
                }
                if (started == Hit.Seek)
                    await SeekAsync(PlayerLayout.Fraction(layout.Seek, touch.X)).ConfigureAwait(false);
                else if (started == Hit.VolumeBar)
                    await SetVolumeAsync(PlayerLayout.Fraction(layout.VolumeBar, touch.X)).ConfigureAwait(false);
                break;
            case TouchKind.Tap:
                await TapAsync(hit, layout).ConfigureAwait(false);
                break;
        }
    }

    private bool IsRemote => Current(Context.Host.Time.GetUtcNow()).remote is not null;

    private async Task TapAsync(Hit hit, PlayerLayout layout)
    {
        var remote = IsRemote;
        switch (hit)
        {
            case Hit.Play:
                if (remote)
                    ShowToast(await Account.PlayPauseAsync().ConfigureAwait(false));
                else
                    await Session.TogglePlayPauseAsync().ConfigureAwait(false);
                break;
            case Hit.Prev:
                if (remote)
                    ShowToast(await Account.PreviousAsync().ConfigureAwait(false));
                else
                    await Session.PreviousAsync().ConfigureAwait(false);
                break;
            case Hit.Next:
                if (remote)
                    ShowToast(await Account.NextAsync().ConfigureAwait(false));
                else
                    await Session.NextAsync().ConfigureAwait(false);
                break;
            case Hit.VolumeIcon:
                await ToggleMuteAsync(remote).ConfigureAwait(false);
                break;
            case Hit.Shuffle when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false));
                break;
            case Hit.Repeat when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.CycleRepeatAsync().ConfigureAwait(false));
                break;
            case Hit.Like when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.ToggleLikeAsync().ConfigureAwait(false));
                break;
            case Hit.Add when await RequireAccountAsync().ConfigureAwait(false):
                if (Account.Track is null)
                    ShowToast("Não achei a música no Spotify");
                else
                    await OpenSaveAsync(Account.Track).ConfigureAwait(false);
                break;
            case Hit.Queue when await RequireAccountAsync().ConfigureAwait(false):
                await OpenQueueAsync(_fullscreen).ConfigureAwait(false);
                break;
            case Hit.Devices when await RequireAccountAsync().ConfigureAwait(false):
                await OpenDevicesAsync(_fullscreen).ConfigureAwait(false);
                break;
            case Hit.Lyrics:
                _showLyrics = !_showLyrics;
                Context.RequestRender();
                break;
            case Hit.Expand:
                await ToggleFullscreenAsync().ConfigureAwait(false);
                break;
            case Hit.None when !Session.Current.HasSession && !remote || !layout.Full:
                // Sem nada tocando ou no 2x2: o card inteiro é o botão de tocar/pausar.
                if (remote)
                    ShowToast(await Account.PlayPauseAsync().ConfigureAwait(false));
                else
                    await Session.TogglePlayPauseAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task SeekAsync(float fraction)
    {
        var (np, remote) = Current(Context.Host.Time.GetUtcNow());
        if (np.Duration <= TimeSpan.Zero)
            return;
        if (remote is not null)
            ShowToast(await Account.SeekAsync(np.Duration * fraction).ConfigureAwait(false));
        else
            await Session.SeekAsync(np.Duration * fraction).ConfigureAwait(false);
    }

    private async Task SetVolumeAsync(float fraction)
    {
        if (IsRemote)
        {
            ShowToast(await Account.SetVolumeAsync((int)Math.Round(fraction * 100)).ConfigureAwait(false));
            return;
        }
        if (AppVolumeByAccount(Account.Player))
        {
            // A barra é a mesma do app: muda o volume do app pela conta. Se o mixer do Windows estava mudo, solta,
            // senão a barra anda e nada sai.
            var percent = (int)Math.Round(fraction * 100);
            ShowToast(await Account.SetVolumeAsync(percent).ConfigureAwait(false));
            if (percent > 0 && SpotifyVolume.Current.Muted)
                await Task.Run(SpotifyVolume.ToggleMute).ConfigureAwait(false);
            Context.RequestRender();
            return;
        }
        await Task.Run(() => SpotifyVolume.SetLevel(MathF.Round(fraction * 100) / 100)).ConfigureAwait(false);
        Context.RequestRender();
    }

    /// <summary>
    /// Volume do Spotify deste PC como o app mostra. O app tem um volume próprio (a barra dele), separado do volume do
    /// Spotify no mixer do Windows; a conta conta o do app em <c>volume_percent</c>. Com a conta vendo este PC, a barra
    /// do Dash é a do app (em 0 = mudo, como o alto-falante do app), e o mudo do mixer também aparece como mudo. Sem a
    /// conta, vale o mixer.
    /// </summary>
    public static VolumeState LocalVolume(VolumeState mixer, PlayerState? player) =>
        AppVolumeByAccount(player) && player!.VolumePercent is int app
            ? new VolumeState(app / 100f, app == 0 || mixer.Muted)
            : mixer;

    /// <summary>O Spotify deste PC está com o volume do app em 0 (mudo pelo próprio app).</summary>
    public static bool AppMuted(PlayerState? player) => AppVolumeByAccount(player) && player!.VolumePercent == 0;

    /// <summary>
    /// O volume deste PC vai pela conta (o mesmo da barra do app)? Só se a conta vê este PC e o Spotify não mandou
    /// esperar: com a API bloqueada (cota do dia) a barra e o mudo passam para o mixer do Windows, que sempre funciona.
    /// </summary>
    private static bool AppVolumeByAccount(PlayerState? player) => IsThisPc(player) && SpotifyAccount.Shared.BlockedUntil is null;

    /// <summary>A conta vê o Spotify deste PC e deixa mudar o volume dele.</summary>
    public static bool IsThisPc(PlayerState? player) =>
        player is { SupportsVolume: true } && (player.IsLocal || player.DeviceType == "Computer");

    private async Task ToggleMuteAsync(bool remote)
    {
        if (!remote)
        {
            var player = Account.Player;
            if (!AppVolumeByAccount(player))
            {
                // Sem conta (ou a conta não vê este PC, ou está bloqueada): só o mixer do Windows.
                await Task.Run(SpotifyVolume.ToggleMute).ConfigureAwait(false);
                Context.RequestRender();
                return;
            }
            // Com a conta, o mudo é o mesmo do alto-falante do app (volume do app em 0). Assim o app mostra mudo
            // junto, e ligar o som no app solta o Dash também. O mudo do mixer ficava preso: o app voltava o
            // volume dele, mas o Windows continuava mudo.
            if (AppMuted(player) || SpotifyVolume.Current.Muted)
            {
                if (AppMuted(player))
                    ShowToast(await Account.SetVolumeAsync(_volumeBeforeMute > 0 ? _volumeBeforeMute : 50).ConfigureAwait(false));
                if (SpotifyVolume.Current.Muted)
                    await Task.Run(SpotifyVolume.ToggleMute).ConfigureAwait(false);
            }
            else
            {
                if (player!.VolumePercent is int before and > 0)
                    _volumeBeforeMute = before;
                ShowToast(await Account.SetVolumeAsync(0).ConfigureAwait(false));
            }
            Context.RequestRender();
            return;
        }
        var current = Account.Player?.VolumePercent ?? 0;
        if (current > 0)
            _volumeBeforeMute = current;
        ShowToast(await Account.SetVolumeAsync(current > 0 ? 0 : _volumeBeforeMute).ConfigureAwait(false));
    }

    private async Task ToggleFullscreenAsync()
    {
        var want = !_fullscreen;
        if (await Context.RequestFullscreenAsync(want, Context.Stopping).ConfigureAwait(false))
            _fullscreen = want;
        else if (want)
            ShowToast("O WigiDash não liberou a tela cheia agora");
        Context.RequestRender();
    }

    // ------------------------------------------------------------------ Salvar em

    private async Task OpenSaveAsync(TrackInfo track)
    {
        if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
        {
            _fullscreen = true;
            _overlayMadeFullscreen = true;
        }
        await OpenSavePanelAsync(track, async () =>
        {
            // Abriu a tela cheia só para o "Salvar em": volta ao card.
            if (_overlayMadeFullscreen)
            {
                _overlayMadeFullscreen = false;
                if (await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
                    _fullscreen = false;
            }
        }).ConfigureAwait(false);
    }

    public override ValueTask DisposeAsync()
    {
        Lyrics.Shared.Changed -= OnLyricsChanged;
        return base.DisposeAsync();
    }

    // ------------------------------------------------------------------ Toque longo (tamanho pequeno)

    protected override IReadOnlyList<SheetAction>? LongPressActions()
    {
        if (BrowseOpen || _fullscreen || PlayerLayout.For(Context.PixelSize).Full)
            return null;
        return
        [
            LikeAction(),
            new SheetAction("save", "Salvar em", Glyph.Plus, false, "Playlists e Curtidas"),
            new SheetAction("queue", "Fila", Glyph.Queue, false, "Próximas músicas"),
            new SheetAction("devices", "Tocar em", Glyph.Devices, false, Account.Player?.DeviceName ?? "Escolher o aparelho"),
            ShuffleAction(),
            RepeatAction(),
            new SheetAction("lyrics", "Letra", Glyph.Lyrics, false, "Em tela cheia"),
            new SheetAction("expand", "Abrir o player", Glyph.Expand, false, "Em tela cheia"),
        ];
    }

    protected override bool SheetStaysFullscreen(string key) => key switch
    {
        "lyrics" or "expand" => true,
        "save" => HasAccount && Account.Track is not null,
        "queue" or "devices" => HasAccount,
        _ => false,
    };

    protected override async Task<string?> RunSheetActionAsync(string key)
    {
        switch (key)
        {
            case "save":
                if (!await RequireAccountAsync().ConfigureAwait(false))
                    return null;
                if (Account.Track is not { } track)
                    return "Não achei a música no Spotify";
                // Fechar o "Salvar em" volta para o card pequeno, como quem abriu pelo menu espera.
                _overlayMadeFullscreen = FromSheet;
                await OpenSaveAsync(track).ConfigureAwait(false);
                return null;
            case "queue":
                if (!await RequireAccountAsync().ConfigureAwait(false))
                    return null;
                await OpenQueueAsync(_fullscreen).ConfigureAwait(false);
                return null;
            case "devices":
                if (!await RequireAccountAsync().ConfigureAwait(false))
                    return null;
                await OpenDevicesAsync(_fullscreen).ConfigureAwait(false);
                return null;
            case "lyrics":
                // Player em tela cheia com a letra; minimizar (botão do canto) volta ao card sem a letra.
                _showLyrics = true;
                _lyricsFromSheet = true;
                if (!_fullscreen)
                    await ToggleFullscreenAsync().ConfigureAwait(false);
                Context.RequestRender();
                return null;
            case "expand":
                _showLyrics = false;
                if (!_fullscreen)
                    await ToggleFullscreenAsync().ConfigureAwait(false);
                Context.RequestRender();
                return null;
        }
        return await CommonActionAsync(key).ConfigureAwait(false);
    }
}

// ---------------------------------------------------------------------- Atalho fixo

/// <summary>O que o atalho toca. Guardado nas configurações da instância.</summary>
public sealed record ShortcutOptions
{
    public string? Uri { get; init; }
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? ImageUrl { get; init; }
    public bool Shuffle { get; init; }

    /// <summary>Como a tela da playlist/álbum mostra as músicas (List, Compact, Grid).</summary>
    public string? View { get; init; }

    /// <summary>Como a tela do artista mostra os lançamentos.</summary>
    public string? ArtistView { get; init; }
}

public sealed class ShortcutWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("c61e2f8a-4b7d-4e93-a5c0-8d2f1b6e9a37"),
        "Spotify: Atalho",
        "Botão fixo com a capa de uma playlist, artista, álbum ou música. O botão verde toca (de novo pausa); no resto " +
        "do card abre a lista para escolher a música, ou os álbuns e playlists do artista. Escolha nas configurações do " +
        "widget. Precisa da conta Premium conectada.",
        WidgetSize.Mini, new WidgetSize(2, 1), WidgetSize.Small, new WidgetSize(3, 2), new WidgetSize(2, 3), new WidgetSize(3, 3), WidgetSize.Wide, new WidgetSize(2, 4), new WidgetSize(3, 4), WidgetSize.Large, new WidgetSize(6, 2),
        new WidgetSize(6, 3), new WidgetSize(6, 4), new WidgetSize(4, 6), new WidgetSize(8, 4), new WidgetSize(10, 4)).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderShortcut(pixelSize, Theme, "Minha playlist", "Playlist", null, false, false, false, null));

    public override async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = new ShortcutInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        return instance;
    }
}

public sealed class ShortcutInstance : SpotifyInstanceBase
{
    private const string Key = "shortcut";
    private bool _pressed;
    private bool _fullscreen;

    // A cada volta pré-carrega a lista do atalho (só a primeira vez: depois já está guardada), para o toque abrir na hora.
    public ShortcutInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(5), () => Options.Uri is { } uri && CanBrowse(uri)
            ? Account.PrefetchAsync(uri, Options.Title, Options.ImageUrl, Context.Stopping)
            : Task.CompletedTask);

    public ShortcutOptions Options { get; private set; } = new();

    public override Type? SettingsComponent => typeof(ShortcutSettings);

    public SpotifyAccount SharedAccount => Account;

    internal async Task LoadAsync(CancellationToken ct) =>
        Options = await Context.Settings.GetJsonAsync(Key, new ShortcutOptions(), ct).ConfigureAwait(false) ?? new();

    public async Task SaveAsync(ShortcutOptions options)
    {
        Options = options;
        await Context.Settings.SetJsonAsync(Key, options).ConfigureAwait(false);
        Context.RequestRender();
    }

    private bool PlayingThis => Options.Uri is { } uri && IsPlayingContext(uri);

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var o = Options;
        var image = ImageCache.Shared.Get(o.ImageUrl);
        var playing = PlayingThis;
        return ValueTask.FromResult(Renderer.RenderShortcut(Context.PixelSize, Context.Theme, o.Uri is null ? null : o.Title ?? "Spotify",
            o.Subtitle, image, playing, playing && Account.Player?.IsPlaying != true, _pressed, Toast));
    }

    public override async ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        Context.RequestRender();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap or TouchKind.LongPress:
                if (Options.Uri is not { } uri)
                {
                    ShowToast("Escolha o atalho nas configurações do widget");
                    break;
                }
                if (!await RequireAccountAsync().ConfigureAwait(false))
                    break;
                // Como no Spotify: o botão verde toca/pausa; no resto do card abre a playlist/artista.
                var play = Renderer.ShortcutPlayRect(Context.PixelSize);
                var margin = Math.Min(Context.PixelSize.Width, Context.PixelSize.Height) * 0.08f;
                play.Inflate(margin, margin);
                if (touch.Kind == TouchKind.LongPress || play.Contains(touch.X, touch.Y) || !CanBrowse(uri))
                    ShowToast(PlayingThis
                        ? await Account.PlayPauseAsync().ConfigureAwait(false)
                        : await Account.PlayUriAsync(uri, Options.Shuffle).ConfigureAwait(false));
                else
                    await OpenRootAsync(uri).ConfigureAwait(false);
                break;
        }
    }

    private static bool CanBrowse(string uri) => SpotifyAccount.IsLiked(uri) || uri.Contains(":playlist:", StringComparison.Ordinal) ||
                                                 uri.Contains(":album:", StringComparison.Ordinal) ||
                                                 uri.Contains(":artist:", StringComparison.Ordinal);

    protected override BrowseMode BrowseModeFor(string uri, bool artist) =>
        !uri.StartsWith("spotify:internal:", StringComparison.Ordinal) &&
        Enum.TryParse<BrowseMode>(artist ? Options.ArtistView : Options.View, out var mode) ? mode : base.BrowseModeFor(uri, artist);

    protected override async Task OnBrowseModeChosenAsync(BrowseState st, BrowseMode mode)
    {
        if (st.Plain)
            await base.OnBrowseModeChosenAsync(st, mode).ConfigureAwait(false);
        else
            await SaveAsync(st.Artist ? Options with { ArtistView = mode.ToString() } : Options with { View = mode.ToString() }).ConfigureAwait(false);
    }

    protected override Task OnBrowseShuffleChosenAsync(bool shuffle) => SaveAsync(Options with { Shuffle = shuffle });

    private async Task OpenRootAsync(string uri)
    {
        BrowseShuffle = Options.Shuffle;
        await OpenBrowseRootAsync(uri, Options.Title ?? "Spotify", Options.ImageUrl, _fullscreen).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Toque longo

    protected override IReadOnlyList<SheetAction>? LongPressActions()
    {
        if (BrowseOpen || Options.Uri is not { } uri)
            return null;
        var list = new List<SheetAction>
        {
            PlayingThis && Account.Player?.IsPlaying == true
                ? new SheetAction("play", "Pausar", Glyph.Pause)
                : new SheetAction("play", "Tocar", Glyph.Play, false, Options.Shuffle ? "Em ordem aleatória" : "Na ordem"),
            new SheetAction("playother", Options.Shuffle ? "Tocar na ordem" : "Tocar aleatório", Glyph.Shuffle, false, "Só desta vez"),
        };
        if (CanBrowse(uri))
            list.Add(new SheetAction("browse", uri.Contains(":artist:", StringComparison.Ordinal) ? "Ver lançamentos" : "Ver músicas",
                Glyph.Queue, false, "Escolher o que tocar"));
        list.Add(new SheetAction("openpc", "Abrir no Spotify do PC", Glyph.Computer));
        return list;
    }

    protected override ActionSheetState SheetHeader(IReadOnlyList<SheetAction> actions) =>
        new(Options.Title ?? "Spotify", Options.Subtitle ?? "", Options.ImageUrl, null, actions);

    protected override bool SheetStaysFullscreen(string key) => key == "browse" && HasAccount;

    protected override async Task<string?> RunSheetActionAsync(string key)
    {
        if (Options.Uri is not { } uri)
            return null;
        if (key == "openpc")
            return OpenUri(uri) ? "Abri no Spotify do PC" : "Não deu para abrir o Spotify";
        if (!await RequireAccountAsync().ConfigureAwait(false))
            return null;
        switch (key)
        {
            case "play":
                return PlayingThis
                    ? await Account.PlayPauseAsync().ConfigureAwait(false)
                    : await Account.PlayUriAsync(uri, Options.Shuffle).ConfigureAwait(false);
            case "playother":
                return await Account.PlayUriAsync(uri, !Options.Shuffle).ConfigureAwait(false);
            case "browse":
                await OpenRootAsync(uri).ConfigureAwait(false);
                return null;
        }
        return null;
    }
}

// ---------------------------------------------------------------------- QR Code

/// <summary>De onde vem o link do QR.</summary>
public sealed record QrOptions
{
    /// <summary><c>current</c> = música tocando agora; <c>link</c> = link fixo (Jam, playlist, perfil).</summary>
    /// <summary>"jam" (pega o convite copiado), "current" (música tocando) ou "link" (link fixo).</summary>
    public string Mode { get; init; } = "jam";
    public string? Link { get; init; }
    public string? Title { get; init; }
    public string? JamLink { get; init; }
    public DateTimeOffset? JamAt { get; init; }
}

public sealed class QrWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("7f3a9d24-6e1b-4c58-b0d7-2a9c5e8f1b46"),
        "Spotify: QR Code",
        "Jam: inicie a Jam no Spotify e copie o convite; o QR aparece sozinho. Toque no QR para tela cheia e no texto " +
        "para copiar o link de novo e mandar para alguém. Também mostra a música tocando ou um link fixo.",
        WidgetSize.Mini, WidgetSize.Small, new WidgetSize(3, 2), new WidgetSize(2, 3), new WidgetSize(3, 3), WidgetSize.Wide, new WidgetSize(2, 4), new WidgetSize(3, 4), WidgetSize.Large, new WidgetSize(6, 3), new WidgetSize(6, 4),
        new WidgetSize(8, 4), new WidgetSize(10, 4), new WidgetSize(3, 6), new WidgetSize(4, 6), new WidgetSize(6, 6), new WidgetSize(4, 8)).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderQr(pixelSize, Theme, QrInstance.Encode("https://open.spotify.com/"),
            "Escaneie com o celular", "Abre no Spotify", null));

    public override async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = new QrInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        return instance;
    }
}

public sealed class QrInstance : SpotifyInstanceBase
{
    private const string Key = "qr";
    private bool _fullscreen;
    private sealed record Encoded(string? Text, bool[,]? Modules);
    private Encoded _encoded = new(null, null); // texto e QR trocam juntos (dois desenhos ao mesmo tempo não se misturam)

    private uint _clipboardSeen;
    private string? _flash;
    private DateTimeOffset _flashUntil;

    public QrInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(1.5), WatchClipboardAsync);

    /// <summary>
    /// Modo Jam: quando você copia algo, confere se é convite de Jam do Spotify. Só guarda se for; o resto é ignorado.
    /// </summary>
    private async Task WatchClipboardAsync()
    {
        if (Options.Mode != "jam")
            return;
        var sequence = WinClipboard.Sequence;
        if (sequence == _clipboardSeen)
            return;
        var text = await Task.Run(WinClipboard.GetText).ConfigureAwait(false);
        var (link, sure) = await JamLink.CheckAsync(text).ConfigureAwait(false);
        if (sure)
            _clipboardSeen = sequence; // sem resposta certa (rede caiu): tenta de novo na próxima volta
        if (link is not null && link != Options.JamLink)
        {
            await SaveAsync(Options with { JamLink = link, JamAt = DateTimeOffset.UtcNow }).ConfigureAwait(false);
            Flash("Convite da Jam pego!");
        }
    }

    private void Flash(string text)
    {
        _flash = text;
        _flashUntil = Context.Host.Time.GetUtcNow() + TimeSpan.FromSeconds(3);
        Context.RequestRender();
        _ = Task.Delay(TimeSpan.FromSeconds(3.1)).ContinueWith(_ => Context.RequestRender(), TaskScheduler.Default);
    }

    public QrOptions Options { get; private set; } = new();

    public override Type? SettingsComponent => typeof(QrSettings);

    internal async Task LoadAsync(CancellationToken ct) =>
        Options = await Context.Settings.GetJsonAsync(Key, new QrOptions(), ct).ConfigureAwait(false) ?? new();

    public async Task SaveAsync(QrOptions options)
    {
        Options = options;
        await Context.Settings.SetJsonAsync(Key, options).ConfigureAwait(false);
        Context.RequestRender();
    }

    /// <summary>Matriz do QR sem a margem branca (correção de erro alta: aguenta a capa no meio).</summary>
    public static bool[,]? Encode(string text)
    {
        try
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.H);
            var rows = data.ModuleMatrix;
            const int quiet = 4;
            var n = rows.Count - quiet * 2;
            var modules = new bool[n, n];
            for (var y = 0; y < n; y++)
                for (var x = 0; x < n; x++)
                    modules[y, x] = rows[y + quiet][x + quiet];
            return modules;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Link, título e subtítulo do QR agora.</summary>
    private (string? Link, string Title, string Subtitle, System.Drawing.Bitmap? Art) Content()
    {
        if (Options.Mode == "jam")
        {
            var flash = _flash is not null && Context.Host.Time.GetUtcNow() < _flashUntil ? _flash : null;
            if (Options.JamLink is not { } jam)
                return (null, "Jam", flash ?? "Inicie a Jam no Spotify e toque em Convidar → Copiar link", null);
            return (jam, string.IsNullOrWhiteSpace(Options.Title) ? "Entre na Jam" : Options.Title!,
                flash ?? "Toque para copiar o link", null);
        }
        if (Options.Mode == "link")
        {
            var link = string.IsNullOrWhiteSpace(Options.Link) ? null : Options.Link.Trim();
            return (link, string.IsNullOrWhiteSpace(Options.Title) ? "Entre na Jam" : Options.Title!,
                link is null ? "Cole o link nas configurações" : "Aponte a câmera do celular", null);
        }
        if (Account.Track is { Url: { } url } track)
            return (url, track.Title, track.Artists, ImageCache.Shared.Get(track.ImageUrl));
        var np = Session.Current;
        if (!np.HasSession)
            return (null, "Nada tocando", "Toque uma música no Spotify", null);
        // Sem conta não há link direto da música: o QR abre a busca do Spotify com o nome dela.
        var search = "https://open.spotify.com/search/" + Uri.EscapeDataString($"{np.Title} {np.Artist}".Trim());
        return (search, np.Title, np.Artist, np.Art);
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var (link, title, subtitle, art) = Content();
        var encoded = _encoded;
        if (link != encoded.Text)
            _encoded = encoded = new Encoded(link, link is null ? null : Encode(link));
        return ValueTask.FromResult(Renderer.RenderQr(Context.PixelSize, Context.Theme, encoded.Modules, title, subtitle, art));
    }

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        var link = Content().Link;
        // Toque no texto (ou segurar em qualquer lugar): copia o link para colar no WhatsApp etc.
        var size = Context.PixelSize;
        var onText = size.Height >= 100 && (size.Width >= size.Height * 1.5f ? touch.X > size.Height : touch.Y > size.Height * 0.72f);
        if (link is not null && ((touch.Kind == TouchKind.Tap && onText && !_fullscreen) || touch.Kind == TouchKind.LongPress))
        {
            Flash(await Task.Run(() => WinClipboard.SetText(link)).ConfigureAwait(false)
                ? "Link copiado! É só colar"
                : "Não deu para copiar, tente de novo");
            _clipboardSeen = WinClipboard.Sequence; // não reler o próprio link
            return;
        }
        if (touch.Kind != TouchKind.Tap)
            return;
        var want = !_fullscreen;
        if (await Context.RequestFullscreenAsync(want, Context.Stopping).ConfigureAwait(false))
            _fullscreen = want;
        Context.RequestRender();
    }

    protected override IReadOnlyList<SheetAction>? LongPressActions()
    {
        if (_fullscreen)
            return null; // em tela cheia, segurar continua copiando o link
        var list = new List<SheetAction>();
        if (Content().Link is not null)
            list.Add(new SheetAction("copy", "Copiar o link", Glyph.Qr, false, "Para colar no WhatsApp"));
        list.Add(new SheetAction("full", "QR em tela cheia", Glyph.Expand, false, "Mais fácil de escanear"));
        list.Add(new SheetAction("mode:jam", "Convite da Jam", Glyph.Devices, Options.Mode == "jam", "Pega o link quando você copia"));
        list.Add(new SheetAction("mode:current", "Música tocando", Glyph.Note, Options.Mode == "current", "QR da música de agora"));
        if (!string.IsNullOrWhiteSpace(Options.Link))
            list.Add(new SheetAction("mode:link", "Link fixo", Glyph.Qr, Options.Mode == "link"));
        return list;
    }

    protected override bool SheetStaysFullscreen(string key) => key == "full";

    protected override ActionSheetState SheetHeader(IReadOnlyList<SheetAction> actions)
    {
        var (_, title, subtitle, art) = Content();
        return new ActionSheetState(title, subtitle, null, art, actions);
    }

    protected override async Task<string?> RunSheetActionAsync(string key)
    {
        switch (key)
        {
            case "copy" when Content().Link is { } link:
                var ok = await Task.Run(() => WinClipboard.SetText(link)).ConfigureAwait(false);
                _clipboardSeen = WinClipboard.Sequence;
                return ok ? "Link copiado! É só colar" : "Não deu para copiar, tente de novo";
            case "full":
                if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
                    _fullscreen = true;
                Context.RequestRender();
                return null;
            case "mode:jam" or "mode:current" or "mode:link":
                await SaveAsync(Options with { Mode = key[5..] }).ConfigureAwait(false);
                return key switch { "mode:jam" => "Mostrando o convite da Jam", "mode:current" => "Mostrando a música tocando", _ => "Mostrando o link fixo" };
        }
        return null;
    }
}

// ---------------------------------------------------------------------- Aleatório

public sealed class ShuffleWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("2b8d5f71-9c34-4a06-8e2b-f61c7d3a5e90"),
        "Spotify: Aleatório",
        "Liga e desliga a ordem aleatória. Fica verde quando ligada. Precisa da conta Premium conectada.",
        ButtonSizes);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Shuffle, "Aleatório", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new ShuffleInstance(context));
}

public sealed class ShuffleInstance : SpotifyInstanceBase
{
    private bool _pressed;

    public ShuffleInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(5), () => Task.CompletedTask);

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var on = Account.Player?.Shuffle == true;
        var detail = Toast ?? (!Account.Connected ? "Conecte a conta" : on ? "Ligado" : "Desligado");
        return ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, Glyph.Shuffle, "Aleatório", detail, on || _pressed));
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false));
                break;
        }
    }

    protected override IReadOnlyList<SheetAction>? LongPressActions()
    {
        var repeat = Account.Player?.Repeat ?? "off";
        return
        [
            ShuffleAction(),
            PlayPauseAction(),
            new SheetAction("repeat:off", "Não repetir", Glyph.Repeat, repeat == "off"),
            new SheetAction("repeat:context", "Repetir tudo", Glyph.Repeat, repeat == "context"),
            new SheetAction("repeat:track", "Repetir esta música", Glyph.RepeatOne, repeat == "track"),
        ];
    }
}

// ---------------------------------------------------------------------- Botões

/// <summary>Botão de um toque, aceso enquanto o dedo está em cima.</summary>
public abstract class ButtonInstance(IWidgetContext context) : SpotifyInstanceBase(context)
{
    private bool _pressed;
    private bool _held;

    /// <summary>Segurar repete este pulo na música (adiantar/voltar); <c>null</c> = segurar não faz nada a mais.</summary>
    protected virtual TimeSpan? HoldStep => null;

    protected abstract Glyph CurrentGlyph { get; }
    protected abstract string CurrentLabel { get; }
    protected abstract Task RunAsync();

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var np = Session.Current;
        var detail = np.HasSession ? (string.IsNullOrWhiteSpace(np.Title) ? null : np.Title) : "Nada tocando";
        return ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, CurrentGlyph, CurrentLabel, detail, _pressed));
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                _held = false;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.LongPress when HoldStep is { } step:
                _held = true;
                _ = HoldAsync(step); // em paralelo: o "soltou" (PressEnded) precisa chegar para parar
                break;
            case TouchKind.Tap when _held:
                _held = false;
                break;
            case TouchKind.Tap:
                await RunAsync().ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Enquanto o dedo segura: pula a cada meio segundo, como segurar o botão num controle remoto.</summary>
    private async Task HoldAsync(TimeSpan step)
    {
        try
        {
            for (var i = 0; i < 60 && _pressed && !Context.Stopping.IsCancellationRequested; i++)
            {
                ShowToast(await SeekByAsync(step).ConfigureAwait(false));
                await Task.Delay(TimeSpan.FromMilliseconds(550), Context.Host.Time, Context.Stopping).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Session.Logger?.LogDebug(ex, "Adiantar/voltar falhou.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Anda <paramref name="step"/> na música: no PC pela mídia do Windows; em outro aparelho pela conta.</summary>
    private async Task<string?> SeekByAsync(TimeSpan step)
    {
        var now = Context.Host.Time.GetUtcNow();
        var np = Session.Current;
        TimeSpan target;
        if (np.HasSession && (Account.Player is null || Account.Player.IsLocal))
        {
            target = np.PositionNow(now) + step;
            if (np.Duration > TimeSpan.Zero)
                target = TimeSpan.FromTicks(Math.Min(target.Ticks, np.Duration.Ticks - TimeSpan.TicksPerSecond));
            target = target < TimeSpan.Zero ? TimeSpan.Zero : target;
            await Session.SeekAsync(target).ConfigureAwait(false);
        }
        else if (Account.Connected && Account.Player is { } p)
        {
            target = p.ProgressNow(now) + step;
            target = target < TimeSpan.Zero ? TimeSpan.Zero : target;
            if (await Account.SeekAsync(target).ConfigureAwait(false) is { } error)
                return error;
        }
        else
        {
            return "Nada tocando";
        }
        return $"{(step > TimeSpan.Zero ? "+" : "−")}{Math.Abs(step.TotalSeconds):0} s · {(int)target.TotalMinutes}:{target.Seconds:00}";
    }
}

public sealed class PlayPauseWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("a3c7e2d4-1f58-4b6a-8e3d-6c9b0f2a4e71"),
        "Spotify: Tocar/Pausar",
        "Toque pausa ou volta a tocar. Sem nada tocando, abre o Spotify.",
        ButtonSizes);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Play, "Tocar", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new PlayPauseInstance(context));
}

public sealed class PlayPauseInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Session.Current.IsPlaying ? Glyph.Pause : Glyph.Play;
    protected override string CurrentLabel => Session.Current.IsPlaying ? "Pausar" : "Tocar";
    protected override Task RunAsync() => Session.TogglePlayPauseAsync();

    protected override IReadOnlyList<SheetAction>? LongPressActions() =>
    [
        LikeAction(),
        ShuffleAction(),
        RepeatAction(),
        new SheetAction("openpc", "Abrir o Spotify do PC", Glyph.Computer),
    ];
}

public sealed class NextWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("e8146b0a-92d3-4f7c-b5e1-3a7d9c6f0b28"),
        "Spotify: Próxima",
        "Toque pula para a próxima música.",
        ButtonSizes);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Next, "Próxima", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new NextInstance(context));
}

public sealed class NextInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Glyph.Next;
    protected override string CurrentLabel => "Próxima";
    protected override Task RunAsync() => Session.NextAsync();

    protected override TimeSpan? HoldStep => TimeSpan.FromSeconds(10);
}

public sealed class PreviousWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("4d92a6f1-0c3b-4e85-a7f2-9b1e5d8c3a64"),
        "Spotify: Anterior",
        "Toque volta para a música anterior (ou para o começo da atual, como no Spotify).",
        ButtonSizes);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Previous, "Anterior", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new PreviousInstance(context));
}

public sealed class PreviousInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Glyph.Previous;
    protected override string CurrentLabel => "Anterior";
    protected override Task RunAsync() => Session.PreviousAsync();

    protected override TimeSpan? HoldStep => TimeSpan.FromSeconds(-10);
}

// ---------------------------------------------------------------------- Letra

public sealed class LyricsWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("9e4c2b17-5a83-4f6d-b1e0-7c3d8a2f6e15"),
        "Spotify: Letra",
        "Letra sincronizada da música que está tocando (no PC ou no celular), linha por linha. Toque para tela cheia.",
        WidgetSize.Small, new WidgetSize(3, 2), new WidgetSize(2, 3), new WidgetSize(3, 3), WidgetSize.Wide, new WidgetSize(4, 3), new WidgetSize(2, 4), new WidgetSize(3, 4), WidgetSize.Large, new WidgetSize(6, 2), new WidgetSize(6, 3),
        new WidgetSize(6, 4), new WidgetSize(8, 4), new WidgetSize(10, 4), new WidgetSize(2, 6), new WidgetSize(3, 6), new WidgetSize(4, 6), new WidgetSize(6, 6), new WidgetSize(8, 6), new WidgetSize(10, 6), new WidgetSize(4, 8))
        .WithFullscreen();

    private static readonly LyricsResult SampleLyrics = new("", [new(TimeSpan.Zero, "Primeira linha da letra"),
        new(TimeSpan.FromSeconds(5), "Uma linha que já passou"), new(TimeSpan.FromSeconds(10), "Outra que já tocou"),
        new(TimeSpan.FromSeconds(20), "A linha que está tocando agora"), new(TimeSpan.FromSeconds(40), "A próxima linha"),
        new(TimeSpan.FromSeconds(50), "Linha comprida que quebra em duas quando o widget é estreito"),
        new(TimeSpan.FromSeconds(60), "E mais uma depois"), new(TimeSpan.FromSeconds(70), "Até o fim da música")], true, false, false);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderLyricsWidget(pixelSize, Theme, new NowPlaying(true, true, "Nome da música",
            "Artista", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(200), DateTimeOffset.MinValue, null, ""), DateTimeOffset.UtcNow,
            SampleLyrics, false));

    public override async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = new LyricsInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        return instance;
    }
}

/// <summary>Configurações do widget de Letra.</summary>
public sealed record LyricsOptions
{
    /// <summary>Tamanho da letra em % do normal (60 a 200).</summary>
    public int FontPercent { get; init; } = 100;

    public float FontScale => Math.Clamp(FontPercent, 60, 200) / 100f;

    public static string Label(int percent) => percent switch
    {
        < 90 => "pequena",
        < 115 => "normal",
        < 145 => "grande",
        < 180 => "maior",
        _ => "enorme",
    };
}

public sealed class LyricsInstance : SpotifyInstanceBase
{
    private const string Key = "letra";
    private bool _fullscreen;

    public LyricsOptions Options { get; private set; } = new();

    public override Type? SettingsComponent => typeof(LyricsSettings);

    internal async Task LoadAsync(CancellationToken ct) =>
        Options = await Context.Settings.GetJsonAsync(Key, new LyricsOptions(), ct).ConfigureAwait(false) ?? new();

    public async Task SaveAsync(LyricsOptions options)
    {
        Options = options;
        await Context.Settings.SetJsonAsync(Key, options).ConfigureAwait(false);
        Context.RequestRender();
    }

    public LyricsInstance(IWidgetContext context) : base(context)
    {
        Lyrics.Shared.Changed += OnChanged;
        _ = LoopAsync(TimeSpan.FromMilliseconds(250), () =>
        {
            if (NowPlayingInstance.Current(Context.Host.Time.GetUtcNow()).np.IsPlaying)
                Context.RequestRender();
            return Task.CompletedTask;
        });
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var now = Context.Host.Time.GetUtcNow();
        var (np, _) = NowPlayingInstance.Current(now);
        var lyrics = np.HasSession ? Lyrics.Shared.For(np) : null;
        return ValueTask.FromResult(Renderer.RenderLyricsWidget(Context.PixelSize, Context.Theme, np, now, lyrics, _fullscreen,
            Options.FontScale));
    }

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        Context.RequestRender();
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (touch.Kind == TouchKind.Tap)
            await Context.RequestFullscreenAsync(!_fullscreen, cancellationToken).ConfigureAwait(false);
    }

    public override ValueTask DisposeAsync()
    {
        Lyrics.Shared.Changed -= OnChanged;
        return base.DisposeAsync();
    }
}

// ---------------------------------------------------------------------- Aparelhos (Spotify Connect)

public sealed class DevicesWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("3c8e1f59-7b24-4d0a-9f36-5e2a8c7d1b04"),
        "Spotify: Aparelhos",
        "Mostra onde o Spotify está tocando (este PC, celular, caixa, TV). Toque para escolher outro aparelho e passar " +
        "a música para ele, como o botão Conectar do Spotify. Pede a conta (Premium) conectada.",
        ButtonSizes).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderDeviceCard(pixelSize, Theme, "Smartphone", "iPhone", true, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new DevicesInstance(context));
}

public sealed class DevicesInstance : SpotifyInstanceBase
{
    private bool _pressed;
    private bool _fullscreen;

    public DevicesInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(3), () => Task.CompletedTask);

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var p = Account.Player;
        var kind = p is null ? null : p.IsLocal ? "local" : p.DeviceType;
        var name = !Account.Connected ? null : p is null ? "" : p.IsLocal && Session.Current.HasSession ? "Este PC" : p.DeviceName;
        return ValueTask.FromResult(Renderer.RenderDeviceCard(Context.PixelSize, Context.Theme, kind, name, p?.IsPlaying == true, _pressed, Toast));
    }

    public override async ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        Context.RequestRender();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap:
                if (await RequireAccountAsync().ConfigureAwait(false))
                    await OpenDevicesAsync(_fullscreen).ConfigureAwait(false);
                break;
        }
    }

    protected override IReadOnlyList<SheetAction>? LongPressActions() => BrowseOpen || _fullscreen ? null :
    [
        new SheetAction("devices", "Ver aparelhos", Glyph.Devices, false, "Escolher onde tocar"),
        new SheetAction("thispc", "Tocar neste PC", Glyph.Computer, Account.Player?.IsLocal == true, Account.Player?.IsLocal == true ? "Já está aqui" : null),
        PlayPauseAction(),
    ];

    protected override bool SheetStaysFullscreen(string key) => key == "devices" && HasAccount;

    protected override async Task<string?> RunSheetActionAsync(string key)
    {
        if (key == "playpause")
            return await CommonActionAsync(key).ConfigureAwait(false);
        if (!await RequireAccountAsync().ConfigureAwait(false))
            return null;
        if (key == "devices")
        {
            await OpenDevicesAsync(_fullscreen).ConfigureAwait(false);
            return null;
        }
        var devices = await Account.GetDevicesAsync().ConfigureAwait(false);
        if (devices.FirstOrDefault(d => d.Kind == "local") is not { } pc)
            return OpenUri("spotify:") ? "Abri o Spotify no PC. Quando abrir, segure de novo" : "Abra o Spotify no PC";
        return pc.Active ? "Já está tocando neste PC" : await Account.TransferAsync(pc).ConfigureAwait(false);
    }
}
