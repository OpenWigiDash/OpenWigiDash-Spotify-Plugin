using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace SpotifyWidget;

/// <summary>Uma linha da letra; <c>At</c> nulo = letra sem tempo.</summary>
public sealed record LyricLine(TimeSpan? At, string Text);

/// <summary>Letra de uma música. <c>Lines</c> vazio com <c>Instrumental</c> falso = não achou.</summary>
public sealed record LyricsResult(string Key, IReadOnlyList<LyricLine> Lines, bool Synced, bool Instrumental, bool Loading)
{
    public bool Found => Lines.Count > 0 || Instrumental;
}

/// <summary>
/// Letras do LRCLIB (https://lrclib.net), base aberta e gratuita, sem conta nem chave. Só manda título, artista,
/// álbum e duração da música tocando, e só quando a letra está aberta em algum widget. Guarda em memória.
/// </summary>
public sealed partial class Lyrics
{
    public static Lyrics Shared { get; } = new();

    private static readonly HttpClient Http = CreateClient();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LyricsResult> _cache = [];
    private readonly HashSet<string> _pending = [];
    private readonly Queue<string> _order = new(); // ordem de chegada, para tirar a mais antiga
    private readonly Dictionary<string, DateTimeOffset> _failedAt = [];

    public ILogger? Logger { get; set; }

    public event Action? Changed;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://lrclib.net/"), Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenWigiDash-SpotifyWidget/1.3");
        return http;
    }

    public static string KeyOf(NowPlaying np) => np.Title + "|" + np.Artist;

    /// <summary>Letra da música atual: da memória, ou "carregando" e busca em segundo plano.</summary>
    public LyricsResult For(NowPlaying np)
    {
        var key = KeyOf(np);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var hit))
                return hit;
            // Falhou por rede há pouco: espera 30 s antes de tentar de novo (e mostra "não encontrada" até lá).
            if (_failedAt.TryGetValue(key, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(30))
                return new LyricsResult(key, [], false, false, false);
            if (_pending.Add(key))
                _ = FetchAsync(np, key);
        }
        return new LyricsResult(key, [], false, false, Loading: true);
    }

    private async Task FetchAsync(NowPlaying np, string key)
    {
        LyricsResult? result;
        try
        {
            result = await LookupAsync(np, key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger?.LogDebug(ex, "LRCLIB falhou.");
            result = null; // erro de rede não vira "sem letra" para sempre
        }
        lock (_lock)
        {
            _pending.Remove(key);
            if (result is null)
            {
                _failedAt[key] = DateTimeOffset.UtcNow;
            }
            else
            {
                _failedAt.Remove(key);
                if (!_cache.ContainsKey(key))
                    _order.Enqueue(key);
                _cache[key] = result;
                // Dictionary não guarda ordem: tira a mais antiga pela fila (nunca a que acabou de entrar).
                while (_cache.Count > 60 && _order.TryDequeue(out var oldest))
                    _cache.Remove(oldest);
            }
        }
        Changed?.Invoke();
    }

    private async Task<LyricsResult> LookupAsync(NowPlaying np, string key)
    {
        var artist = FirstArtist(np.Artist);
        // 1) Busca exata (título, artista, álbum e duração).
        var exact = $"api/get?track_name={Esc(np.Title)}&artist_name={Esc(artist)}&album_name={Esc(np.Album)}&duration={(int)np.Duration.TotalSeconds}";
        if (await GetAsync(exact).ConfigureAwait(false) is JsonObject hit && ToResult(key, hit) is { Found: true } r1)
            return r1;

        // 2) Busca aberta com o título limpo, preferindo letra com tempo e duração parecida.
        var title = CleanTitle(np.Title);
        if (await GetAsync($"api/search?track_name={Esc(title)}&artist_name={Esc(artist)}").ConfigureAwait(false) is JsonArray list)
        {
            var best = list.OfType<JsonObject>()
                .OrderByDescending(o => o["syncedLyrics"] is JsonValue)
                .ThenBy(o => Math.Abs((o["duration"]?.GetValue<double>() ?? 0) - np.Duration.TotalSeconds))
                .FirstOrDefault();
            if (best is not null && ToResult(key, best) is { Found: true } r2)
                return r2;
        }
        return new LyricsResult(key, [], false, false, false);
    }

    private static async Task<JsonNode?> GetAsync(string url)
    {
        using var response = await Http.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        return JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    internal static LyricsResult ToResult(string key, JsonObject o)
    {
        var instrumental = o["instrumental"]?.GetValue<bool>() == true;
        if (o["syncedLyrics"]?.GetValue<string>() is { Length: > 0 } synced)
        {
            var lines = new List<LyricLine>();
            foreach (var raw in synced.Split('\n'))
            {
                var m = LrcLine().Match(raw.Trim());
                if (!m.Success)
                    continue;
                var at = TimeSpan.FromMinutes(int.Parse(m.Groups[1].Value)) +
                         TimeSpan.FromSeconds(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                lines.Add(new LyricLine(at, m.Groups[3].Value.Trim()));
            }
            if (lines.Count > 0)
                return new LyricsResult(key, lines, true, instrumental, false);
        }
        if (o["plainLyrics"]?.GetValue<string>() is { Length: > 0 } plain)
            return new LyricsResult(key, plain.Split('\n').Select(l => new LyricLine(null, l.Trim())).ToList(), false, instrumental, false);
        return new LyricsResult(key, [], false, instrumental, false);
    }

    private static string FirstArtist(string artist) => artist.Split([", ", " & ", " feat. ", " ft. "], StringSplitOptions.None)[0];

    private static string CleanTitle(string title) => Parens().Replace(title, "").Split(" - ")[0].Trim();

    private static string Esc(string value) => Uri.EscapeDataString(value ?? "");

    [GeneratedRegex(@"^\[(\d+):(\d+(?:\.\d+)?)\](.*)$")]
    private static partial Regex LrcLine();

    [GeneratedRegex(@"\s*[\(\[](feat|ft|with|com)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex Parens();
}
