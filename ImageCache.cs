using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace SpotifyWidget;

/// <summary>
/// Capas das listas e dos atalhos (i.scdn.co, do próprio Spotify). Baixa uma vez, guarda recortada em quadrado no
/// disco (<c>WidgetData\Spotify\img</c>) e na memória. <see cref="Get"/> nunca espera: devolve <c>null</c> e avisa por
/// <see cref="Changed"/> quando a imagem chega.
/// </summary>
public sealed class ImageCache
{
    public static ImageCache Shared { get; } = new();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenWigiDash", "WidgetData", "Spotify", "img");
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Bitmap Image, Color Tint)> _memory = [];
    private readonly LinkedList<string> _order = new();
    private readonly HashSet<string> _pending = [];
    private readonly Dictionary<string, DateTimeOffset> _failed = [];
    private readonly SemaphoreSlim _downloads = new(4, 4);

    public ILogger? Logger { get; set; }

    public event Action? Changed;

    public Bitmap? Get(string? url) => TryGet(url)?.Image;

    /// <summary>Imagem e a cor de destaque dela (para o fundo do player).</summary>
    public (Bitmap Image, Color Tint)? TryGet(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        lock (_lock)
        {
            if (_memory.TryGetValue(url, out var hit))
                return hit;
            if (_failed.TryGetValue(url, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(5))
                return null;
            if (_pending.Add(url))
                _ = LoadAsync(url);
        }
        return null;
    }

    /// <summary>
    /// JPEG/PNG direto; WebP (capas personalizadas de playlist vêm assim) pelo decodificador do Windows, que o GDI+ não lê.
    /// </summary>
    private static async Task<Bitmap> DecodeAsync(byte[] bytes)
    {
        var webp = bytes.Length > 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
                   && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P';
        if (!webp)
        {
            using var stream = new MemoryStream(bytes);
            using var gdi = new Bitmap(stream);
            return new Bitmap(gdi);
        }
        using var input = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(input))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        input.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(input);
        using var frame = await decoder.GetSoftwareBitmapAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(frame);
        await encoder.FlushAsync();
        var png = new byte[output.Size];
        output.Seek(0);
        using (var reader = new Windows.Storage.Streams.DataReader(output))
        {
            await reader.LoadAsync((uint)output.Size);
            reader.ReadBytes(png);
        }
        using var pngStream = new MemoryStream(png);
        using var decoded = new Bitmap(pngStream);
        return new Bitmap(decoded);
    }

    private async Task LoadAsync(string url)
    {
        await _downloads.WaitAsync().ConfigureAwait(false);
        try
        {
            var file = Path.Combine(_folder, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..20] + ".png");
            Bitmap? image = null;
            if (File.Exists(file))
            {
                try
                {
                    using var stream = File.OpenRead(file);
                    using var loaded = new Bitmap(stream);
                    image = new Bitmap(loaded);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or System.Runtime.InteropServices.ExternalException)
                {
                    // Arquivo pela metade (PC desligou no meio): apaga e baixa de novo.
                    try { File.Delete(file); } catch (IOException) { }
                }
            }
            if (image is null)
            {
                var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                using var source = await DecodeAsync(bytes).ConfigureAwait(false);
                image = Renderer.CropArt(source);
                Directory.CreateDirectory(_folder);
                // Grava num temporário e troca: nunca fica um PNG cortado com o nome certo.
                var temp = file + "." + Environment.ProcessId + ".tmp";
                image.Save(temp, System.Drawing.Imaging.ImageFormat.Png);
                File.Move(temp, file, overwrite: true);
            }
            var tint = Renderer.TintOf(image);
            lock (_lock)
            {
                _memory[url] = (image, tint);
                _order.AddLast(url);
                // Até 150 capas na memória (~50 MB no pior caso); as mais antigas voltam do disco se precisar.
                while (_order.Count > 150)
                {
                    var old = _order.First!.Value;
                    _order.RemoveFirst();
                    _memory.Remove(old); // não dá Dispose: pode estar sendo desenhada agora
                }
            }
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Logger?.LogDebug(ex, "Capa não baixou: {Url}", url);
            lock (_lock)
                _failed[url] = DateTimeOffset.UtcNow;
        }
        finally
        {
            lock (_lock)
                _pending.Remove(url);
            _downloads.Release();
        }
    }
}
