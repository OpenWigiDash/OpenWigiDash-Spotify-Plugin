using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SpotifyWidget;

/// <summary>Área de transferência do Windows (texto), pela API do Win32: funciona de qualquer thread.</summary>
public static partial class WinClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetClipboardData(uint format, IntPtr mem);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalLock(IntPtr mem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr mem);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalFree(IntPtr mem);

    /// <summary>Muda toda vez que alguém copia algo; barato, para não abrir a área de transferência à toa.</summary>
    public static uint Sequence => GetClipboardSequenceNumber();

    private static bool Open()
    {
        for (var i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
                return true;
            Thread.Sleep(30); // outro programa está com ela aberta
        }
        return false;
    }

    public static string? GetText()
    {
        if (!Open())
            return null;
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
                return null;
            var ptr = GlobalLock(handle);
            try
            {
                return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool SetText(string text)
    {
        if (!Open())
            return false;
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var mem = GlobalAlloc(GmemMoveable, (nuint)bytes);
            if (mem == IntPtr.Zero)
                return false;
            var ptr = GlobalLock(mem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(mem);
                return false;
            }
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
            GlobalUnlock(mem);
            if (SetClipboardData(CfUnicodeText, mem) != IntPtr.Zero)
                return true;
            GlobalFree(mem);
            return false;
        }
        finally
        {
            CloseClipboard();
        }
    }
}

/// <summary>
/// Reconhece o convite de uma Jam copiado no Spotify. O Spotify não deixa programas de fora criarem a Jam, então o
/// widget pega o convite quando você copia (Convidar → Copiar link) e mostra o QR.
/// </summary>
public static partial class JamLink
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };

    [GeneratedRegex(@"https://(open\.spotify\.com/(intl-[a-z-]+/)?socialsession/[A-Za-z0-9]+|spotify\.link/[A-Za-z0-9]+)[^\s]*", RegexOptions.IgnoreCase)]
    private static partial Regex Candidate();

    /// <summary>O link da Jam no texto copiado, ou <c>null</c>.</summary>
    public static async Task<string?> FindAsync(string? text) => (await CheckAsync(text).ConfigureAwait(false)).Link;

    /// <summary>
    /// O link da Jam no texto copiado (ou <c>null</c>) e se a resposta é certa. <c>spotify.link</c> serve para qualquer
    /// coisa compartilhada, então abre o link e só aceita se ele for para uma Jam (<c>socialsession</c>). Sem internet a
    /// resposta não é certa (<c>Sure</c> falso): quem chama tenta de novo depois.
    /// </summary>
    public static async Task<(string? Link, bool Sure)> CheckAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000 || Candidate().Match(text) is not { Success: true } match)
            return (null, true);
        var link = match.Value.TrimEnd('.', ',', ')', '!');
        if (link.Contains("socialsession", StringComparison.OrdinalIgnoreCase))
            return (link, true);
        try
        {
            var target = link;
            for (var hop = 0; hop < 4; hop++)
            {
                using var response = await Http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (response.Headers.Location is not { } next)
                {
                    // spotify.link responde 200 com uma página que leva ao destino por script; o destino está no HTML
                    // (às vezes com "\/" ou "%2F" no lugar da barra).
                    var html = (await response.Content.ReadAsStringAsync().ConfigureAwait(false))
                        .Replace("\\/", "/", StringComparison.Ordinal).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
                    return (html.Contains("open.spotify.com/socialsession/", StringComparison.OrdinalIgnoreCase) ? link : null, true);
                }
                var nextUri = next.IsAbsoluteUri ? next : new Uri(new Uri(target), next);
                if (nextUri.ToString().Contains("socialsession", StringComparison.OrdinalIgnoreCase))
                    return (link, true);
                if (nextUri.Scheme is not ("http" or "https"))
                    return (null, true); // foi para spotify:// de outra coisa
                target = nextUri.ToString();
            }
            return (null, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return (null, false); // rede: tenta de novo
        }
        catch (Exception)
        {
            return (null, true); // link esquisito: não é Jam
        }
    }
}
