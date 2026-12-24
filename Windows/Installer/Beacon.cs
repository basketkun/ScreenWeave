// This .NET Framework helper uses the system WinRT Bluetooth projection.
// Local test marker only (0xffff). The broadcast contains no machine name,
// account, IP, key, PIN, or unique identifier. No listener is opened.
using System;
using System.Threading;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;
internal static class Beacon {
    [STAThread]
    static int Main() {
        try {
            var publisher = new BluetoothLEAdvertisementPublisher();
            using (var writer = new DataWriter()) {
                writer.WriteBytes(new byte[]{83,87,68,69,83,75,1});
                publisher.Advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData(0xffff, writer.DetachBuffer()));
            }
            try {
                publisher.Start();
                Thread.Sleep(1000);
                if(publisher.Status!=BluetoothLEAdvertisementPublisherStatus.Started) return 2;
                Thread.Sleep(119000);
                return 0;
            } finally { publisher.Stop(); }
        } catch { return 1; }
    }
}
