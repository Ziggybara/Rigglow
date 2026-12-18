using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ThermalLcd.Device;

/// <summary>A bulk OUT pipe on a USB interface bound to Windows' generic WinUSB driver.</summary>
internal sealed class WinUsbPipe : IDisposable
{
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_Initialize(SafeFileHandle device, out IntPtr handle);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_Free(IntPtr handle);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(IntPtr handle, byte pipe, byte[] buffer, int length, out int written, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr handle, byte pipe, uint policy, int length, ref uint value);
    private const uint PipeTransferTimeout = 0x03;

    private readonly SafeFileHandle _file;
    private readonly IntPtr _usb;
    private readonly byte _pipe;

    private WinUsbPipe(SafeFileHandle file, IntPtr usb, byte pipe)
    {
        _file = file;
        _usb = usb;
        _pipe = pipe;
    }

    /// <summary>
    /// Open the interface of <paramref name="vid"/>:<paramref name="pid"/> whose instance key is
    /// USB\VID_x&amp;PID_y&amp;MI_<paramref name="iface"/>. Only one program can hold a WinUSB interface at a time.
    /// </summary>
    public static WinUsbPipe Open(ushort vid, ushort pid, int iface, byte pipe)
    {
        // The driver registers the interface under the device's own GUID, recorded with the device instance.
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\USB\VID_{vid:X4}&PID_{pid:X4}&MI_{iface:X2}")
                        ?? throw new IOException("USB data interface not found");
        var guids = new List<Guid>();
        foreach (var instance in key.GetSubKeyNames())
        {
            using var p = key.OpenSubKey($@"{instance}\Device Parameters");
            foreach (var s in p?.GetValue("DeviceInterfaceGUIDs") as string[] ?? [p?.GetValue("DeviceInterfaceGUID") as string ?? ""])
                if (Guid.TryParse(s, out var g) && !guids.Contains(g)) guids.Add(g);
        }

        Exception? last = null;
        foreach (var guid in guids)
            foreach (var path in HidNative.FindInterfacePaths(guid, vid, pid))
            {
                var file = HidNative.CreateFile(path, HidNative.GenericRead | HidNative.GenericWrite,
                    HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting, HidNative.FileFlagOverlapped, IntPtr.Zero);
                if (file.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    last = err == 5 ? new IOException("the screen is in use by another program (quit NZXT CAM)")
                                    : new Win32Exception(err, "Could not open the USB data interface");
                    continue;
                }
                if (!WinUsb_Initialize(file, out var usb))
                {
                    last = new Win32Exception(Marshal.GetLastWin32Error(), "WinUSB didn't accept the interface");
                    file.Dispose();
                    continue;
                }
                uint timeout = 5000;
                WinUsb_SetPipePolicy(usb, pipe, PipeTransferTimeout, sizeof(uint), ref timeout);
                return new WinUsbPipe(file, usb, pipe);
            }
        throw last ?? new IOException("USB data interface not present");
    }

    public void Write(byte[] data, int length)
    {
        if (!WinUsb_WritePipe(_usb, _pipe, data, length, out int written, IntPtr.Zero) || written != length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB write failed");
    }

    private byte[] _chunk = [];

    /// <summary>Write part of a buffer.</summary>
    public void Write(byte[] data, int offset, int length)
    {
        if (offset == 0) { Write(data, length); return; }
        if (_chunk.Length < length) _chunk = new byte[length];
        Buffer.BlockCopy(data, offset, _chunk, 0, length);
        Write(_chunk, length);
    }

    public void Dispose()
    {
        WinUsb_Free(_usb);
        _file.Dispose();
    }
}
