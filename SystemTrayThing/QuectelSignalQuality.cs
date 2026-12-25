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

    private static int[] historicBarCounts = [.. Enumerable.Repeat(3, 10)];
    private static int historicBarCountsCounter = 0;
    private static readonly ConcurrentDictionary<string, Icon> IconCache = new();
    
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);
    
    private protected double? Rsrp;
    private protected double? Rsrq;
    private protected double? Rssi;
    private protected double? Snr;
    // private protected bool InsertedIntoHistory = false;
    
    private static readonly object HistoryLock = new();
    private static readonly object IconLoadLock = new();
    
    private static readonly Regex PcellBlockRegex = new(
        @"^pcell\s*:.*?(?=^scell\s*:|\z)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Singleline);

    private static readonly Regex LteRegex = new(
        @"\blte_rsrp:(?<rsrp>[^,\r\n]+),rsrq:(?<rsrq>[^,\r\n]+)" +
        @"|\blte_rssi:(?<rssi>[^,\r\n]+),lte_snr:(?<snr>[^,\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    
    private protected static readonly Regex NrRegex = new(
        @"\bnr_rsrp:(?<rsrp>[^\s,\r\n]+)" +
        @"|\bnr_rsrq:(?<rsrq>[^\r\n]+)" +
        @"|\bnr_snr:(?<snr>[^\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    
    public QuectelSignalQuality(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return;

        var pcellMatch = PcellBlockRegex.Match(input);
        if (!pcellMatch.Success)
            return;

        var pcellBlock = pcellMatch.Value;

        foreach (Match match in LteRegex.Matches(pcellBlock))
        {
            if (match.Groups["rsrp"].Success)
                Rsrp = ParseDbValue(match.Groups["rsrp"].Value, "dBm");

            if (match.Groups["rsrq"].Success)
                Rsrq = ParseDbValue(match.Groups["rsrq"].Value, "dB");

            if (match.Groups["rssi"].Success)
                Rssi = ParseDbValue(match.Groups["rssi"].Value, "dBm");

            if (match.Groups["snr"].Success)
                Snr = ParseDbValue(match.Groups["snr"].Value, "dB");
        }
    }

    public bool IsValid()
    {
        return Rsrp != null || Rsrq != null || Rssi != null || Snr != null;
    }
    
    private int GetBarCount()
    {
        if (!IsValid()) return 0;
        // 1. Score each metric on a 0-5 scale if present
        int? rsrpScore = Rsrp.HasValue ? ScoreRsrp(Rsrp.Value) : null;
        int? rsrqScore = Rsrq.HasValue ? ScoreRsrq(Rsrq.Value) : null;
        int? snrScore  = Snr.HasValue  ? ScoreSnr(Snr.Value)   : null;
        int? rssiScore = Rssi.HasValue ? ScoreRssi(Rssi.Value) : null;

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
        string key = imageName.ToUpperInvariant();
        if (IconCache.TryGetValue(key, out Icon? cached))
            return cached;

        lock (IconLoadLock)
        {
            if (IconCache.TryGetValue(key, out cached))
                return cached;

            Icon loaded = LoadPngAsIconCore(key);
            IconCache[key] = loaded;
            return loaded;
        }
    }
    
    private static Icon LoadPngAsIconCore(string imageName)
    {
        string filePath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "icons", "strength", $"{imageName}.png");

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
                // Fall through
            }
        }

        if (!string.Equals(imageName, "D", StringComparison.OrdinalIgnoreCase))
            return GetOrLoadIcon("D");

        return SystemIcons.Shield;
    }
    
    public override bool Equals(object? obj)
    {
        if (obj is not QuectelSignalQuality other) return false;
        return ComputeRating(recordHistory: false) == other.ComputeRating(recordHistory: false);
    }

    public QuectelQualityRating GetSignalRating() => ComputeRating(recordHistory: true);
    
    private QuectelQualityRating ComputeRating(bool recordHistory)
    {
        if (!IsValid())
            return QuectelQualityRating.F;

        int count = GetBarCount();
        lock (HistoryLock)
        {
            if (recordHistory)
            {
                if (historicBarCountsCounter >= historicBarCounts.Length)
                    historicBarCountsCounter = 0;

                historicBarCounts[historicBarCountsCounter++] = count;
            }

            int sum = 0;
            for (int i = 0; i < historicBarCounts.Length; i++)
                sum += historicBarCounts[i];

            return ScoreQuality(sum / historicBarCounts.Length);
        }
    }

    public override string ToString()
    {
        string s = $"RSRP: {Rsrp}, RSSI: {Rssi}, RSRQ: {Rsrq}, SNR: {Snr}";
        return s;
    }

    private protected static QuectelQualityRating ScoreQuality(int bars) => bars switch
    {
        >= 5  => QuectelQualityRating.SS, // Excellent
        >= 4  => QuectelQualityRating.S, // Good
        >= 3 => QuectelQualityRating.A, // Fair
        >= 2 => QuectelQualityRating.B, // Poor
        >= 1 => QuectelQualityRating.C, // Very Poor
        _    => QuectelQualityRating.D  // No usable signal
    };    
    
    private protected virtual int ScoreRsrp(double rsrp) => rsrp switch
    {
        >= -85  => 5, // Excellent
        >= -90  => 4, // Good
        >= -95 => 3, // Fair
        >= -100 => 2, // Poor
        >= -110 => 1, // Very Poor / Cell Edge
        _       => 0  // No usable signal
    };

    private protected virtual int ScoreRsrq(double rsrq) => rsrq switch
    {
        >= -9   => 5, // Excellent
        >= -12  => 4, // Good
        >= -15  => 3, // Fair
        >= -18  => 2, // Poor
        >= -20  => 1, // Very Poor
        _       => 0
    };

    private protected virtual int ScoreSnr(double snr) => snr switch
    {
        >= 20   => 5, // Excellent
        >= 15   => 4, // Good
        >= 10   => 3, // Fair
        >= 0    => 2, // Poor (Your current 0.2 dB lands here)
        >= -8   => 1, // Very Poor
        _       => 0
    };

    private protected virtual int ScoreRssi(double rssi) => rssi switch
    {
        >= -65  => 5,
        >= -75  => 4,
        >= -85  => 3,
        >= -95  => 2,
        >= -105 => 1,
        _       => 0
    };

    private protected static double? ParseDbValue(string raw, string unit)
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

    private void InsertBarCount(int newCount)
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

