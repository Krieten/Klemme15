// Klemme15: open-source BMW diagnostics
// Copyright (C) 2026 Kindric Castro
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General
// Public License as published by the Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU
// General Public License for more details. You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Android.App;
using Android.Content;
using Android.Hardware.Usb;
using Android.OS;
using Klemme15.Core;
using Klemme15.Protocols.Transport;
using Klemme15.Serial;

namespace Klemme15.Droid;

/// <summary>
/// A K+DCAN cable (FTDI FT232R and relatives) reached through Android's USB host API. Android has no serial port
/// device for it, so this speaks FTDI's vendor protocol itself: the same control requests the FTDI drivers on
/// Windows, Linux and macOS send (as documented by libftdi and the Linux ftdi_sio driver).
/// </summary>
public sealed class FtdiTransport : ITransport
{
    // FTDI vendor requests (bmRequestType 0x40 out, 0xC0 in).
    private const int ReqReset = 0, ReqModemCtrl = 1, ReqFlowCtrl = 2, ReqBaudRate = 3, ReqData = 4, ReqModemStatus = 5, ReqLatency = 9;
    private const int ResetSio = 0, PurgeRx = 1, PurgeTx = 2;
    private const int OutType = 0x40, InType = 0xC0;
    private const int Index = 1;   // interface A
    private const int ControlTimeout = 1000;

    private readonly string _name;
    private readonly bool _trustDsr;
    private UsbDeviceConnection? _connection;
    private UsbInterface? _interface;
    private UsbEndpoint? _in, _out;
    private Thread? _reader;
    private volatile bool _running;
    private int _dataConfig = 8;   // 8 data bits, no parity, 1 stop bit
    private volatile int _modemStatus = -1;
    private volatile Exception? _readerError;

    // Bytes from the cable, waiting for Read. The reader thread fills it; Monitor wakes a waiting Read.
    private readonly object _gate = new();
    private byte[] _queue = new byte[16384];
    private int _head, _count;

    public FtdiTransport(string name, bool trustDsr)
    {
        _name = name;
        _trustDsr = trustDsr;
    }

    public string Name => _name;
    public bool IsOpen => _connection is not null;

    public bool? IgnitionOn
    {
        get
        {
            if (_connection is null) return null;
            var status = _modemStatus;
            if (status < 0) status = ReadModemStatus();
            if (status < 0) return null;
            var dsr = (status & 0x20) != 0;
            return dsr || _trustDsr ? dsr : null;
        }
    }

