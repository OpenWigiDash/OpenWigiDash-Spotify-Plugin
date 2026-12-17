using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SpotifyWidget;

/// <summary>Volume do Spotify no mixer do Windows. <c>Level</c> nulo = o Spotify não tem sessão de áudio agora.</summary>
public readonly record struct VolumeState(float? Level, bool Muted)
{
    public static VolumeState Unknown { get; } = new(null, false);
}

/// <summary>
/// Lê e muda o volume só do Spotify (o mesmo controle do Mixer de Volume do Windows), sem mexer no volume geral.
/// Fala com o Core Audio por chamadas diretas à vtable: o plugin roda num AssemblyLoadContext colecionável, onde
/// as interfaces [ComImport] não funcionam.
/// </summary>
public static unsafe class SpotifyVolume
{
    private static readonly Lock Gate = new();
    private static VolumeState _cached = VolumeState.Unknown;
    private static long _readAt;

    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IidSimpleVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");

    private const uint ClsctxAll = 0x17;
    private const int ERender = 0;
    private const int DeviceStateActive = 1;

    /// <summary>Último valor lido (barato: não fala com o Windows).</summary>
    public static VolumeState Current
    {
        get { lock (Gate) return _cached; }
    }

    /// <summary>Lê de novo se o último valor tem mais de <paramref name="maxAge"/>. Devolve se mudou.</summary>
    public static bool Refresh(TimeSpan maxAge)
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (now - _readAt < maxAge.TotalMilliseconds)
                return false;
            _readAt = now;
        }
        var next = Read();
        lock (Gate)
        {
            var changed = next != _cached;
            _cached = next;
            return changed;
        }
    }

    public static void SetLevel(float level)
    {
        level = Math.Clamp(level, 0f, 1f);
        var ok = ForEachVolume(v =>
        {
            var ctx = Guid.Empty;
            SetMasterVolume(v, level, &ctx);
            if (level > 0)
                SetMute(v, false, &ctx);
        });
        if (ok)
            lock (Gate)
            {
                _cached = new VolumeState(level, false);
                _readAt = Environment.TickCount64;
            }
    }

    public static void ToggleMute()
    {
        var target = !Current.Muted;
        var ok = ForEachVolume(v =>
        {
            var ctx = Guid.Empty;
            SetMute(v, target, &ctx);
        });
        if (ok)
            lock (Gate)
            {
                _cached = _cached with { Muted = target };
                _readAt = Environment.TickCount64;
            }
    }

    private static VolumeState Read()
    {
        VolumeState result = VolumeState.Unknown;
        var found = false;
        ForEachVolume(v =>
        {
            if (found)
                return;
            float level;
            int muted;
            if (GetMasterVolume(v, &level) >= 0 && GetMute(v, &muted) >= 0)
            {
                result = new VolumeState(level, muted != 0);
                found = true;
            }
        });
        return result;
    }

    /// <summary>Roda <paramref name="action"/> em cada sessão de áudio do Spotify, em todas as saídas ativas.</summary>
    private static bool ForEachVolume(Action<IntPtr> action)
    {
        var pids = new HashSet<uint>();
        // Só o Spotify deste usuário do Windows: com troca rápida de usuário, o de outra conta também aparece aqui.
        int mySession;
        Process[] processes;
        try
        {
            mySession = Process.GetCurrentProcess().SessionId;
            processes = Process.GetProcessesByName("Spotify");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        foreach (var p in processes)
        {
            try
            {
                if (p.SessionId == mySession)
                    pids.Add((uint)p.Id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            p.Dispose();
        }
        if (pids.Count == 0)
            return false;

        CoInitializeEx(IntPtr.Zero, 0); // MTA; se a thread já tem COM, só devolve aviso
        var any = false;
        IntPtr enumerator = 0, devices = 0;
        try
        {
            var clsid = ClsidEnumerator;
            var iid = IidEnumerator;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll, ref iid, out enumerator) < 0)
                return false;
            if (Call<int, int, IntPtr>(enumerator, 3, ERender, DeviceStateActive, out devices) < 0)
                return false;
            uint count;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(devices, 3))(devices, &count) < 0)
                return false;

            for (uint i = 0; i < count; i++)
            {
                IntPtr device = 0, manager = 0, sessions = 0;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(devices, 4))(devices, i, &device) < 0)
                        continue;
                    var iidManager = IidSessionManager2;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, IntPtr, IntPtr*, int>)Slot(device, 3))(device, &iidManager, ClsctxAll, IntPtr.Zero, &manager) < 0)
                        continue;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(manager, 5))(manager, &sessions) < 0)
                        continue;
                    int sessionCount;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(sessions, 3))(sessions, &sessionCount) < 0)
                        continue;

                    for (var s = 0; s < sessionCount; s++)
                    {
                        IntPtr control = 0, control2 = 0, volume = 0;
                        try
                        {
                            if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(sessions, 4))(sessions, s, &control) < 0)
                                continue;
                            var iid2 = IidSessionControl2;
                            if (Marshal.QueryInterface(control, in iid2, out control2) < 0)
                                continue;
                            uint pid;
                            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(control2, 14))(control2, &pid) < 0 || !pids.Contains(pid))
                                continue;
                            var iidVolume = IidSimpleVolume;
                            if (Marshal.QueryInterface(control, in iidVolume, out volume) < 0)
                                continue;
                            action(volume);
                            any = true;
                        }
                        finally
                        {
                            Release(volume);
                            Release(control2);
                            Release(control);
                        }
                    }
                }
                finally
                {
                    Release(sessions);
                    Release(manager);
                    Release(device);
                }
            }
        }
        catch (Exception)
        {
            return any;
        }
        finally
        {
            Release(devices);
            Release(enumerator);
        }
        return any;
    }

    // ISimpleAudioVolume: 3 SetMasterVolume, 4 GetMasterVolume, 5 SetMute, 6 GetMute.
    private static int SetMasterVolume(IntPtr v, float level, Guid* ctx) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, float, Guid*, int>)Slot(v, 3))(v, level, ctx);

    private static int GetMasterVolume(IntPtr v, float* level) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)Slot(v, 4))(v, level);

    private static int SetMute(IntPtr v, bool mute, Guid* ctx) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, int>)Slot(v, 5))(v, mute ? 1 : 0, ctx);

    private static int GetMute(IntPtr v, int* muted) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(v, 6))(v, muted);

    private static int Call<TA, TB, TOut>(IntPtr obj, int slot, int a, int b, out IntPtr result)
    {
        IntPtr r;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)Slot(obj, slot))(obj, a, b, &r);
        result = r;
        return hr;
    }

    private static void* Slot(IntPtr obj, int index) => (*(void***)obj)[index];

    private static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero)
            Marshal.Release(p);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr result);
}