public class QuectelNrSignalQuality : QuectelSignalQuality
{
    public QuectelNrSignalQuality(string input) : base(input)
    {
        if (string.IsNullOrWhiteSpace(input)) return;
        foreach (Match match in NrRegex.Matches(input))
        {
            if (match.Groups["rsrp"].Success)
                Rsrp = ParseDbValue(match.Groups["rsrp"].Value, "dBm");

            if (match.Groups["rsrq"].Success)
                Rsrq = ParseDbValue(match.Groups["rsrq"].Value, "dB");

            if (match.Groups["rssi"].Success)
                Rssi = ParseDbValue(match.Groups["rssi"].Value, "dBm");

            if (match.Groups["snr"].Success)
                Snr = ParseDbValue(match.Groups["snr"].Value, "dB");
        }
    }
    
    private protected override int ScoreRsrp(double rsrp) => rsrp switch
    {
        >= -85  => 5, // Excellent
        >= -90  => 4, // Good
        >= -100 => 3, // Fair
        >= -105 => 2, // Poor
        >= -107 => 1, // Very Poor / Cell Edge
        _       => 0  // No usable signal
    };

    private protected override int ScoreRsrq(double rsrq) => rsrq switch
    {
        >= -10   => 5, // Excellent
        >= -13  => 4, // Good
        >= -17  => 3, // Fair
        >= -20  => 2, // Poor
        >= -25  => 1, // Very Poor
        _       => 0
    };

    private protected override int ScoreSnr(double snr) => snr switch
    {
        >= 20   => 5, // Excellent
        >= 15   => 4, // Good
        >= 10   => 3, // Fair
        >= 0    => 2, // Poor (Your current 0.2 dB lands here)
        >= -8   => 1, // Very Poor
        _       => 0
    };

    private protected override int ScoreRssi(double rssi) => rssi switch
    {
        _       => 5 // not used in NR
    };
    
    public override string ToString()
    {
        string s = $"RSRP: {Rsrp}, RSRQ: {Rsrq}, SNR: {Snr}";
        return s;
    }
    
}