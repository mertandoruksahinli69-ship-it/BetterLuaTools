using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LuaToolsGui.Services;

/// <summary>Steam's browser chooses the endpoint; never probe another application's CDP server.</summary>
internal static class SteamCdpEndpoint
{
    internal sealed record Browser(int ProcessId, int? Port);

    internal static int SelectFreePort()
    {
        // Let Windows skip occupied/reserved ports. Do not reuse the old fixed port.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (port == 8080) return SelectFreePort();
        return port;
    }

    internal static int? ParsePort(string commandLine)
    {
        var match = Regex.Match(commandLine,
            @"(?:^|\s)""?--remote-debugging-port(?:=|\s+)(\d+)""?(?=\s|$)",
            RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups[1].Value, out int port)
            && port is >= 1024 and <= 65535 ? port : null;
    }

    internal static Browser? FindBrowser(string steamRoot)
    {
        string expected = Path.GetFullPath(Path.Combine(steamRoot, "bin", "cef", "cef.win64", "steamwebhelper.exe"));
        foreach (var process in Process.GetProcessesByName("steamwebhelper"))
        using (process)
        {
            try
            {
                if (!string.Equals(process.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase)) continue;
                string? commandLine = ReadCommandLine(process);
                if (commandLine is null || commandLine.Contains("--type=", StringComparison.Ordinal)) continue;
                return new(process.Id, ParsePort(commandLine));
            }
            catch { /* process exited or access denied; don't guess a port */ }
        }
        return null;
    }

    internal static string? ReadCommandLine(Process process)
    {
        // ProcessCommandLineInformation returns a Unicode string in our own address space, including
        // for Steam's 32-bit client. No remote memory writes or DLL injection are involved.
        NtQueryInformationProcess(process.Handle, 60, IntPtr.Zero, 0, out int length);
        if (length <= 0 || length > 1024 * 1024) return null;
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(process.Handle, 60, buffer, length, out _) != 0) return null;
            int bytes = (ushort)Marshal.ReadInt16(buffer);
            IntPtr value = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 8 : 4);
            long offset = value.ToInt64() - buffer.ToInt64();
            return offset >= 0 && offset + bytes <= length ? Marshal.PtrToStringUni(value, bytes / 2) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static bool OwnsListener(int processId, int port)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0); // IPv4, OWNER_PID_LISTENER
        if (size <= 0) return false;
        IntPtr table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, 2, 3, 0) != 0) return false;
            int count = Marshal.ReadInt32(table);
            for (int row = 0; row < count && 4L + (row + 1L) * 24 <= size; row++)
            {
                IntPtr entry = IntPtr.Add(table, 4 + row * 24);
                int localPort = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(entry, 8));
                int address = Marshal.ReadInt32(entry, 4);
                if (localPort == port && Marshal.ReadInt32(entry, 20) == processId
                    && address == BitConverter.ToInt32(IPAddress.Loopback.GetAddressBytes())) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    internal static bool GamesRunning()
    {
        try
        {
            using var apps = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\Apps");
            if (apps is null) return false;
            foreach (string name in apps.GetSubKeyNames())
            {
                using var app = apps.OpenSubKey(name);
                if (app?.GetValue("Running") is int running && running != 0) return true;
            }
            return false;
        }
        catch { return true; } // postpone automatic restarts when game state is unreadable
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass,
        IntPtr information, int length, out int returnLength);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
}

/// <summary>Migrate old/external Steam launches and recover a port lost during the launch race.</summary>
internal sealed class SteamCdpConnection
{
    internal Func<SteamCdpEndpoint.Browser?> FindBrowser { get; init; } = () => null;
    internal Func<int, int, bool> OwnsListener { get; init; } = SteamCdpEndpoint.OwnsListener;
    internal Func<bool> GamesRunning { get; init; } = SteamCdpEndpoint.GamesRunning;
    internal Func<CancellationToken, Task> Restart { get; init; } = _ => Task.CompletedTask;
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    private int? _observedPid;
    private DateTimeOffset _observedAt;
    private DateTimeOffset _lastRestart = DateTimeOffset.MinValue;
    private int _repairs;

    internal async Task<string?> GetUrlAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var browser = FindBrowser();
        if (browser is null) { _observedPid = null; return null; }
        if (browser.Port is { } port && port != 8080 && OwnsListener(browser.ProcessId, port))
        {
            _repairs = 0;
            return $"http://127.0.0.1:{port}/json";
        }
        var now = Now();
        if (_observedPid != browser.ProcessId)
        {
            _observedPid = browser.ProcessId;
            _observedAt = now;
        }
        // Give CEF time to bind. Don't interrupt games or continually restart an unhealthy client.
        if (now - _observedAt < TimeSpan.FromSeconds(10) || now - _lastRestart < TimeSpan.FromMinutes(1)
            || _repairs >= 3 || GamesRunning()) return null;
        ct.ThrowIfCancellationRequested();
        _lastRestart = now;
        _repairs++;
        await Restart(ct);
        return null;
    }
}
