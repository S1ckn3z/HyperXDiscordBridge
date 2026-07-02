using HidSharp;

namespace HyperXDiscordBridge;

/// <summary>
/// Liest den Zustand des Touch-Mute-Knopfes direkt aus dem QuadCast S.
/// Der Knopf meldet sich weder als Windows-Endpoint-Mute noch über die
/// Consumer-Schnittstelle, sondern über einen Vendor-Input-Report auf
/// Interface mi_01 (Usage Page 0xFFFF): "05 10 &lt;state&gt; ...".
/// Byte 2 (0-basiert) ist der Mute-Status.
///
/// Empirisch am Gerät ermittelt (siehe Mitschnitt): Der Wert wechselt bei
/// jedem Antippen zwischen 0x00 und 0x01. Welcher Wert "gemutet" bedeutet,
/// steuert <see cref="MutedValue"/>.
/// </summary>
public class HardwareMuteWatcher : IDisposable
{
    private const int Vid = 0x0951;
    private const int Pid = 0x171F;
    private const byte ReportPrefix0 = 0x05;
    private const byte ReportPrefix1 = 0x10;
    private const int StateIndex = 2;
    private const int InputReportLength = 8;

    /// <summary>Byte-Wert an Position 2, der "gemutet" bedeutet (QuadCast S: 0x00).</summary>
    public byte MutedValue { get; set; } = 0x00;

    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private bool? _lastMuted;

    /// <summary>Wird bei jeder erkannten Änderung des Touch-Mute-Status ausgelöst (true = gemutet).</summary>
    public event Action<bool>? MuteChanged;

    /// <summary>Rohwert-Callback (Byte an Position 2) – für die Kalibrierung/Diagnose.</summary>
    public event Action<byte>? RawStateReceived;

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(() => RunLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "HardwareMuteWatcher",
        };
        _thread.Start();
    }

    private void RunLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HidStream? stream = null;
            try
            {
                var device = FindInputDevice();
                if (device == null || !device.TryOpen(out stream))
                {
                    Wait(ct, 4000);
                    continue;
                }

                stream.ReadTimeout = 500;
                Log.Info("Touch-Mute-Überwachung aktiv (Vendor-HID)");
                byte[] buffer = new byte[Math.Max(InputReportLength, device.GetMaxInputReportLength())];

                while (!ct.IsCancellationRequested)
                {
                    int read;
                    try
                    {
                        read = stream.Read(buffer, 0, buffer.Length);
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }

                    if (read > StateIndex && buffer[0] == ReportPrefix0 && buffer[1] == ReportPrefix1)
                    {
                        HandleState(buffer[StateIndex]);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Touch-Mute-Überwachung unterbrochen", ex);
                Wait(ct, 4000); // Gerät weg/neu -> erneut versuchen
            }
            finally
            {
                try { stream?.Dispose(); } catch { }
            }
        }
    }

    private void HandleState(byte raw)
    {
        RawStateReceived?.Invoke(raw);
        bool muted = raw == MutedValue;
        if (_lastMuted == muted) return;
        _lastMuted = muted;
        Log.Info($"Touch-Knopf: Rohwert 0x{raw:X2} -> {(muted ? "MUTED" : "LIVE")}");
        MuteChanged?.Invoke(muted);
    }

    private static HidDevice? FindInputDevice()
    {
        // Interface mi_01 col02: kleiner Input-Report (8 Byte), kein Feature/Output
        foreach (var device in DeviceList.Local.GetHidDevices(Vid, Pid))
        {
            try
            {
                if (device.GetMaxInputReportLength() == InputReportLength &&
                    device.GetMaxFeatureReportLength() == 0)
                {
                    return device;
                }
            }
            catch { }
        }
        return null;
    }

    private static void Wait(CancellationToken ct, int ms)
    {
        try { ct.WaitHandle.WaitOne(ms); } catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _thread?.Join(1000); } catch { }
        _cts.Dispose();
    }
}
