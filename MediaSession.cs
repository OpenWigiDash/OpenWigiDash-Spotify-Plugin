using System.Diagnostics;
using System.Drawing;
using Microsoft.Extensions.Logging;
using Windows.Media.Control;

namespace SpotifyWidget;

/// <summary>O que está tocando, como os widgets desenham.</summary>
public sealed record NowPlaying(
    bool HasSession,
    bool IsSpotify,
    string Title,
    string Artist,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset PositionAt,
    Bitmap? Art,
    string Album = "",
    Color? Tint = null)
{
    public static NowPlaying None { get; } = new(false, false, "", "", false, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, null);

    /// <summary>Posição agora, andando sozinha enquanto toca.</summary>
    public TimeSpan PositionNow(DateTimeOffset now)
    {
        var pos = IsPlaying && PositionAt != DateTimeOffset.MinValue ? Position + (now - PositionAt) : Position;
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        return Duration > TimeSpan.Zero && pos > Duration ? Duration : pos;
    }
}

/// <summary>
/// Uma conexão só com a mídia do Windows (a mesma das teclas de mídia), dividida por todos os widgets.
/// Só olha a sessão do Spotify; sem ela, os widgets mostram "Nada tocando".
/// </summary>
public sealed class MediaSession
{
    public static MediaSession Shared { get; } = new();

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _lock = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _watched;
    private Task? _starting;
    private string _artKey = "";
    private int _refreshPending;

    public ILogger? Logger { get; set; }

    public NowPlaying Current { get; private set; } = NowPlaying.None;

    public event Action? Changed;

    /// <summary>Liga na primeira chamada; as seguintes só devolvem a mesma tarefa.</summary>
    public Task EnsureStartedAsync()
    {
        lock (_lock)
            return _starting ??= StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += (_, _) => QueueRefresh();
            _manager.CurrentSessionChanged += (_, _) => QueueRefresh();
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Não deu para abrir a mídia do Windows.");
            lock (_lock)
                _starting = null; // tenta de novo no próximo widget
        }
    }

    private GlobalSystemMediaTransportControlsSession? Pick()
    {
        if (_manager is null)
            return null;
        // Só o Spotify: YouTube no navegador e outros players são ignorados.
        return _manager.GetSessions().FirstOrDefault(s => IsSpotifyApp(s.SourceAppUserModelId));
    }

    private static bool IsSpotifyApp(string? appId) =>
        appId is not null && appId.Contains("spotify", StringComparison.OrdinalIgnoreCase);

    private void Watch(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(session, _watched))
            return;
        if (_watched is { } old)
        {
            old.MediaPropertiesChanged -= OnSessionEvent;
            old.PlaybackInfoChanged -= OnSessionEvent;
            old.TimelinePropertiesChanged -= OnSessionEvent;
        }
        _watched = session;
        if (session is not null)
        {
            session.MediaPropertiesChanged += OnSessionEvent;
            session.PlaybackInfoChanged += OnSessionEvent;
            session.TimelinePropertiesChanged += OnSessionEvent;
        }
    }

    private void OnSessionEvent(GlobalSystemMediaTransportControlsSession sender, object args) => QueueRefresh();

    /// <summary>Junta rajadas de eventos (troca de música manda três ou quatro seguidos) numa leitura só.</summary>
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            Interlocked.Exchange(ref _refreshPending, 0);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    public async Task RefreshAsync()
    {
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var session = Pick();
            Watch(session);
            if (session is null)
            {
                Publish(NowPlaying.None);
                return;
            }

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            var title = props?.Title ?? "";
            var artist = props?.Artist ?? "";
            if (string.IsNullOrEmpty(artist))
                artist = props?.AlbumArtist ?? "";

            var art = Current.Art;
            var tint = Current.Tint;
            var artKey = $"{session.SourceAppUserModelId}|{title}|{artist}|{props?.AlbumTitle}";
            if (artKey != _artKey)
            {
                art = await ReadArtAsync(props).ConfigureAwait(false);
                tint = art is null ? null : Renderer.TintOf(art);
                // A capa às vezes chega depois do título: sem capa, tenta de novo no próximo aviso.
                if (art is not null)
                    _artKey = artKey;
            }

            var duration = timeline.EndTime - timeline.StartTime;
            Publish(new NowPlaying(
                HasSession: true,
                IsSpotify: IsSpotifyApp(session.SourceAppUserModelId),
                Title: title,
                Artist: artist,
                IsPlaying: playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Position: timeline.Position - timeline.StartTime,
                Duration: duration > TimeSpan.Zero ? duration : TimeSpan.Zero,
                PositionAt: timeline.LastUpdatedTime,
                Art: art,
                Album: props?.AlbumTitle ?? "",
                Tint: tint));
        }
        catch (Exception ex)
        {
            Logger?.LogDebug(ex, "Falha ao ler a mídia atual.");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<Bitmap?> ReadArtAsync(GlobalSystemMediaTransportControlsSessionMediaProperties? props)
    {
        if (props?.Thumbnail is not { } thumb)
            return null;
        try
        {
            using var winStream = await thumb.OpenReadAsync();
            using var stream = winStream.AsStreamForRead();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory).ConfigureAwait(false);
            memory.Position = 0;
            using var decoded = new Bitmap(memory);
            return Renderer.CropArt(decoded);
        }
        catch (Exception ex)
        {
            Logger?.LogDebug(ex, "Capa ilegível.");
            return null;
        }
    }

    private void Publish(NowPlaying next)
    {
        Current = next;
        Changed?.Invoke();
    }

    public Task<bool> TogglePlayPauseAsync() => RunAsync(s => s.TryTogglePlayPauseAsync().AsTask(), openSpotify: true);
    public Task<bool> NextAsync() => RunAsync(s => s.TrySkipNextAsync().AsTask());
    public Task<bool> PreviousAsync() => RunAsync(s => s.TrySkipPreviousAsync().AsTask());

    /// <summary>Pula para um ponto da música (o tempo é contado do começo dela).</summary>
    public Task<bool> SeekAsync(TimeSpan position) =>
        RunAsync(s => s.TryChangePlaybackPositionAsync((s.GetTimelineProperties().StartTime + position).Ticks).AsTask());

    private async Task<bool> RunAsync(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> command, bool openSpotify = false)
    {
        await EnsureStartedAsync().ConfigureAwait(false);
        var session = Pick();
        if (session is null)
        {
            if (openSpotify)
                OpenSpotify();
            return false;
        }
        try
        {
            var ok = await command(session).ConfigureAwait(false);
            QueueRefresh();
            return ok;
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "O player recusou o comando.");
            return false;
        }
    }

    /// <summary>Nada tocando: tocar abre o Spotify.</summary>
    public void OpenSpotify()
    {
        try
        {
            Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Não deu para abrir o Spotify.");
        }
    }
}
