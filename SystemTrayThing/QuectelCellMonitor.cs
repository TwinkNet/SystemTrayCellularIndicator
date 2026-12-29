using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// ReSharper disable InconsistentNaming

namespace SystemTrayThing;

public enum QuectelNetworkState
{
    UNK,
    LTE,
    LTE_A,
    NR,
    NR_UC
}

public class QuectelCellMonitor : IDisposable
{
    private static readonly int[] _nrUcBands = [79, 78, 77, 41, 48, 38, 7];
    private static QuectelNetworkState _cachedQuectelState = QuectelNetworkState.UNK;
    private static string _lastKnownOperator = "Searching...";
    public static QuectelSignalQuality LastSignalQuality = new QuectelSignalQuality(null);
    public static LockableOperatorSchema[] lockableOperators = [];
    private static long _lastCellCheckTickMs;

    public static bool scanOperator = false;
    private static bool activelyScanningOperator = false;

    public static bool pendingSwitchOperator = false;
    public static bool activelySwitchingOperator = false;
    public static string pendingOperatorMccncc = "";

    private readonly string _preferredPortName;
    private readonly int _baudRate;
    private readonly bool _allowPortRediscovery;
    private readonly long _reconnectBackoffMs = 3000;

    private SafeFileHandle? _portHandle;
    private string? _activePortName;
    private long _nextReconnectTickMs;
    private int _pollingInFlight;

