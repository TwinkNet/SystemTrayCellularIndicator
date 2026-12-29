using System.Text.RegularExpressions;

// ReSharper disable InconsistentNaming

namespace SystemTrayThing;

using System;
using System.IO.Ports;
using System.Text;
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
    private static readonly int[] _nrUcBands = new[] { 79, 78, 77, 41, 48, 38, 7 }; // bands roughly >2500 mhz
    private static QuectelNetworkState _cachedQuectelState = QuectelNetworkState.UNK;
    private static string _lastKnownOperator = "Searching...";
    public static QuectelSignalQuality LastSignalQuality = new QuectelSignalQuality(null);
    public static LockableOperatorSchema[] lockableOperators = [];
    private static DateTime _lastCellCheck = DateTime.MinValue;

    // Fields relating to scanning available operators
    public static bool scanOperator = false;
    private static bool activelyScanningOperator = false;

    // Fields relating to switching to a specified operator
    public static bool pendingSwitchOperator = false;
    public static bool activelySwitchingOperator = false;
    public static string pendingOperatorMccncc = "";

    private readonly SerialPort _port;
    private readonly SemaphoreSlim _portLock = new SemaphoreSlim(1, 1);

    public QuectelCellMonitor(string portName = "COM4", int baudRate = 9600)
    {
        
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = 1000,
            WriteTimeout = 1000
        };

        // Open the port once during initialization
        _port.Open();
        _port.DtrEnable = true;
        _port.RtsEnable = true;
    }

    public async Task PollCellularStateIfNeededAsync()
    {
        if ((DateTime.UtcNow - _lastCellCheck).TotalMilliseconds > 1000)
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
                bool result = await SwitchOperator();
            }
            _lastKnownOperator = await GetRegisteredOperatorAsync();
            _cachedQuectelState = await GetActiveCellStateAsync();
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
            if (!_port.IsOpen || String.IsNullOrEmpty(pendingOperatorMccncc))
            {
                return false;
            }
            _port.DiscardInBuffer();
            _port.Write("AT+COPS=1,2,\"" + pendingOperatorMccncc + "\"\r");

            var responseBuilder = new StringBuilder();
            var startTime = DateTime.UtcNow;
            while ((DateTime.UtcNow - startTime).TotalMilliseconds < timeoutMs)
            {
                if (responseBuilder.Capacity > 8192)
                {
                    break;
                }
                await Task.Delay(1, _cts.Token);

                string chunk = _port.ReadExisting();
                if (!string.IsNullOrEmpty(chunk))
                {
                    responseBuilder.Append(chunk);
                    EndsWithAtTerminal(responseBuilder, out bool err);
                    if (!err)
                    {
                        return true;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
        }
        catch
        {
            // Driver busy, port locked, or device disconnected
        }
        finally
        {
            // Always release the lock so the next 700ms tick can proceed
            if (lockAcquired) _portLock.Release();
            activelySwitchingOperator = false;
        }

        return false;
    }

    public async Task<LockableOperatorSchema[]> GetAvailableOperatorsAsync(int timeoutMs = 30000)
    {
        if (activelyScanningOperator || _disposed) return [];
        activelyScanningOperator = true;
        // Wait asynchronously if another call is currently using the port

        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
            lockAcquired = true;
            if (!_port.IsOpen)
            {
                return [];
            }

            // Clear out any stale data from previous polling cycles before sending a new command
            _port.DiscardInBuffer();
            _port.Write("AT+COPS=?\r");
            var responseBuilder = new StringBuilder();
            var startTime = DateTime.UtcNow;
            while ((DateTime.UtcNow - startTime).TotalMilliseconds < timeoutMs)
            {
                if (responseBuilder.Capacity > 8192)
                {
                    break;
                }
                await Task.Delay(1, _cts.Token);

                string chunk = _port.ReadExisting();
                if (!string.IsNullOrEmpty(chunk))
                {
                    responseBuilder.Append(chunk);
                    if (EndsWithAtTerminal(responseBuilder, out _))
                    {
                        break;
                    }
                }
            }
            string response = responseBuilder.ToString();
            string[] lines = response.Split("\r\n");
            List<LockableOperatorSchema> operators = new List<LockableOperatorSchema>();
            string pattern = @"\((\d+),""([^""]+)"",""([^""]+)"",""([^""]+)""(?:,(\d+))?\)"; // slop
            foreach (string line in lines)
            {
                if (line.StartsWith("+COPS: "))
                {
                    MatchCollection matches = Regex.Matches(line, pattern);

                    foreach (Match match in matches)
                    {
                        var op = new LockableOperatorSchema()
                        {
                            Status = int.Parse(match.Groups[1].Value),
                            LongName = match.Groups[2].Value,
                            ShortName = match.Groups[3].Value,
                            NumericId = match.Groups[4].Value
                        };
                        // Group 5 contains the Access Technology (AcT) if present
                        if (match.Groups[5].Success)
                        {
                            op.AccessTechnology = int.Parse(match.Groups[5].Value);
                        }
                        bool dup = false;
                        foreach (LockableOperatorSchema lockableOperatorSchema in operators)
                        {
                            if (lockableOperatorSchema.ToString().Equals(op.ToString()))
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
        }
        catch
        {
            // bleh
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
            if (!_port.IsOpen)
            {
                Console.WriteLine("QuectelNetworkState.UNK : Port wasn't open");
                return QuectelNetworkState.UNK;
            }

            _port.DiscardInBuffer();
            _port.Write("AT^DEBUG?\r");
            var responseBuilder = new StringBuilder();
            var startTime = DateTime.UtcNow;
            while ((DateTime.UtcNow - startTime).TotalMilliseconds < timeoutMs)
            {
                if (responseBuilder.Capacity > 8192)
                {
                    break;
                }
                await Task.Delay(10, _cts.Token); // probably useless wait
                string chunk = _port.ReadExisting();
                if (!string.IsNullOrEmpty(chunk))
                {
                    responseBuilder.Append(chunk);
                    if (EndsWithAtTerminal(responseBuilder, out _))
                    {
                        break;
                    }
                }
            }

            string response = responseBuilder.ToString();
            string[] lines = response.Split("\r\n");

            if (response.Contains("nr_band", StringComparison.OrdinalIgnoreCase))
            {
                LastSignalQuality = new QuectelNrSignalQuality(response);
                foreach (string line in lines)
                {
                    if (line.Equals("")) continue;
                    if (QcaInfo5gSchema.IsMaybeCompatibleWithSchema(line))
                    {
                        int band = int.Parse(line.Replace("nr_band:n", ""));
                        foreach (var nrUcBand in _nrUcBands)
                        {
                            if (band == nrUcBand)
                            {
                                return QuectelNetworkState.NR_UC;
                            }
                        }
                    }
                }

                return QuectelNetworkState.NR;
            }
            else if (response.Contains("RAT:LTE", StringComparison.OrdinalIgnoreCase))
            {
                LastSignalQuality = new QuectelSignalQuality(response);
                int sccCount = 0;
                foreach (string line in lines)
                {
                    if (line.Equals("")) continue;
                    if (QcaInfoLteSchema.IsMaybeCompatibleWithSchema(line))
                    {
                        if (line.Contains("scell:")) sccCount++;
                    }
                }

                if (sccCount >= 2)
                {
                    return QuectelNetworkState.LTE_A;
                }

                return QuectelNetworkState.LTE;
            }
            Console.WriteLine("QuectelNetworkState.UNK : " + response);
        }
        catch(Exception e)
        {
            Console.WriteLine(e.ToString());
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
        }

        Console.WriteLine("QuectelNetworkState.UNK : Failed, end of branch");
        return QuectelNetworkState.UNK;
    }

    public async Task<string> GetRegisteredOperatorAsync(int timeoutMs = 1000)
    {
        bool lockAcquired = false;
        try
        {
            await _portLock.WaitAsync(_cts.Token);
            lockAcquired = true;
            if (!_port.IsOpen)
            {
                return _lastKnownOperator;
            }
            _port.DiscardInBuffer();
            _port.Write("AT+COPS=3,1\r");
            _port.Write("AT+COPS?\r");
            var responseBuilder = new StringBuilder();
            var startTime = DateTime.UtcNow;
            while ((DateTime.UtcNow - startTime).TotalMilliseconds < timeoutMs)
            {
                if (responseBuilder.Capacity > 8192)
                {
                    break;
                }
                await Task.Delay(10, _cts.Token);
                string chunk = _port.ReadExisting();
                if (!string.IsNullOrEmpty(chunk))
                {
                    responseBuilder.Append(chunk);
                    if (EndsWithAtTerminal(responseBuilder, out _))
                    {
                        break;
                    }
                }
            }
            string response = responseBuilder.ToString();
            var match = Regex.Match(response, @"\+COPS: \d+,\d+,\\?\""([^\""]+)\""");
            if (match.Success) _lastKnownOperator = match.Groups[1].Value;
            return _lastKnownOperator;
        }
        catch
        {
            // 
        }
        finally
        {
            if (lockAcquired) _portLock.Release();
        }

        return _lastKnownOperator;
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

    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }

        try
        {
            if (_port.IsOpen)
                _port.Close();
            _port.Dispose();
        }
        catch { }

        try { _cts.Dispose(); } catch { }
        try { _portLock.Dispose(); } catch { }
    }
}