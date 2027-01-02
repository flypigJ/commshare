using Windows.Devices.Bluetooth.Advertisement;
using Windows.Security.Cryptography;

namespace CleanShare.LiveProbe;

// Advertise the local adapter only, without a phone identity or user-provided name.
internal sealed class ShareInvitation : IDisposable
{
    private readonly BluetoothLEAdvertisementPublisher publisher = new();
    private bool started;
    public string AdvertisementStatus => publisher.Status.ToString();

    public ShareInvitation(ulong address)
    {
        byte[] mac = Convert.FromHexString(address.ToString("X12"));
        ReadOnlySpan<byte> mask = [0x96, 0x2e, 0x11, 0x5f, 0x48, 0x3a];
        for (int i = 0; i < mask.Length; i++) mac[i] ^= mask[i];
        publisher.Advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData(0x027d,
            CryptographicBuffer.CreateFromByteArray([0x0e, 0x90, 0, 1, 0, 1, 0, 0, 0, 6, .. mac])));
        publisher.Advertisement.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16,
            CryptographicBuffer.CreateFromByteArray([0x35, 0xfe, 0x0f, 0x62, (byte)'C', (byte)'S'])));
    }

    public void Start() { publisher.Start(); started = true; }
    public void Dispose() { if (started) { started = false; publisher.Stop(); } }
}
