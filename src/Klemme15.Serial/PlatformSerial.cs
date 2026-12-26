// Klemme15: open-source BMW diagnostics
// Copyright (C) 2026 Kindric Castro
//
// SPDX-License-Identifier: GPL-3.0-or-later

using Klemme15.Protocols.Transport;

namespace Klemme15.Serial;

/// <summary>
/// Lets a platform without classic serial ports (Android: the cable is reached through the USB host API) supply its
/// own port list and transport. Desktop builds leave both null and use System.IO.Ports.
/// </summary>
public static class PlatformSerial
{
    /// <summary>Lists the cables this platform can reach. Null: use <see cref="System.IO.Ports.SerialPort"/>.</summary>
    public static Func<IReadOnlyList<PortInfo>>? ListPorts { get; set; }

    /// <summary>Makes a transport for a port from <see cref="ListPorts"/>. Second argument: trust DSR for ignition.</summary>
    public static Func<string, bool, ITransport>? OpenPort { get; set; }

    /// <summary>What the platform knows about the adapter behind a port. Null: ask the operating system.</summary>
    public static Func<string, Klemme15.Core.CableFacts>? Inspect { get; set; }

    /// <summary>A transport for the named port: the platform's own if it has one, the serial port otherwise.</summary>
    public static ITransport Create(string port, bool trustDsr = false) =>
        OpenPort is { } open ? open(port, trustDsr) : new SerialPortTransport(port) { TrustDsrForIgnition = trustDsr };
}