    public void Open()
    {
        if (_connection is not null) return;
        var manager = UsbCables.Manager;
        var device = UsbCables.Find(_name)
            ?? throw new DiagnosticException(CoreText.T("The cable isn't plugged in. Plug it in with the USB OTG adapter, press Refresh and pick it again."));
        if (!manager.HasPermission(device) && !UsbCables.RequestPermission(device))
            throw new DiagnosticException(CoreText.T("Klemme15 may not use the cable yet. Allow access in the question Android shows, then press Connect again."));

        var connection = manager.OpenDevice(device)
            ?? throw new DiagnosticException(CoreText.T("Android couldn't open the cable. Unplug it, plug it back in and try again."));
        var iface = device.GetInterface(0);
        if (!connection.ClaimInterface(iface, true))
        {
            connection.Close();
            throw new DiagnosticException(CoreText.T("The cable is in use by another app. Close it and try again."));
        }
        UsbEndpoint? input = null, output = null;
        for (var i = 0; i < iface.EndpointCount; i++)
        {
            var ep = iface.GetEndpoint(i)!;
            if (ep.Type != UsbAddressing.XferBulk) continue;
            if (ep.Direction == UsbAddressing.In) input = ep; else output = ep;
        }
        if (input is null || output is null)
        {
            connection.ReleaseInterface(iface);
            connection.Close();
            throw new DiagnosticException(CoreText.T("This USB device doesn't look like a K+DCAN cable."));
        }
        (_connection, _interface, _in, _out) = (connection, iface, input, output);
        try
        {
            Control(ReqReset, ResetSio);
            Control(ReqFlowCtrl, 0);
            Control(ReqLatency, 1);   // pass bytes on after 1 ms instead of 16: K-line timing needs it
            Configure(115200, SerialParity.None);
            SetDtr(false);
            SetRts(false);
            Control(ReqReset, PurgeRx);
            Control(ReqReset, PurgeTx);
        }
        catch
        {
            Close();
            throw;
        }
        _running = true;
        _readerError = null;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "FTDI reader", Priority = System.Threading.ThreadPriority.AboveNormal };
        _reader.Start();
    }

    public void Close()
    {
        _running = false;
        _reader?.Join(500);
        _reader = null;
        if (_connection is { } c)
        {
            if (_interface is not null) c.ReleaseInterface(_interface);
            c.Close();
        }
        _connection = null;
        _interface = null;
        lock (_gate) { _head = _count = 0; }
    }

    public void Configure(int baudRate, SerialParity parity)
    {
        var (value, index) = BaudDivisor(baudRate);
        Control(ReqBaudRate, value, index);
        _dataConfig = 8 | (parity switch { SerialParity.Odd => 1, SerialParity.Even => 2, _ => 0 }) << 8;
        Control(ReqData, _dataConfig);
    }

    /// <summary>
    /// The FT232R/FT232BM divisor: 3 MHz divided by an integer plus a fraction in eighths, the fraction encoded in
    /// bits 14-16 (libftdi's ftdi_to_clkbits for the BM type). Returns wValue and wIndex.
    /// </summary>
    internal static (int Value, int Index) BaudDivisor(int baud)
    {
        if (baud <= 0) throw new ArgumentOutOfRangeException(nameof(baud));
        ReadOnlySpan<int> fraction = [0, 3, 2, 4, 1, 5, 6, 7];
        var eighths = (int)Math.Round(24_000_000.0 / baud);   // 3 MHz * 8 / baud
        int encoded;
        if (eighths <= 8) encoded = 0;              // 3,000,000 baud
        else if (eighths < 16) encoded = 1;          // 2,000,000 baud (sub-integer divisors aren't allowed)
        else
        {
            eighths = Math.Min(eighths, 0x3FFF * 8 + 7);
            encoded = (eighths >> 3) | (fraction[eighths & 7] << 14);
        }
        return (encoded & 0xFFFF, (encoded >> 16) & 0xFFFF);
    }

    public void SetBreak(bool on) => Control(ReqData, _dataConfig | (on ? 1 << 14 : 0));

    public void SetDtr(bool on) => Control(ReqModemCtrl, 0x0100 | (on ? 1 : 0));
    public void SetRts(bool on) => Control(ReqModemCtrl, 0x0200 | (on ? 2 : 0));

    public void DiscardInput()
    {
        if (_connection is not null) Control(ReqReset, PurgeRx);
        lock (_gate) { _head = _count = 0; }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var c = _connection ?? throw new IOException($"{_name} isn't open");
        var buffer = data.ToArray();
        var sent = 0;
        while (sent < buffer.Length)
        {
            var chunk = Math.Min(buffer.Length - sent, 4096);
            var n = c.BulkTransfer(_out, buffer, sent, chunk, ControlTimeout);
            if (n <= 0) throw new IOException($"{_name}: the cable didn't take the data (unplugged?)");
            sent += n;
        }
    }

    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        if (buffer.IsEmpty) return 0;
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (_gate)
        {
            while (_count == 0)
            {
                if (_readerError is { } e) throw new IOException($"{_name} is gone", e);
                if (_connection is null) throw new IOException($"{_name} isn't open");
                var left = deadline - Stopwatch.GetTimestamp();
                if (left <= 0) return 0;
                Monitor.Wait(_gate, TimeSpan.FromSeconds(Math.Min((double)left / Stopwatch.Frequency, 0.05)));
            }
            var n = Math.Min(buffer.Length, _count);
            for (var i = 0; i < n; i++) buffer[i] = _queue[(_head + i) % _queue.Length];
            _head = (_head + n) % _queue.Length;
            _count -= n;
            return n;
        }
    }

    private void ReadLoop()
    {
        var packet = _in!.MaxPacketSize > 0 ? _in.MaxPacketSize : 64;
        var raw = new byte[packet * 16];
        var failures = 0;
        while (_running)
        {
            var c = _connection;
            if (c is null) break;
            var n = c.BulkTransfer(_in, raw, raw.Length, 50);
            if (n < 0)
            {
                // A timeout with nothing to say also gives -1 on some devices. Only a cable that's gone keeps failing.
                if (UsbCables.Find(_name) is null && ++failures > 3) { _readerError = new IOException("USB device detached"); break; }
                continue;
            }
            failures = 0;
            // Every USB packet starts with two status bytes (modem status, line status); the rest is data.
            lock (_gate)
            {
                for (var off = 0; off < n; off += packet)
                {
                    var len = Math.Min(packet, n - off);
                    if (len < 2) continue;
                    _modemStatus = raw[off] & 0xF0;
                    for (var i = 2; i < len; i++) Enqueue(raw[off + i]);
                }
                Monitor.PulseAll(_gate);
            }
        }
        lock (_gate) Monitor.PulseAll(_gate);
    }

    private void Enqueue(byte b)
    {
        if (_count == _queue.Length)
        {
            var bigger = new byte[_queue.Length * 2];
            for (var i = 0; i < _count; i++) bigger[i] = _queue[(_head + i) % _queue.Length];
            _queue = bigger;
            _head = 0;
        }
        _queue[(_head + _count) % _queue.Length] = b;
        _count++;
    }

    private int ReadModemStatus()
    {
        if (_connection is not { } c) return -1;
        var status = new byte[2];
        return c.ControlTransfer((UsbAddressing)InType, ReqModemStatus, 0, Index, status, 2, ControlTimeout) >= 1 ? status[0] & 0xF0 : -1;
    }

    private void Control(int request, int value, int index = Index)
    {
        var c = _connection ?? throw new IOException($"{_name} isn't open");
        // The baud rate request carries the divisor's high bits in wIndex; on a single-port chip that's all of it.
        var result = c.ControlTransfer((UsbAddressing)OutType, request, value, request == ReqBaudRate ? index : Index, null, 0, ControlTimeout);
        if (result < 0) throw new IOException($"{_name}: the cable didn't accept a setting (request {request}). Unplug it and plug it back in.");
    }

    public void Dispose() => Close();
}

