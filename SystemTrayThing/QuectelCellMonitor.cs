using System.Text.RegularExpressions;

// ReSharper disable InconsistentNaming

namespace SystemTrayThing;

using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
    private static DateTime _lastCellCheck = DateTime.MinValue;

    public static bool scanOperator = false;
    private static bool activelyScanningOperator = false;

    public static bool pendingSwitchOperator = false;
    public static bool activelySwitchingOperator = false;
    public static string pendingOperatorMccncc = "";

    private readonly string _preferredPortName;
    private readonly int _baudRate;
    private readonly bool _allowPortRediscovery;
    private readonly TimeSpan _reconnectBackoff = TimeSpan.FromSeconds(2);

    private SerialPort? _port;
    private string? _activePortName;
    private DateTime _nextReconnectUtc = DateTime.MinValue;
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

        // Best-effort initial open; PollCellularStateIfNeededAsync will retry cleanly on failure.
        _ = TryEnsurePortOpenLocked(force: true);
    }

    public async Task PollCellularStateIfNeededAsync()
    {
        if (_disposed) return;
        if ((DateTime.UtcNow - _lastCellCheck).TotalMilliseconds <= 1000) return;

        // Prevent overlapping ticks from piling up if a command takes longer than 1s.
        if (Interlocked.CompareExchange(ref _pollingInFlight, 1, 0) != 0) return;

        try
        {
            _lastCellCheck = DateTime.UtcNow;

            if (scanOperator)
            {
                scanOperator = false;
                lockableOperators = await GetAvailableOperatorsAsync();
            }

            if (pendingSwitchOperator)
            {
                pendingSwitchOperator = false;
                _ = await SwitchOperator();
            }

            _lastKnownOperator = await GetRegisteredOperatorAsync();
            _cachedQuectelState = await GetActiveCellStateAsync();
        }
        finally
        {
            Volatile.Write(ref _pollingInFlight, 0);
        }
    }

    public static QuectelNetworkState CachedQuectelState => _cachedQuectelState;

    public async Task<bool> SwitchOperator(int timeoutMs = 30000)
    {
        if (activelyScanningOperator || activelySwitchingOperator || _disposed) return false;
        activelySwitchingOperator = true;

        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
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

    public async Task<LockableOperatorSchema[]> GetAvailableOperatorsAsync(int timeoutMs = 30000)
    {
        if (activelyScanningOperator || _disposed) return [];
        activelyScanningOperator = true;

        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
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

                return [.. operators];
            }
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

        return [];
    }

    public async Task<QuectelNetworkState> GetActiveCellStateAsync(int timeoutMs = 1000)
    {
        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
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
                        int.TryParse(line.Replace("nr_band:n", "", StringComparison.OrdinalIgnoreCase), out int band))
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

    public async Task<string> GetRegisteredOperatorAsync(int timeoutMs = 1000)
    {
        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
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

        if (_port is { IsOpen: true })
        {
            return true;
        }

        if (!force && DateTime.UtcNow < _nextReconnectUtc)
        {
            return false;
        }

        ResetPortLocked();

        string? candidate = ResolvePortName();
        if (string.IsNullOrEmpty(candidate))
        {
            _nextReconnectUtc = DateTime.UtcNow + _reconnectBackoff;
            return false;
        }

        SerialPort? nextPort = null;
        try
        {
            nextPort = new SerialPort(candidate, _baudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 1000,
                WriteTimeout = 1000,
                DtrEnable = true,
                RtsEnable = true
            };
            nextPort.Open();

            _port = nextPort;
            _activePortName = candidate;
            _nextReconnectUtc = DateTime.MinValue;
            return true;
        }
        catch
        {
            DisposePortQuietly(nextPort);
            _nextReconnectUtc = DateTime.UtcNow + _reconnectBackoff;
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
        if (_port is not { IsOpen: true }) return false;

        var sb = new StringBuilder(256);
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        try
        {
            try { _port.DiscardInBuffer(); } catch { /* ignore on stale handle */ }
            _port.Write(command);

            while (DateTime.UtcNow < deadline)
            {
                _cts.Token.ThrowIfCancellationRequested();

                string chunk = _port.ReadExisting();
                if (!string.IsNullOrEmpty(chunk))
                {
                    int remaining = maxChars - sb.Length;
                    if (remaining <= 0) break;

                    sb.Append(chunk.Length <= remaining ? chunk : chunk[..remaining]);
                    if (EndsWithAtTerminal(sb, out _))
                    {
                        break;
                    }
                }
                else
                {
                    Thread.Sleep(25);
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
            // Device removed or driver wedged: tear down immediately and back off.
            ResetPortLocked();
            _nextReconnectUtc = DateTime.UtcNow + _reconnectBackoff;
            return false;
        }
    }

    private void ResetPortLocked()
    {
        SerialPort? old = _port;
        _port = null;
        _activePortName = null;
        DisposePortQuietly(old);
    }

    private static void DisposePortQuietly(SerialPort? port)
    {
        if (port is null) return;
        try { if (port.IsOpen) port.Close(); } catch { }
        try { port.Dispose(); } catch { }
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
}
