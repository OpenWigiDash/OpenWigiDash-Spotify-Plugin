using OpenWigi.Sdk;

namespace SpotifyWidget;

// A tela da playlist (cabeçalho com capa, botão verde, lista/compacta/capas, páginas, menu ao segurar e seleção) é a
// mesma em todos os widgets: playlist, álbum e artista do atalho, e também a fila e os aparelhos do player.

public abstract partial class SpotifyInstanceBase
{
    /// <summary>Endereço da tela da fila (não existe no Spotify: é só para a tela saber o que mostrar).</summary>
    public const string QueueUri = "spotify:internal:queue";

    /// <summary>Endereço da tela dos aparelhos.</summary>
    public const string DevicesUri = "spotify:internal:devices";

    private BrowseState? _browse;
    private readonly Stack<BrowseState> _browseBack = new(); // telas anteriores (artista → álbum)
    private readonly Lock _browseLoad = new();        // a lista que chega por partes não atropela outra mudança
    private BrowseHit _browseHit;
    private int _browseHitArg = -1;
    private bool _browseExitOnClose;
    private int _browseBusy;
    private int _browseDownX, _browseDownY;          // onde o dedo encostou
    private float _browseMoved;                       // o quanto ele andou desde então
    private (BrowseHit Hit, int Arg) _browseDownHit;
    private DateTimeOffset _browseSwipedAt;           // última troca de página por deslizar
    private bool _browseRowLongPressed;
    private BrowseMode _queueMode = BrowseMode.List;

    /// <summary>A tela da lista está aberta.</summary>
    protected bool BrowseOpen => _browse is not null;

    /// <summary>Aleatório escolhido para quando tocar a lista aberta (que ainda não está tocando).</summary>
    protected bool BrowseShuffle { get; set; }

    /// <summary>Como mostrar uma lista ao abrir. O atalho guarda a escolha nas configurações.</summary>
    protected virtual BrowseMode BrowseModeFor(string uri, bool artist) =>
        uri == DevicesUri ? BrowseMode.List : uri == QueueUri ? _queueMode : artist ? BrowseMode.Grid : BrowseMode.List;

    /// <summary>Escolheram outro modo de exibição.</summary>
    protected virtual Task OnBrowseModeChosenAsync(BrowseState st, BrowseMode mode)
    {
        if (st.IsQueue)
            _queueMode = mode;
        return Task.CompletedTask;
    }

    /// <summary>Ligaram ou desligaram o aleatório de uma lista que ainda não está tocando.</summary>
    protected virtual Task OnBrowseShuffleChosenAsync(bool shuffle) => Task.CompletedTask;

    /// <summary>A lista <paramref name="uri"/> é a que está tocando (a fila e os aparelhos são sempre o player).</summary>
    protected static bool IsPlayingContext(string uri) => uri is QueueUri or DevicesUri || Account.Player is { } p &&
        (p.ContextUri == uri || p.Track?.Uri == uri || (p.ContextUri is null && Account.LastStartedUri == uri) ||
         (SpotifyAccount.IsLiked(uri) && p.ContextUri is not null && p.ContextUri == Account.LikedContextUri));