    private readonly SemaphoreSlim _portLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public QuectelCellMonitor(
        string portName = "COM4",
        int baudRate = 9600,
        bool allowPortRediscovery = false)
    {
        _preferredPortName = portName;
        _baudRate = baudRate;
        _allowPortRediscovery = allowPortRediscovery;

        // Best-effort initial open; polling will retry cleanly after backoff.
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            _portLock.Wait(_cts.Token);
            try
            {
                TryEnsurePortOpenLocked(force: true);
            }
            catch (OperationCanceledException) { }
            finally
            {
                try { _portLock.Release(); } catch { }
            }
        });
    }

    public async Task PollCellularStateIfNeededAsync()
    {
        if (_disposed) return;

        long now = Environment.TickCount64;
        if (_lastCellCheckTickMs != 0 && now - _lastCellCheckTickMs <= 1000) return;

        if (Interlocked.CompareExchange(ref _pollingInFlight, 1, 0) != 0) return;

        try
        {
            _lastCellCheckTickMs = now;

            await Task.Run(() =>
            {
                if (_disposed) return;

                if (scanOperator)
                {
                    scanOperator = false;
                    lockableOperators = GetAvailableOperatorsSync();
                }

                if (pendingSwitchOperator)
                {
                    pendingSwitchOperator = false;
                    _ = SwitchOperatorSync();
                }

                _lastKnownOperator = GetRegisteredOperatorSync();
                _cachedQuectelState = GetActiveCellStateSync();
            }, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Volatile.Write(ref _pollingInFlight, 0);
        }
    }

    public static QuectelNetworkState CachedQuectelState => _cachedQuectelState;

    public Task<bool> SwitchOperator(int timeoutMs = 30000)
        => Task.Run(() => SwitchOperatorSync(timeoutMs), _cts.Token);

    private bool SwitchOperatorSync(int timeoutMs = 30000)
    {
        if (activelyScanningOperator || activelySwitchingOperator || _disposed) return false;
        activelySwitchingOperator = true;

        bool lockAcquired = false;
        try
        {
            _portLock.Wait(_cts.Token);
            lockAcquired = true;

            if (string.IsNullOrEmpty(pendingOperatorMccncc)) return false;
            if (!TryEnsurePortOpenLocked(force: false)) return false;

            string cmd = $"AT+COPS=1,2,\"{pendingOperatorMccncc}\"\r";
            if (!TryWriteCommandLocked(cmd, out string response, timeoutMs, maxChars: 8192))
            {
                return false;
            }

            var sb = new StringBuilder(response);
            return EndsWithAtTerminal(sb, out bool isError) && !isError;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
            activelySwitchingOperator = false;
        }
    }

    public Task<LockableOperatorSchema[]> GetAvailableOperatorsAsync(int timeoutMs = 30000)
        => Task.Run(() => GetAvailableOperatorsSync(timeoutMs), _cts.Token);

    private LockableOperatorSchema[] GetAvailableOperatorsSync(int timeoutMs = 30000)
    {
        if (activelyScanningOperator || _disposed) return [];
        activelyScanningOperator = true;

        bool lockAcquired = false;
        try
        {
            _portLock.Wait(_cts.Token);
            lockAcquired = true;

            if (!TryEnsurePortOpenLocked(force: false)) return [];
            if (!TryWriteCommandLocked("AT+COPS=?\r", out string response, timeoutMs, maxChars: 16384))
            {
                return [];
            }

            string[] lines = response.Split("\r\n");
            var operators = new List<LockableOperatorSchema>();
            const string pattern = @"\((\d+),""([^""]+)"",""([^""]+)"",""([^""]+)""(?:,(\d+))?\)";

            foreach (string line in lines)
            {
                if (!line.StartsWith("+COPS: ", StringComparison.Ordinal)) continue;

                foreach (Match match in Regex.Matches(line, pattern))
                {
                    var op = new LockableOperatorSchema
                    {
                        Status = int.Parse(match.Groups[1].Value),
                        LongName = match.Groups[2].Value,
                        ShortName = match.Groups[3].Value,
                        NumericId = match.Groups[4].Value,
                        AccessTechnology = match.Groups[5].Success ? int.Parse(match.Groups[5].Value) : 0
                    };

                    bool dup = false;
                    foreach (var existing in operators)
                    {
                        if (existing.ToString().Equals(op.ToString(), StringComparison.Ordinal))
                        {
                            dup = true;
                            break;
                        }
                    }

                    if (!dup) operators.Add(op);
                }
            }

            return [.. operators];
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
            activelyScanningOperator = false;
        }
    }

    public Task<QuectelNetworkState> GetActiveCellStateAsync(int timeoutMs = 1000)
        => Task.Run(() => GetActiveCellStateSync(timeoutMs), _cts.Token);

    private QuectelNetworkState GetActiveCellStateSync(int timeoutMs = 1000)
    {
        bool lockAcquired = false;
        try
        {
            _portLock.Wait(_cts.Token);
            lockAcquired = true;

            if (!TryEnsurePortOpenLocked(force: false))
            {
                return QuectelNetworkState.UNK;
            }

            if (!TryWriteCommandLocked("AT^DEBUG?\r", out string response, timeoutMs, maxChars: 8192))
            {
                return QuectelNetworkState.UNK;
            }

            string[] lines = response.Split("\r\n");

            if (response.Contains("nr_band", StringComparison.OrdinalIgnoreCase))
            {
                LastSignalQuality = new QuectelNrSignalQuality(response);
                foreach (string line in lines)
                {
                    if (line.Length == 0) continue;
                    if (QcaInfo5gSchema.IsMaybeCompatibleWithSchema(line) &&
                        int.TryParse(line.Replace("nr_band:n", "", StringComparison.OrdinalIgnoreCase).Trim(), out int band))
                    {
                        foreach (int nrUcBand in _nrUcBands)
                        {
                            if (band == nrUcBand) return QuectelNetworkState.NR_UC;
                        }
                    }
                }

                return QuectelNetworkState.NR;
            }

            if (response.Contains("RAT:LTE", StringComparison.OrdinalIgnoreCase))
            {
                LastSignalQuality = new QuectelSignalQuality(response);
                int sccCount = 0;
                foreach (string line in lines)
                {
                    if (line.Length == 0) continue;
                    if (QcaInfoLteSchema.IsMaybeCompatibleWithSchema(line) &&
                        line.Contains("scell:", StringComparison.OrdinalIgnoreCase))
                    {
                        sccCount++;
                    }
                }

                return sccCount >= 2 ? QuectelNetworkState.LTE_A : QuectelNetworkState.LTE;
            }

            return QuectelNetworkState.UNK;
        }
        catch (OperationCanceledException)
        {
            return QuectelNetworkState.UNK;
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
        }
    }

    public Task<string> GetRegisteredOperatorAsync(int timeoutMs = 1000)
        => Task.Run(() => GetRegisteredOperatorSync(timeoutMs), _cts.Token);

    private string GetRegisteredOperatorSync(int timeoutMs = 1000)
    {
        bool lockAcquired = false;
        try
        {
            _portLock.Wait(_cts.Token);
            lockAcquired = true;

            if (!TryEnsurePortOpenLocked(force: false))
            {
                return _lastKnownOperator;
            }

            if (!TryWriteCommandLocked("AT+COPS=3,1\r", out _, timeoutMs / 2, maxChars: 2048))
            {
                return _lastKnownOperator;
            }

            if (!TryWriteCommandLocked("AT+COPS?\r", out string response, timeoutMs / 2, maxChars: 4096))
            {
                return _lastKnownOperator;
            }

            Match match = Regex.Match(response, @"\+COPS: \d+,\d+,\\?\""([^\""]+)\""");
            if (match.Success)
            {
                _lastKnownOperator = match.Groups[1].Value;
            }

            return _lastKnownOperator;
        }
        catch (OperationCanceledException)
        {
            return _lastKnownOperator;
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
        }
    }

    private bool TryEnsurePortOpenLocked(bool force)
    {
        if (_disposed) return false;

        if (_portHandle is { IsInvalid: false, IsClosed: false })
        {
            return true;
        }

        long now = Environment.TickCount64;
        if (!force && now < _nextReconnectTickMs)
        {
            return false;
        }

        ResetPortLocked();

        string? candidate = ResolvePortName();
        if (string.IsNullOrEmpty(candidate))
        {
            _nextReconnectTickMs = now + _reconnectBackoffMs;
            return false;
        }

        SafeFileHandle? handle = null;
        try
        {
            string devicePath = candidate.StartsWith(@"\\.\", StringComparison.Ordinal)
                ? candidate
                : $@"\\.\{candidate}";

            // Synchronous handle (no FILE_FLAG_OVERLAPPED) => zero ThreadPoolBoundOverlapped / SerialStreamAsyncResult allocations.
            handle = NativeSerial.CreateFileW(
                devicePath,
                NativeSerial.GENERIC_READ | NativeSerial.GENERIC_WRITE,
                0,
                IntPtr.Zero,
                NativeSerial.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var dcb = new NativeSerial.DCB
            {
                DCBlength = (uint)Marshal.SizeOf<NativeSerial.DCB>()
            };

            if (!NativeSerial.GetCommState(handle, ref dcb))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            dcb.BaudRate = (uint)_baudRate;
            dcb.ByteSize = 8;
            dcb.Parity = NativeSerial.NOPARITY;
            dcb.StopBits = NativeSerial.ONESTOPBIT;
            dcb.Flags |= NativeSerial.DCB_BINARY | NativeSerial.DCB_DTR_ENABLE | NativeSerial.DCB_RTS_ENABLE;

            if (!NativeSerial.SetCommState(handle, ref dcb))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var timeouts = new NativeSerial.COMMTIMEOUTS
            {
                ReadIntervalTimeout = 25,
                ReadTotalTimeoutMultiplier = 0,
                ReadTotalTimeoutConstant = 40,
                WriteTotalTimeoutMultiplier = 0,
                WriteTotalTimeoutConstant = 500
            };

            if (!NativeSerial.SetCommTimeouts(handle, ref timeouts))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            NativeSerial.PurgeComm(handle, NativeSerial.PURGE_RXCLEAR | NativeSerial.PURGE_TXCLEAR);

            _portHandle = handle;
            _activePortName = candidate;
            _nextReconnectTickMs = 0;
            return true;
        }
        catch
        {
            DisposeHandleQuietly(handle);
            _nextReconnectTickMs = Environment.TickCount64 + _reconnectBackoffMs;
            return false;
        }
    }

    private string? ResolvePortName()
    {
        string[] available = SerialPort.GetPortNames();
        if (available.Length == 0) return null;

        foreach (string p in available)
        {
            if (string.Equals(p, _preferredPortName, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return _allowPortRediscovery ? available[0] : null;
    }

    private bool TryWriteCommandLocked(string command, out string response, int timeoutMs, int maxChars)
    {
        response = string.Empty;
        SafeFileHandle? handle = _portHandle;
        if (handle is null || handle.IsInvalid || handle.IsClosed) return false;

        var sb = new StringBuilder(256);
        long deadline = Environment.TickCount64 + timeoutMs;

        try
        {
            byte[] writeBuf = Encoding.ASCII.GetBytes(command);
            if (!NativeSerial.WriteFile(handle, writeBuf, (uint)writeBuf.Length, out _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err);
            }

            byte[] readBuf = new byte[1024];
            while (Environment.TickCount64 < deadline)
            {
                _cts.Token.ThrowIfCancellationRequested();

                if (!NativeSerial.ReadFile(handle, readBuf, (uint)readBuf.Length, out uint bytesRead, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err);
                }

                if (bytesRead > 0)
                {
                    string chunk = Encoding.ASCII.GetString(readBuf, 0, (int)bytesRead);
                    int remaining = maxChars - sb.Length;
                    if (remaining <= 0) break;

                    sb.Append(chunk.Length <= remaining ? chunk : chunk[..remaining]);
                    if (EndsWithAtTerminal(sb, out _))
                    {
                        break;
                    }
                }
            }

            response = sb.ToString();
            return response.Length > 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            // Device removed, driver fault, or stale handle: tear down immediately and back off.
            ResetPortLocked();
            _nextReconnectTickMs = Environment.TickCount64 + _reconnectBackoffMs;
            return false;
        }
    }

    private void ResetPortLocked()
    {
        SafeFileHandle? old = _portHandle;
        _portHandle = null;
        _activePortName = null;
        DisposeHandleQuietly(old);
    }

    private static void DisposeHandleQuietly(SafeFileHandle? handle)
    {
        if (handle is null) return;
        try
        {
            if (!handle.IsInvalid && !handle.IsClosed)
            {
                NativeSerial.CancelIoEx(handle, IntPtr.Zero);
            }
        }
        catch { }

        try { handle.Dispose(); } catch { }
    }

    private static bool EndsWithAtTerminal(StringBuilder sb, out bool isError)
    {
        isError = false;
        int end = sb.Length - 1;
        while (end >= 0 && sb[end] is '\r' or '\n' or ' ') end--;
        if (end < 1) return false;

        if (MatchesTail(sb, end, "OK") && (end == 1 || sb[end - 2] is '\r' or '\n' or ' '))
            return true;

        if (MatchesTail(sb, end, "ERROR"))
        {
            isError = true;
            return true;
        }

        return false;
    }

    private static bool MatchesTail(StringBuilder sb, int end, string token)
    {
        int start = end - token.Length + 1;
        if (start < 0) return false;
        for (int i = 0; i < token.Length; i++)
            if (char.ToUpperInvariant(sb[start + i]) != token[i]) return false;
        return true;
    }

    public static bool ActivelyScanningOperator => activelyScanningOperator;
    public static bool ActivelySwitchingOperator => activelySwitchingOperator;
    public string LastKnownOperator => _lastKnownOperator;
    public string? ActivePortName => _activePortName;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }

        try
        {
            _portLock.Wait(TimeSpan.FromMilliseconds(500));
            ResetPortLocked();
        }
        catch { }
        finally
        {
            try { _portLock.Release(); } catch { }
        }

        try { _cts.Dispose(); } catch { }
        try { _portLock.Dispose(); } catch { }
    }

    private static class NativeSerial
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint OPEN_EXISTING = 3;

        public const byte NOPARITY = 0;
        public const byte ONESTOPBIT = 0;

        public const uint DCB_BINARY = 0x00000001;
        public const uint DCB_DTR_ENABLE = 0x00000010;
        public const uint DCB_RTS_ENABLE = 0x00001000;

        public const uint PURGE_TXCLEAR = 0x0004;
        public const uint PURGE_RXCLEAR = 0x0008;

        [StructLayout(LayoutKind.Sequential)]
        public struct DCB
        {
            public uint DCBlength;
            public uint BaudRate;
            public uint Flags;
            public ushort wReserved;
            public ushort XonLim;
            public ushort XoffLim;
            public byte ByteSize;
            public byte Parity;
            public byte StopBits;
            public sbyte XonChar;
            public sbyte XoffChar;
            public sbyte ErrorChar;
            public sbyte EofChar;
            public sbyte EvtChar;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout;
            public uint ReadTotalTimeoutMultiplier;
            public uint ReadTotalTimeoutConstant;
            public uint WriteTotalTimeoutMultiplier;
            public uint WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadFile(
            SafeFileHandle hFile,
            [Out] byte[] lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteFile(
            SafeFileHandle hFile,
            [In] byte[] lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PurgeComm(SafeFileHandle hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);
    }
}
