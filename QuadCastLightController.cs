using HidSharp;

namespace HyperXDiscordBridge;

/// <summary>
/// Steuert die RGB-Beleuchtung des HyperX QuadCast S direkt per HID,
/// ohne das Mikrofon zu muten (für den "Nur Licht"-Modus).
///
/// Protokoll (reverse-engineered, siehe OpenRGB HyperXQuadcastSController
/// und Ors1mer/QuadcastRGB): 65-Byte-Feature-Reports.
///   Farbpaket:  [1]=0x81 [2..4]=RGB oben, [5]=0x81 [6..8]=RGB unten
///   Apply:      [1]=0x04 [2]=0xF2 [9]=0x01
/// Ohne regelmäßige Pakete fällt die Firmware nach kurzer Zeit auf ihr
/// eigenes Leuchtmuster zurück — der Aufrufer muss den Zustand daher
/// zyklisch neu senden (Refresh-Timer).
/// </summary>
public class QuadCastLightController : IDisposable
{
    private const int PacketSize = 65; // 64 Byte + Report-ID 0

    private static readonly (int Vid, int Pid)[] KnownIds =
    {
        (0x0951, 0x171F), // Kingston HyperX QuadCast S
        (0x03F0, 0x0F8B), // HP HyperX QuadCast S
    };

    private readonly object _lock = new();
    private HidStream? _stream;
    private DateTime _nextOpenAttempt = DateTime.MinValue;
    private bool _wasAvailable = true; // nur Zustandswechsel loggen

    public Color UnmutedColor { get; set; } = Color.Red;
    public Color MutedColor { get; set; } = Color.Black;

    /// <summary>Sendet die Farbe für den gegebenen Zustand. false, wenn das Gerät nicht erreichbar ist.</summary>
    public bool SetState(bool muted) => SetColor(muted ? MutedColor : UnmutedColor);

    public bool SetColor(Color color)
    {
        lock (_lock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (!EnsureOpen())
                    {
                        return false;
                    }
                    Send(color);
                    if (!_wasAvailable)
                    {
                        _wasAvailable = true;
                        Log.Info("QuadCast S HID wieder verbunden");
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    CloseStream();
                    if (attempt == 1)
                    {
                        MarkUnavailable("HID-Übertragung fehlgeschlagen: " + ex.Message);
                    }
                }
            }
            return false;
        }
    }

    private void Send(Color color)
    {
        var stream = _stream!;

        byte[] packet = new byte[PacketSize];
        packet[1] = 0x81;
        packet[2] = color.R;
        packet[3] = color.G;
        packet[4] = color.B;
        packet[5] = 0x81;
        packet[6] = color.R;
        packet[7] = color.G;
        packet[8] = color.B;
        stream.SetFeature(packet);

        Thread.Sleep(15);

        byte[] apply = new byte[PacketSize];
        apply[1] = 0x04;
        apply[2] = 0xF2;
        apply[9] = 0x01;
        stream.SetFeature(apply);
    }

    private bool EnsureOpen()
    {
        if (_stream != null)
        {
            return true;
        }
        if (DateTime.UtcNow < _nextOpenAttempt)
        {
            return false;
        }

        foreach (var device in DeviceList.Local.GetHidDevices())
        {
            if (!KnownIds.Contains((device.VendorID, device.ProductID)))
            {
                continue;
            }

            int featureLength;
            try { featureLength = device.GetMaxFeatureReportLength(); }
            catch { continue; }

            // Nur das RGB-Interface akzeptiert die 65-Byte-Feature-Reports
            if (featureLength < PacketSize)
            {
                continue;
            }

            if (device.TryOpen(out var stream))
            {
                _stream = stream;
                Log.Info($"QuadCast S HID geöffnet: {device.DevicePath}");
                return true;
            }
        }

        _nextOpenAttempt = DateTime.UtcNow.AddSeconds(5);
        MarkUnavailable("kein passendes HID-Interface gefunden (Mikro angeschlossen? NGENUITY geschlossen?)");
        return false;
    }

    private void MarkUnavailable(string reason)
    {
        if (_wasAvailable)
        {
            _wasAvailable = false;
            Log.Error("QuadCast S RGB nicht erreichbar: " + reason);
        }
    }

    private void CloseStream()
    {
        try { _stream?.Dispose(); } catch { }
        _stream = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            CloseStream();
        }
    }
}
