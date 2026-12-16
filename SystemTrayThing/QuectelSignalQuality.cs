using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SystemTrayThing;

public enum QuectelQualityRating
{
    F = -1, // No signal
    D = 0, // 0 bars
    C = 1, // 1
    B = 2, // 2
    A = 3, // 3
    S = 4, // 4
    SS = 5 // 5
}
public class QuectelSignalQuality
{

    private static int[] historicBarCounts = [.. Enumerable.Repeat(3, 25)];
    private static int historicBarCountsCounter = 0;
    private static readonly ConcurrentDictionary<string, Icon> IconCache = new();
    
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);
    
    private readonly double? _rsrp;
    private readonly double? _rsrq;
    private readonly double? _rssi;
    private readonly double? _snr;
    
    private static readonly Regex MetricsRegex = new(
        @"\blte_rsrp:(?<rsrp>[^,\r\n]+),rsrq:(?<rsrq>[^,\r\n]+)" +
        @"|\blte_rssi:(?<rssi>[^,\r\n]+),lte_snr:(?<snr>[^,\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    
    public QuectelSignalQuality(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return;

        // double? rsrp = null, rsrq = null, rssi = null, snr = null;

        foreach (Match match in MetricsRegex.Matches(input))
        {
            if (match.Groups["rsrp"].Success)
                _rsrp = ParseDbValue(match.Groups["rsrp"].Value, "dBm");

            if (match.Groups["rsrq"].Success)
                _rsrq = ParseDbValue(match.Groups["rsrq"].Value, "dB");

            if (match.Groups["rssi"].Success)
                _rssi = ParseDbValue(match.Groups["rssi"].Value, "dBm");

            if (match.Groups["snr"].Success)
                _snr = ParseDbValue(match.Groups["snr"].Value, "dB");
        }
    }

    public bool IsValid()
    {
        return _rsrp != null || _rsrq != null || _rssi != null || _snr != null;
    }
    
    private int GetBarCount()
    {
        if (!IsValid()) return 0;
        // 1. Score each metric on a 0-5 scale if present
        int? rsrpScore = _rsrp.HasValue ? ScoreRsrp(_rsrp.Value) : null;
        int? rsrqScore = _rsrq.HasValue ? ScoreRsrq(_rsrq.Value) : null;
        int? snrScore  = _snr.HasValue  ? ScoreSnr(_snr.Value)   : null;
        int? rssiScore = _rssi.HasValue ? ScoreRssi(_rssi.Value) : null;

        // 2. If we have modern LTE/5G metrics (RSRP, RSRQ, SNR), combine them
        //    and ignore RSSI (which includes background noise/interference).
        if (rsrpScore.HasValue || rsrqScore.HasValue || snrScore.HasValue)
        {
            // Determine the best available quality metric (SNR is preferred over RSRQ)
            int? qualityScore = (snrScore, rsrqScore) switch
            {
                (not null, not null) => (int)Math.Round((snrScore.Value + rsrqScore.Value) / 2.0),
                (not null, null)     => snrScore.Value,
                (null, not null)     => rsrqScore.Value,
                _                    => null
            };

            if (rsrpScore.HasValue && qualityScore.HasValue)
            {
                // Weight: 60% Signal Strength (RSRP), 40% Signal Quality (SNR/RSRQ)
                // Also cap bars if quality is terrible (e.g., high noise/congestion)
                double weighted = (rsrpScore.Value * 0.6) + (qualityScore.Value * 0.4);
                int bars = (int)Math.Round(weighted, MidpointRounding.AwayFromZero);

                // Prevent showing 4-5 bars if signal quality is severely degraded
                return Math.Min(bars, qualityScore.Value + 1);
            }

            // If only RSRP or only Quality is available
            return rsrpScore ?? qualityScore ?? 0;
        }

        // 3. Fallback to RSSI only if no LTE/5G metrics are available (e.g., legacy 2G/3G)
        return rssiScore ?? 0;
    }
    
    public Icon CurrentIcon() => GetOrLoadIcon(GetSignalRating().ToString());
    
    private static Icon GetOrLoadIcon(string imageName)
    {
        return IconCache.GetOrAdd(imageName, key => LoadPngAsIcon(key));
    }
    
    private static Icon LoadPngAsIcon(string imageName)
    {
        string filePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icons", "strength", $"{imageName.ToUpper()}.png");

        if (File.Exists(filePath))
        {
            try
            {
                using var bmp = new Bitmap(filePath);
                using var resizedBmp = new Bitmap(bmp, new Size(16, 16));
                
                IntPtr hIcon = resizedBmp.GetHicon();
                try
                {
                    using var tempIcon = Icon.FromHandle(hIcon);
                    return (Icon)tempIcon.Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
            catch
            {
                //
            }
        }

        // Fallback if image file is missing
        if (!imageName.Equals("D", StringComparison.OrdinalIgnoreCase))
        {
            return GetOrLoadIcon("D");
        }
        Console.WriteLine("Tried to load " + filePath);
        return SystemIcons.Shield;
    }

    public override bool Equals(object? obj)
    {
        if (obj is not QuectelSignalQuality) return false;
        var nt = obj as QuectelSignalQuality;
        return nt != null && nt.GetSignalRating() == this.GetSignalRating();
    }

    public QuectelQualityRating GetSignalRating()
    {
        if (!IsValid())
        {
            // InsertBarCount(0);
            return QuectelQualityRating.F;
        }
        int count = GetBarCount();
        InsertBarCount(count);
        return ScoreQuality(GetAvgBarCount());
    }

    public override string ToString()
    {
        string s = $"RSRP: {_rsrp}, RSSI: {_rssi}, RSRQ: {_rsrq}, SNR: {_snr}";
        return s;
    }

    private static QuectelQualityRating ScoreQuality(int bars) => bars switch
    {
        >= 5  => QuectelQualityRating.SS, // Excellent
        >= 4  => QuectelQualityRating.S, // Good
        >= 3 => QuectelQualityRating.A, // Fair
        >= 2 => QuectelQualityRating.B, // Poor
        >= 1 => QuectelQualityRating.C, // Very Poor
        _    => QuectelQualityRating.D  // No usable signal
    };    
    
    private static int ScoreRsrp(double rsrp) => rsrp switch
    {
        >= -85  => 5, // Excellent
        >= -95  => 4, // Good
        >= -105 => 3, // Fair
        >= -120 => 2, // Poor
        >= -135 => 1, // Very Poor / Cell Edge
        _       => 0  // No usable signal
    };

    private static int ScoreRsrq(double rsrq) => rsrq switch
    {
        >= -9   => 5, // Excellent
        >= -12  => 4, // Good
        >= -15  => 3, // Fair
        >= -18  => 2, // Poor
        >= -20  => 1, // Very Poor
        _       => 0
    };

    private static int ScoreSnr(double snr) => snr switch
    {
        >= 10   => 5, // Excellent
        >= 5   => 4, // Good
        >= 1    => 3, // Fair
        >= -3    => 2, // Poor (Your current 0.2 dB lands here)
        >= -10   => 1, // Very Poor
        _       => 0
    };

    private static int ScoreRssi(double rssi) => rssi switch
    {
        >= -65  => 5,
        >= -75  => 4,
        >= -85  => 3,
        >= -95  => 2,
        >= -105 => 1,
        _       => 0
    };

    private static double? ParseDbValue(string raw, string unit)
    {
        var cleaned = raw.Trim();
        if (cleaned.Equals("NA", StringComparison.OrdinalIgnoreCase))
            return null;

        if (cleaned.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^unit.Length].Trim();

        return double.TryParse(
            cleaned,
            NumberStyles.Float | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static void InsertBarCount(int newCount)
    {
        if (historicBarCountsCounter >= historicBarCounts.Length)
        {
            historicBarCountsCounter = 0;
        }
        historicBarCounts[historicBarCountsCounter] = newCount;
        historicBarCountsCounter++;
    }

    private static int GetAvgBarCount()
    {
        int avg = 0;
        foreach (int historicBarCount in historicBarCounts)
        {
            avg += historicBarCount;
        }
        return avg / historicBarCounts.Length;
    }
}