/// <summary>Finds FTDI cables on the USB bus and asks for permission to use them.</summary>
public static class UsbCables
{
    internal const string PermissionAction = "com.krieten.klemme15.USB_PERMISSION";
    private const int FtdiVendor = 0x0403;

    internal static UsbManager Manager =>
        (UsbManager)(Application.Context.GetSystemService(Context.UsbService) ?? throw new DiagnosticException(CoreText.T("This device has no USB host support.")));

    /// <summary>Hooks the cable into Klemme15's port list and connection.</summary>
    public static void Install()
    {
        PlatformSerial.ListPorts = List;
        PlatformSerial.OpenPort = (name, trustDsr) => new FtdiTransport(name, trustDsr);
        PlatformSerial.Inspect = Inspect;
    }

    private static IEnumerable<UsbDevice> Devices()
    {
        try { return Manager.DeviceList?.Values.Where(d => d.VendorId == FtdiVendor).ToList() ?? []; }
        catch (Exception) { return []; }
    }

    public static IReadOnlyList<PortInfo> List() =>
        Devices().Select(d => new PortInfo(d.DeviceName, Describe(d), true)).ToList();

    private static string Describe(UsbDevice d)
    {
        var product = d.ProductName is { Length: > 0 } p ? p : d.ProductId switch
        {
            0x6001 => "FT232R USB UART",
            0x6015 => "FT230X",
            0x6010 => "FT2232",
            0x6014 => "FT232H",
            _ => "USB serial",
        };
        return $"{product} (FTDI {d.VendorId:x4}:{d.ProductId:x4})";
    }

    /// <summary>The device a remembered port name stands for. Android numbers devices anew after every replug, so
    /// when the remembered one is gone and exactly one FTDI cable is plugged in, that one is it.</summary>
    internal static UsbDevice? Find(string name)
    {
        var all = Devices().ToList();
        return all.FirstOrDefault(d => d.DeviceName == name) ?? (all.Count == 1 ? all[0] : null);
    }

    private static CableFacts Inspect(string port)
    {
        var d = Find(port);
        return new CableFacts
        {
            Port = port,
            Os = HostOs.Other,
            VendorId = d?.VendorId.ToString("X4"),
            ProductId = d?.ProductId.ToString("X4"),
            LatencyMs = d is null ? null : 1,   // Klemme15 sets it to 1 ms itself on every open
        };
    }

    /// <summary>
    /// Asks Android for the cable. Waits for the answer when called off the main thread (a connection being made);
    /// on the main thread it only asks, and the next try uses the answer. True when access was granted.
    /// </summary>
    internal static bool RequestPermission(UsbDevice device)
    {
        var context = Application.Context;
        var answered = new ManualResetEventSlim();
        var granted = false;
        var receiver = new PermissionReceiver(intent =>
        {
            granted = intent.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false);
            answered.Set();
        });
        var filter = new IntentFilter(PermissionAction);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu) context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        else context.RegisterReceiver(receiver, filter);
        try
        {
            var intent = new Intent(PermissionAction).SetPackage(context.PackageName);
            var flags = Build.VERSION.SdkInt >= BuildVersionCodes.S ? PendingIntentFlags.Mutable : 0;
            Manager.RequestPermission(device, PendingIntent.GetBroadcast(context, 0, intent, flags));
            if (Looper.MyLooper() == Looper.MainLooper) return false;
            answered.Wait(TimeSpan.FromSeconds(60));
            return granted || Manager.HasPermission(device);
        }
        finally
        {
            try { context.UnregisterReceiver(receiver); } catch (Java.Lang.IllegalArgumentException) { }
        }
    }

    private sealed class PermissionReceiver(Action<Intent> onAnswer) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == PermissionAction) onAnswer(intent);
        }
    }
}