    /// <summary>
    /// Abre a tela em tela cheia. <paramref name="fullscreen"/> diz se o widget já estava em tela cheia: aí fechar volta
    /// para ele; senão (ou se veio do menu do toque longo) fechar volta ao tamanho pequeno.
    /// </summary>
    protected async Task OpenBrowseRootAsync(string uri, string title, string? image, bool fullscreen)
    {
        var made = !fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false);
        _browseExitOnClose = made || FromSheet;
        _browseBack.Clear();
        if (made)
            await OnFullscreenChangedAsync(true, Context.Stopping).ConfigureAwait(false);
        await OpenBrowseAsync(uri, title, image).ConfigureAwait(false);
    }

    protected Task OpenQueueAsync(bool fullscreen) => OpenBrowseRootAsync(QueueUri, "Fila", Account.Track?.ImageUrl, fullscreen);

    protected Task OpenDevicesAsync(bool fullscreen) => OpenBrowseRootAsync(DevicesUri, "Tocar em", null, fullscreen);

    private WidgetFrame RenderBrowseLayer(BrowseState st) => Renderer.RenderBrowse(Context.PixelSize, Context.Theme, BrowseFrameFor(st));

    private BrowseFrame BrowseFrameFor(BrowseState st)
    {
        var playing = IsPlayingContext(st.Uri);
        var shuffle = playing ? Account.Player?.Shuffle == true : BrowseShuffle;
        return new BrowseFrame(st, Account.Player?.Track?.Uri, playing, Account.Player?.IsPlaying != true, shuffle, _browseHit, _browseHitArg, Toast);
    }

    private static async Task<ContextPage?> LoadBrowsePageAsync(string uri, string title, string? image, Action<ContextPage>? partial = null)
    {
        if (uri == QueueUri)
            return BrowseLogic.QueuePage(await Account.GetQueueAsync().ConfigureAwait(false), Account.Track);
        if (uri == DevicesUri)
            return BrowseLogic.DevicesPage(await Account.GetDevicesAsync().ConfigureAwait(false));
        return uri.Contains(":artist:", StringComparison.Ordinal)
            ? await Account.GetArtistContextAsync(uri, title, image).ConfigureAwait(false)
            : await Account.GetContextPageAsync(uri, title, image, partial).ConfigureAwait(false);
    }

    /// <summary>
    /// Abre a lista. O que já foi aberto antes (ou pré-carregado pelo atalho) aparece na hora e é atualizado por trás;
    /// o que é novo aparece com as primeiras 50 músicas assim que chegam (~0,5 s), e o resto entra em seguida.
    /// </summary>
    private async Task OpenBrowseAsync(string uri, string title, string? image)
    {
        var artist = uri.Contains(":artist:", StringComparison.Ordinal);
        var plain = uri is QueueUri or DevicesUri;
        var cached = plain ? null : Account.CachedPage(uri);
        var loading = new BrowseState(uri, title, image, cached, null, Mode: BrowseModeFor(uri, artist));
        _browse = loading;
        var shown = cached; // a página que este carregamento pôs na tela por último
        Context.RequestRender();
        if (!plain && Account.PageIsFresh(uri))
        {
            if (uri.StartsWith("spotify:playlist:", StringComparison.Ordinal))
                _ = CheckEditableAsync(uri);
            return; // aberta há pouco: a guardada vale, sem gastar pedidos
        }
        try
        {
            var page = await LoadBrowsePageAsync(uri, title, image, p =>
            {
                lock (_browseLoad)
                {
                    if (_browse is { } now && now.Uri == uri && ReferenceEquals(now.Page, shown) && (shown is null || shown.Partial))
                        Show(now with { Page = shown = p });
                }
            }).ConfigureAwait(false);
            if (plain)
            {
                if (ReferenceEquals(_browse, loading))
                {
                    var st = loading with { Page = page, Error = page is null ? "Não deu para abrir." : null };
                    _browse = page is not null ? AtCurrent(st) : st;
                }
            }
            else if (page is null)
            {
                if (_browse is { } now && now.Uri == uri && now.Page is null)
                    _browse = now with { Error = "Não deu para abrir." };
            }
            else
            {
                var stale = false;
                lock (_browseLoad)
                {
                    if (_browse is { } now && now.Uri == uri)
                    {
                        if (ReferenceEquals(now.Page, shown))
                            ShowPage(now, page);
                        if (!page.Partial)
                            Account.MarkFetched(uri);
                        else
                            stale = now.Page?.Partial == true; // mexeram na lista enquanto chegava: lê de novo
                    }
                }
                if (stale)
                    _ = ReloadBrowseAsync(uri, title, image);
            }
            if (page is not null && uri.StartsWith("spotify:playlist:", StringComparison.Ordinal))
                _ = CheckEditableAsync(uri);
        }
        catch (Exception ex)
        {
            if (_browse is { } now && now.Uri == uri && now.Page is null)
                _browse = now with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar. Tente de novo." };
            // Com a versão guardada na tela, fica ela.
        }
        Context.RequestRender();
    }

    /// <summary>Lista inteira de novo (depois de tirar ou mover uma música enquanto o resto ainda chegava).</summary>
    private async Task ReloadBrowseAsync(string uri, string title, string? image)
    {
        try
        {
            if (await LoadBrowsePageAsync(uri, title, image).ConfigureAwait(false) is not { } page)
                return;
            lock (_browseLoad)
            {
                if (_browse is { } now && now.Uri == uri)
                    ShowPage(now, page);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fica o que está na tela.
        }
    }

    /// <summary>Troca as músicas da tela sem mexer no resto (ordem, filtro, modo, seleção) e sem passar da última página.</summary>
    private void ShowPage(BrowseState now, ContextPage page)
    {
        var next = now with { Page = page };
        var pages = BrowseLayoutFor(next).Pages;
        Show(next with { PageIndex = Math.Clamp(next.PageIndex, 0, Math.Max(0, pages - 1)) });
    }

    /// <summary>Fila e aparelhos abrem na página do que está tocando.</summary>
    private BrowseState AtCurrent(BrowseState st)
    {
        var items = BrowseLogic.Visible(st);
        var index = -1;
        for (var i = 0; i < items.Count && index < 0; i++)
            if (items[i].Active)
                index = i;
        if (index <= 0)
            return st with { PageIndex = 0 };
        var l = BrowseLayoutFor(st with { PageIndex = 0 });
        return st with { PageIndex = index < l.FirstPage ? 0 : 1 + (index - l.FirstPage) / Math.Max(1, l.PerPage) };
    }

    /// <summary>Depois de pular na fila ou trocar de aparelho: lê de novo (o Spotify demora um pouco para mudar).</summary>
    private async Task RefreshPlainAsync(string uri)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(900), Context.Host.Time, Context.Stopping).ConfigureAwait(false);
            if (_browse is not { } st || st.Uri != uri)
                return;
            var page = await LoadBrowsePageAsync(uri, st.Title, st.ImageUrl).ConfigureAwait(false);
            if (page is not null && _browse is { } now && now.Uri == uri && !now.Selecting && now.Menu == BrowseMenu.None)
                Show(AtCurrent(now with { Page = page }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fica a lista de antes; o que está tocando continua marcado em verde.
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>A playlist é sua? Libera "Tirar daqui" e "Mover" (pergunta em segundo plano).</summary>
    private async Task CheckEditableAsync(string uri)
    {
        try
        {
            if (await Account.CanEditPlaylistAsync(uri).ConfigureAwait(false) && _browse is { } st && st.Uri == uri)
                Show(st with { Editable = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sem resposta: a lista funciona igual, só sem tirar e mover.
        }
    }

    protected async Task CloseBrowseAsync(string? toast)
    {
        _browse = null;
        _browseBack.Clear();
        _browseHit = BrowseHit.None;
        _browseHitArg = -1;
        var exit = _browseExitOnClose;
        _browseExitOnClose = false;
        if (exit && await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
            await OnFullscreenChangedAsync(false, Context.Stopping).ConfigureAwait(false);
        ShowToast(toast);
        Context.RequestRender();
    }

    private BrowseLayout BrowseLayoutFor(BrowseState st)
    {
        var items = BrowseLogic.Visible(st);
        var current = Account.Player?.Track?.Uri;
        var locate = current is not null && (st.Page?.Items.Any(i => i.Id == current) ?? false);
        return BrowseLayout.For(Context.PixelSize, st, items.Count, locate);
    }

    private void Show(BrowseState st)
    {
        _browse = st;
        if (st.Page is { Plain: false } page)
            Account.RememberPage(st.Uri, page);
        Context.RequestRender();
    }

    private async Task OnBrowseTouchAsync(TouchEvent touch)
    {
        var st = _browse!;
        var layout = BrowseLayoutFor(st);
        var (hit, arg) = layout.HitTest(touch.X, touch.Y, st);
        var now = Context.Host.Time.GetUtcNow();
        if (touch.Kind != TouchKind.PressStarted)
            _browseMoved = Math.Max(_browseMoved, MathF.Sqrt(MathF.Pow(touch.X - _browseDownX, 2) + MathF.Pow(touch.Y - _browseDownY, 2)));
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _browseRowLongPressed = false;
                (_browseDownX, _browseDownY, _browseMoved, _browseDownHit) = (touch.X, touch.Y, 0, (hit, arg));
                (_browseHit, _browseHitArg) = (hit, arg);
                Context.RequestRender();
                return;
            case TouchKind.PressProgress:
                if (_browseHit != BrowseHit.None && BrowseGesture.IsDrag(_browseMoved, layout.S))
                {
                    (_browseHit, _browseHitArg) = (BrowseHit.None, -1); // arrastando: a linha não fica "apertada"
                    Context.RequestRender();
                }
                return;
            case TouchKind.PressEnded:
                (_browseHit, _browseHitArg) = (BrowseHit.None, -1);
                Context.RequestRender();
                return;
            case TouchKind.SwipeLeft or TouchKind.SwipeUp when st.Menu == BrowseMenu.None:
                _browseSwipedAt = now;
                if (st.PageIndex < layout.Pages - 1)
                    Show(st with { PageIndex = st.PageIndex + 1 });
                return;
            case TouchKind.SwipeRight or TouchKind.SwipeDown when st.Menu == BrowseMenu.None:
                _browseSwipedAt = now;
                if (st.PageIndex > 0)
                    Show(st with { PageIndex = st.PageIndex - 1 });
                return;
            case TouchKind.LongPress when st.Selecting && hit == BrowseHit.Row && _browseDownHit == (hit, arg) && !BrowseGesture.IsDrag(_browseMoved, layout.S):
                _browseRowLongPressed = true;
                ToggleSelected(st, layout, arg);
                return;
            case TouchKind.LongPress when st.Menu == BrowseMenu.None && hit == BrowseHit.Row && _browseDownHit == (hit, arg)
                                          && !BrowseGesture.IsDrag(_browseMoved, layout.S):
                // Segurar uma linha: menu daquela música (ou álbum/playlist), sem tocar nada.
                _browseRowLongPressed = true;
                (_browseHit, _browseHitArg) = (BrowseHit.None, -1);
                Context.RequestRender();
                await OpenRowMenuAsync(st, layout, arg).ConfigureAwait(false);
                return;
            case TouchKind.Tap when _browseRowLongPressed:
                _browseRowLongPressed = false;
                return;
            case TouchKind.Tap:
                break;
            default:
                return;
        }

        // Rolar não pode virar "tocar música": dedo que andou conta como deslizar, e toque logo depois de trocar de
        // página é ignorado.
        if (st.Menu == BrowseMenu.None)
        {
            var gesture = BrowseGesture.Classify(touch.X - _browseDownX, touch.Y - _browseDownY, _browseMoved, layout.S, now - _browseSwipedAt);
            if (gesture != BrowseGestureKind.Tap)
            {
                if (gesture == BrowseGestureKind.Next && st.PageIndex < layout.Pages - 1)
                    Show(st with { PageIndex = st.PageIndex + 1 });
                else if (gesture == BrowseGestureKind.Prev && st.PageIndex > 0)
                    Show(st with { PageIndex = st.PageIndex - 1 });
                if (gesture is BrowseGestureKind.Next or BrowseGestureKind.Prev)
                    _browseSwipedAt = now;
                return;
            }
            if (hit == BrowseHit.Row && _browseDownHit != (hit, arg))
                return; // começou em outra linha: não é um toque nesta música
        }

        if (st.Selecting && await OnSelectTapAsync(st, layout, hit, arg).ConfigureAwait(false))
            return;

        switch (hit)
        {
            case BrowseHit.MenuOutside:
                Show(st with { Menu = BrowseMenu.None });
                break;
            case BrowseHit.MenuItem:
                await ChooseAsync(st, BrowseLogic.MenuOptions(st)[arg]).ConfigureAwait(false);
                break;
            case BrowseHit.Back:
                if (_browseBack.Count > 0)
                    Show(_browseBack.Pop());
                else
                    await CloseBrowseAsync(null).ConfigureAwait(false);
                break;
            case BrowseHit.Close:
                await CloseBrowseAsync(null).ConfigureAwait(false);
                break;
            case BrowseHit.Sort:
                Show(st with { Menu = st.Menu == BrowseMenu.Sort ? BrowseMenu.None : BrowseMenu.Sort });
                break;
            case BrowseHit.Filter:
                Show(st with { Menu = BrowseMenu.Filter });
                break;
            case BrowseHit.View:
                Show(st with { Menu = BrowseMenu.View });
                break;
            case BrowseHit.Prev when st.PageIndex > 0:
                Show(st with { PageIndex = st.PageIndex - 1 });
                break;
            case BrowseHit.Next when st.PageIndex < layout.Pages - 1:
                Show(st with { PageIndex = st.PageIndex + 1 });
                break;
            case BrowseHit.PageNum:
                Show(st with { PageIndex = arg });
                break;
            case BrowseHit.Locate:
                Locate(st);
                break;
            case BrowseHit.Shuffle:
                await ToggleShuffleAsync(st).ConfigureAwait(false);
                break;
            case BrowseHit.Play:
                await RunBrowseOnceAsync(async () => ShowToast(IsPlayingContext(st.Uri)
                    ? await Account.PlayPauseAsync().ConfigureAwait(false)
                    : await Account.PlayUriAsync(st.Uri, BrowseShuffle).ConfigureAwait(false))).ConfigureAwait(false);
                break;
            case BrowseHit.Row:
                var items = BrowseLogic.Visible(st);
                var index = layout.Start(Math.Clamp(st.PageIndex, 0, layout.Pages - 1)) + arg;
                if (index >= items.Count)
                    break;
                await TapItemAsync(st, items[index]).ConfigureAwait(false);
                break;
        }
    }

    private async Task TapItemAsync(BrowseState st, ListItem item)
    {
        if (st.IsDevices)
        {
            await RunBrowseOnceAsync(async () => ShowToast(item.Active
                ? "Já está tocando em " + item.Title
                : await Account.TransferAsync(item).ConfigureAwait(false))).ConfigureAwait(false);
            _ = RefreshPlainAsync(st.Uri);
        }
        else if (st.IsQueue)
        {
            // Como no Spotify: tocar numa da fila pula para ela; numa que já tocou, volta para ela.
            await RunBrowseOnceAsync(async () => ShowToast(item.Kind switch
            {
                "current" => await Account.PlayPauseAsync().ConfigureAwait(false),
                "history" => await Account.PlayFromHistoryAsync(item).ConfigureAwait(false),
                _ => await Account.SkipToAsync(item).ConfigureAwait(false),
            })).ConfigureAwait(false);
            _ = RefreshPlainAsync(st.Uri);
        }
        else if (item.Kind is "album" or "playlist")
        {
            _browseBack.Push(st);
            await OpenBrowseAsync(item.Id, item.Title, item.ImageUrl).ConfigureAwait(false);
        }
        else if (item.Kind == "track")
        {
            await RunBrowseOnceAsync(async () => ShowToast(item.Id == Account.Player?.Track?.Uri
                ? await Account.PlayPauseAsync().ConfigureAwait(false)
                : await Account.PlayInContextAsync(item).ConfigureAwait(false))).ConfigureAwait(false);
        }
    }

    private async Task OpenRowMenuAsync(BrowseState st, BrowseLayout layout, int row)
    {
        var items = BrowseLogic.Visible(st);
        var index = layout.Start(Math.Clamp(st.PageIndex, 0, layout.Pages - 1)) + row;
        if (index >= items.Count || st.IsDevices)
            return;
        var item = items[index];
        if (BrowseLogic.IsTrack(st, item))
        {
            var playlist = st.Uri.StartsWith("spotify:playlist:", StringComparison.Ordinal);
            await OpenTrackMenuAsync(item, new TrackMenuOptions(
                PlaylistUri: playlist ? st.Uri : null,
                PlaylistName: st.Page?.Title ?? st.Title,
                InLiked: st.Liked,
                Open: async (uri, title, image) =>
                {
                    if (_browse is { } now)
                        _browseBack.Push(now with { Selected = null });
                    await OpenBrowseAsync(uri, title, image).ConfigureAwait(false);
                },
                Removed: st.Plain ? null : RemoveFromView,
                Editable: st.Editable ? true : null,
                // Mover só na ordem da playlist (ordenada por título, "subir uma" não faria sentido na tela).
                Move: playlist && st.Sort == BrowseSort.Custom && !st.Descending && st.Filter is null ? ShowMoveSheet : null,
                Select: it =>
                {
                    if (_browse is { } now)
                        Show(now with { Selected = new HashSet<string> { it.Id }, Menu = BrowseMenu.None });
                })).ConfigureAwait(false);
            return;
        }
        if (item.Kind is not ("album" or "playlist"))
            return;
        if (!await RequireAccountAsync().ConfigureAwait(false))
            return;
        // Álbum ou playlist na página do artista.
        SheetAction[] actions =
        [
            new("play", "Tocar", Glyph.Play, false, "Na ordem"),
            new("shuffle", "Tocar aleatório", Glyph.Shuffle),
            new("open", item.Kind == "album" ? "Ver o álbum" : "Ver a playlist", Glyph.Queue, false, "Escolher o que tocar"),
            new("copy", "Copiar o link", Glyph.Link, false, "Para mandar no WhatsApp"),
        ];
        ShowItemSheet(new ActionSheetState(item.Title, item.Subtitle, item.ImageUrl, null, actions), async key =>
        {
            switch (key)
            {
                case "play" or "shuffle":
                    return await Account.PlayUriAsync(item.Id, key == "shuffle").ConfigureAwait(false);
                case "open":
                    if (_browse is { } now)
                        _browseBack.Push(now);
                    await OpenBrowseAsync(item.Id, item.Title, item.ImageUrl).ConfigureAwait(false);
                    return null;
                case "copy":
                    return await CopyLinkAsync(item.Id).ConfigureAwait(false);
            }
            return null;
        });
    }

    // ------------------------------------------------------------------ Mover na playlist

    private void ShowMoveSheet(ListItem item)
    {
        if (_browse is not { Page: { } page } st || item.Meta is not { } meta)
            return;
        var list = page.Items;
        var idx = -1;
        for (var i = 0; i < list.Count; i++)
            if (list[i].Meta?.Position == meta.Position && list[i].Id == item.Id)
                idx = i;
        if (idx < 0)
            return;
        var pos = meta.Position;
        var total = Math.Max(page.Total, (list.LastOrDefault()?.Meta?.Position ?? 0) + 1);
        var actions = new List<SheetAction>();
        if (idx > 0)
        {
            actions.Add(new SheetAction("top", "Pro topo", Glyph.ToTop, false, "Vira a primeira"));
            actions.Add(new SheetAction("up", "Subir uma", Glyph.ChevronUp, false, $"Acima de {list[idx - 1].Title}"));
        }
        if (idx < list.Count - 1)
        {
            actions.Add(new SheetAction("down", "Descer uma", Glyph.ChevronDown, false, $"Abaixo de {list[idx + 1].Title}"));
            actions.Add(new SheetAction("end", "Pro fim", Glyph.ToEnd, false, "Vira a última"));
        }
        if (actions.Count == 0)
            return;
        var playlist = st.Uri;
        ShowItemSheet(new ActionSheetState(item.Title, $"Mover · está em {idx + 1}º de {list.Count}", item.ImageUrl, null, actions), async key =>
        {
            var (before, text) = key switch
            {
                "top" => (0, "Foi pro topo"),
                "up" => (list[idx - 1].Meta!.Position, "Subiu uma"),
                "down" => (list[idx + 1].Meta!.Position + 1, "Desceu uma"),
                _ => (total, "Foi pro fim"),
            };
            var result = await Account.MoveInPlaylistAsync(playlist, pos, before, text).ConfigureAwait(false);
            if (result == text)
                ApplyMove(playlist, pos, before);
            return result;
        });
    }

    /// <summary>Muda a música de lugar na tela também, sem recarregar a playlist (mesma conta que o Spotify faz).</summary>
    private void ApplyMove(string playlist, int from, int before)
    {
        if (_browse is not { Page: { } page } st || st.Uri != playlist)
            return;
        var items = BrowseLogic.ApplyMove(page.Items, from, before);
        Show(st with { Page = page with { Items = items } });
    }

    // ------------------------------------------------------------------ Modo de seleção

    private void ToggleSelected(BrowseState st, BrowseLayout layout, int row)
    {
        var items = BrowseLogic.Visible(st);
        var index = layout.Start(Math.Clamp(st.PageIndex, 0, layout.Pages - 1)) + row;
        if (index >= items.Count || !BrowseLogic.IsSelectable(st, items[index]))
            return;
        var set = new HashSet<string>(st.Selected ?? new HashSet<string>());
        if (!set.Remove(items[index].Id))
            set.Add(items[index].Id);
        Show(st with { Selected = set });
    }

    private void EndSelection()
    {
        if (_browse is { Selecting: true } st)
            Show(st with { Selected = null });
    }

    /// <summary>Toque no modo de seleção. Devolve falso para o que funciona igual (páginas, fechar).</summary>
    private async Task<bool> OnSelectTapAsync(BrowseState st, BrowseLayout layout, BrowseHit hit, int arg)
    {
        var selected = BrowseLogic.Visible(st).Where(i => st.Selected!.Contains(i.Id)).Select(i => i.Id).Distinct().ToList();
        switch (hit)
        {
            case BrowseHit.Back:
                EndSelection();
                return true;
            case BrowseHit.Row:
                ToggleSelected(st, layout, arg);
                return true;
            case BrowseHit.SelAll:
                var all = BrowseLogic.Visible(st).Where(i => BrowseLogic.IsSelectable(st, i)).Select(i => i.Id).ToHashSet();
                Show(st with { Selected = all.IsSubsetOf(st.Selected!) ? new HashSet<string>() : all });
                return true;
            case BrowseHit.SelSave or BrowseHit.SelLike or BrowseHit.SelQueue or BrowseHit.SelRemove when selected.Count == 0:
                ShowToast("Marque alguma música antes");
                return true;
            case BrowseHit.SelSave:
                if (await RequireAccountAsync().ConfigureAwait(false))
                    await OpenSaveManyAsync(selected, st.IsQueue ? "Da fila" : "De " + (st.Page?.Title ?? st.Title), st.Page?.ImageUrl ?? st.ImageUrl, () =>
                    {
                        EndSelection();
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);
                return true;
            case BrowseHit.SelLike:
                await RunBrowseOnceAsync(async () =>
                {
                    ShowToast(await Account.SetLikedManyAsync(selected, true).ConfigureAwait(false));
                    EndSelection();
                }).ConfigureAwait(false);
                return true;
            case BrowseHit.SelQueue:
                await RunBrowseOnceAsync(async () =>
                {
                    ShowToast(await Account.AddManyToQueueAsync(selected).ConfigureAwait(false));
                    EndSelection();
                }).ConfigureAwait(false);
                if (st.IsQueue)
                    _ = RefreshPlainAsync(st.Uri);
                return true;
            case BrowseHit.SelRemove when st.Editable:
                // Tirar várias é difícil de desfazer: pede confirmação.
                var name = st.Page?.Title ?? st.Title;
                var n = selected.Count == 1 ? "1 música" : $"{selected.Count} músicas";
                ShowItemSheet(new ActionSheetState($"Tirar {n}?", "De " + name, st.Page?.ImageUrl ?? st.ImageUrl, null,
                [
                    new("confirm", $"Tirar {n}", Glyph.Remove, false, "Some desta playlist"),
                    new("cancel", "Cancelar", Glyph.Close, false, "Nada muda"),
                ]), async key =>
                {
                    if (key != "confirm")
                        return null;
                    var result = await Account.RemoveManyFromPlaylistAsync(st.Uri, name, selected).ConfigureAwait(false);
                    if (result?.Contains("tirada", StringComparison.Ordinal) == true)
                    {
                        RemoveFromView(selected.ToHashSet());
                        EndSelection();
                    }
                    return result;
                });
                return true;
        }
        return false;
    }

    private void RemoveFromView(string uri) => RemoveFromView(new HashSet<string> { uri });

    /// <summary>A música saiu da playlist (ou das Curtidas): some da tela sem recarregar tudo.</summary>
    private void RemoveFromView(IReadOnlySet<string> uris)
    {
        if (_browse is not { Page: { } page } st)
            return;
        var items = page.Items.Where(i => !uris.Contains(i.Id)).ToList();
        var page2 = page with { Items = items, Total = Math.Max(0, page.Total - (page.Items.Count - items.Count)) };
        var next = st with { Page = page2 };
        var layout = BrowseLayoutFor(next);
        Show(next with { PageIndex = Math.Min(next.PageIndex, layout.Pages - 1) });
    }

    /// <summary>Um comando por vez: dois toques rápidos não mandam duas vezes.</summary>
    private async Task RunBrowseOnceAsync(Func<Task> action)
    {
        if (Interlocked.Exchange(ref _browseBusy, 1) == 1)
            return;
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _browseBusy, 0);
            Context.RequestRender();
        }
    }

    private async Task ChooseAsync(BrowseState st, BrowseOption option)
    {
        switch (st.Menu)
        {
            case BrowseMenu.Sort:
                var sort = Enum.Parse<BrowseSort>(option.Key);
                var desc = sort == st.Sort ? sort != BrowseSort.Custom && !st.Descending : BrowseLogic.DefaultDescending(sort);
                Show(st with { Sort = sort, Descending = desc, PageIndex = 0, Menu = BrowseMenu.None });
                break;
            case BrowseMenu.Filter:
                Show(st with { Filter = option.Key.Length == 0 ? null : option.Key, PageIndex = 0, Menu = BrowseMenu.None });
                break;
            case BrowseMenu.View:
                var mode = Enum.Parse<BrowseMode>(option.Key);
                // Mantém à vista mais ou menos as mesmas músicas ao trocar de modo.
                var first = BrowseLayoutFor(st).Start(st.PageIndex);
                var next = st with { Mode = mode, Menu = BrowseMenu.None, PageIndex = 0 };
                var l = BrowseLayoutFor(next);
                next = next with { PageIndex = first < l.FirstPage ? 0 : 1 + (first - l.FirstPage) / Math.Max(1, l.PerPage) };
                Show(next);
                await OnBrowseModeChosenAsync(st, mode).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Vai para a página da música tocando (tira o filtro se ela estiver escondida).</summary>
    private void Locate(BrowseState st)
    {
        var current = Account.Player?.Track?.Uri;
        var items = BrowseLogic.Visible(st);
        if (items.All(i => i.Id != current))
        {
            st = st with { Filter = null };
            items = BrowseLogic.Visible(st);
        }
        var index = -1;
        for (var i = 0; i < items.Count && index < 0; i++)
            if (items[i].Id == current && (!st.IsQueue || items[i].Kind == "current"))
                index = i;
        if (index < 0)
            return;
        var l = BrowseLayoutFor(st with { PageIndex = 0 });
        var page = index < l.FirstPage ? 0 : 1 + (index - l.FirstPage) / Math.Max(1, l.PerPage);
        Show(st with { PageIndex = page });
    }

    private async Task ToggleShuffleAsync(BrowseState st)
    {
        if (IsPlayingContext(st.Uri))
        {
            await RunBrowseOnceAsync(async () => ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false))).ConfigureAwait(false);
            BrowseShuffle = Account.Player?.Shuffle == true;
            if (st.IsQueue)
                _ = RefreshPlainAsync(st.Uri); // com aleatório a fila muda de ordem
            return;
        }
        BrowseShuffle = !BrowseShuffle;
        ShowToast(BrowseShuffle ? "Vai tocar em ordem aleatória" : "Vai tocar na ordem");
        Context.RequestRender();
        await OnBrowseShuffleChosenAsync(BrowseShuffle).ConfigureAwait(false);
    }
}
