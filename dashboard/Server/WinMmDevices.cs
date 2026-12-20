using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Phonemic.Server;

/// <summary>
/// WinMM playback device enumeration. NAudio 2.2.1 only exposes this through the
/// WinForms assembly, and the numbers must match WaveOutEvent.DeviceNumber.
/// </summary>
public static class WinMmDevices
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ProductName;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
        public uint Support;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint waveOutGetDevCapsW(IntPtr deviceId, ref WaveOutCaps caps, uint size);

    public static List<OutputDevice> All()
    {
        var devices = new List<OutputDevice>();
        var count = (int)waveOutGetNumDevs();
        for (var i = 0; i < count; i++)
        {
            var caps = new WaveOutCaps { ProductName = string.Empty };
            var result = waveOutGetDevCapsW((IntPtr)i, ref caps, (uint)Marshal.SizeOf<WaveOutCaps>());
            if (result != 0)
                continue;
            devices.Add(new OutputDevice(i, (caps.ProductName ?? string.Empty).Trim(), caps.Channels));
        }
        return devices;
    }
}
