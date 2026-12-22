// NQZeroGammaWalls - NinjaTrader 8 indicator
// Zero gamma (gamma flip), call wall, put wall and a "transition band" for NQ/MNQ,
// computed from the free Cboe delayed option chain for NDX (or QQQ) and re-evaluated
// against the LIVE NQ price on every bar close.
//
// Install: copy this file to  Documents\NinjaTrader 8\bin\Custom\Indicators\
//          open New > NinjaScript Editor, press F5 to compile, then add "NQZeroGammaWalls" to an NQ chart.
//
// Notes:
//  - Cboe data is ~15 min delayed. Open interest is a once-a-day number anyway; only the IVs are delayed.
//    The gamma profile is recomputed on every bar using the live NQ price, so the levels move in real time.
//  - Sign convention (standard GEX assumption): dealers long calls (+), short puts (-).
//  - Levels are only computed live (no historical chain). Every computed value is appended to a CSV in
//    Documents\NinjaTrader 8\, and reloaded on startup, so the band history builds up day after day.
//  - Not affiliated with DeepCharts; this is an independent approximation of the idea.

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Xml.Serialization;

using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
using NinjaTrader.NinjaScript.Indicators;
using NinjaTrader.NinjaScript.Indicators.giuli13;
#endregion

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public class NQZeroGammaWalls : Indicator
    {
        #region Private types and fields
        private class OptionRow
        {
            public double Strike;
            public double Iv;
            public double Oi;
            public double Vol;     // today's traded volume (cumulative, delayed)
            public bool IsCall;
            public DateTime ExpiryUtc;
        }

        private class ChainSnapshot
        {
            public List<OptionRow> Rows;
            public double UnderlyingPrice;
            public DateTime QuoteTimeUtc;
            public string QuoteRaw = "n/a";
        }

        private class Levels
        {
            public double Zg = double.NaN, Cw = double.NaN, Pw = double.NaN, NetGex = double.NaN;
            public double Mid = double.NaN, UpOff = double.NaN, LoOff = double.NaN;   // dynamic band (underlying units)
            public string BandExpiry = "n/a";
            public int Contracts;
        }

        private const double Multiplier = 100.0;
        private const int GridSteps = 60; // grid = 2*GridSteps+1 points

        private static readonly Regex OptRx = new Regex("\\{[^{}]*?\"option\"\\s*:\\s*\"([A-Z0-9]+)\"[^{}]*\\}", RegexOptions.Compiled);
        private static readonly Regex IvRx = new Regex("\"iv\"\\s*:\\s*(-?[0-9.eE+\\-]+)", RegexOptions.Compiled);
        private static readonly Regex OiRx = new Regex("\"open_interest\"\\s*:\\s*(-?[0-9.eE+\\-]+)", RegexOptions.Compiled);
        private static readonly Regex VolRx = new Regex("\"volume\"\\s*:\\s*(-?[0-9.eE+\\-]+)", RegexOptions.Compiled);
        private static readonly Regex PriceRx = new Regex("\"current_price\"\\s*:\\s*(-?[0-9.]+)", RegexOptions.Compiled);
        private static readonly Regex TsRx = new Regex("\"timestamp\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        private volatile ChainSnapshot snapshot;
        private ChainSnapshot convSnapshot;          // snapshot the conversion (basis/ratio) was computed for
        private volatile bool fetching;
        private volatile bool blocked;
        private DateTime lastFetchStartUtc = DateTime.MinValue;
        private volatile string lastError;
        private string convDebug = "";
        private double conv = double.NaN;            // NDX: basis (NQ - NDX). QQQ: ratio (NQ / QQQ)
        private TimeZoneInfo etZone;
        private TimeZoneInfo chartZone;
        private SortedList<DateTime, double[]> history;
        private int histIdx;
        private string logPath;
        private int bandRunStart = -1;
        private double emaMid = double.NaN, emaUpOff = double.NaN, emaLoOff = double.NaN;
        private bool bandActive = true;   // false outside the cash session when 'cash session only' is on
        #endregion

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Dynamic gamma band, zero gamma and call/put walls for NQ from Cboe NDX/QQQ option chains.";
                Name = "NQZeroGammaWalls";
                Calculate = Calculate.OnBarClose;
                IsOverlay = true;
                DisplayInDataBox = true;
                DrawOnPricePanel = true;
                PaintPriceMarkers = true;
                IsSuspendedWhileInactive = false;
                ScaleJustification = ScaleJustification.Right;

                UseQQQ = false;
                ZeroDteOnly = false;
                MaxDaysToExpiry = 45;
                RefreshMinutes = 5;
                RiskFreeRate = 0.04;
                GridRangePct = 6.0;
                ManualBasisOrRatio = 0.0;
                BandNearestExpiryOnly = true;
                BandWidthMult = 1.0;
                BandSmoothing = 5;
                BandHorizonMinutes = 60;
                BandCoverage = 40;
                BandWeightByVolume = true;
                BandRthOnly = true;
                IsAutoScale = false;   // far lines (zero gamma, walls) must not squeeze the candles
                ShowZeroGammaWalls = true;
                ShowBand = true;
                BandOpacity = 35;
                ShowStatusText = true;
                WriteLog = true;

                PositiveBrush = Brushes.DodgerBlue;
                NegativeBrush = Brushes.OrangeRed;
                BandBrush = Brushes.SteelBlue;

                AddPlot(new Stroke(Brushes.DodgerBlue, 2), PlotStyle.Line, "ZeroGamma");
                AddPlot(new Stroke(Brushes.LimeGreen, DashStyleHelper.Dash, 2), PlotStyle.Line, "CallWall");
                AddPlot(new Stroke(Brushes.Red, DashStyleHelper.Dash, 2), PlotStyle.Line, "PutWall");
                AddPlot(new Stroke(Brushes.LightSkyBlue, 1), PlotStyle.Line, "BandUpper");
                AddPlot(new Stroke(Brushes.LightSkyBlue, 1), PlotStyle.Line, "BandLower");
                AddPlot(new Stroke(Brushes.LightSkyBlue, DashStyleHelper.Dot, 1), PlotStyle.Line, "BandCenter");
            }
            else if (State == State.DataLoaded)
            {
                etZone = FindEasternZone();
                chartZone = Core.Globals.GeneralOptions.TimeZoneInfo;
                FreezeBrush(PositiveBrush);
                FreezeBrush(NegativeBrush);
                FreezeBrush(BandBrush);

                string file = "NQZeroGamma_v3_" + (UseQQQ ? "QQQ" : "NDX") + "_" + (ZeroDteOnly ? "0DTE" : MaxDaysToExpiry + "D")
                              + (BandNearestExpiryOnly ? "_near" : "_all") + ".csv";
                logPath = Path.Combine(Core.Globals.UserDataDir, file);
                LoadHistory();
            }
            else if (State == State.Realtime)
            {
                StartFetch();
            }
        }

        public override string DisplayName
        {
            get { return "NQ Zero Gamma Walls"; }
        }

        protected override void OnBarUpdate()
        {
            if (State == State.Historical)
            {
                ApplyHistory();
                return;
            }

            // ---- realtime ----
            if (!fetching && (DateTime.UtcNow - lastFetchStartUtc).TotalMinutes >= RefreshMinutes)
                StartFetch();

            ChainSnapshot s = snapshot;
            if (s == null)
            {
                SetLevelsNq(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                Status(lastError != null ? "Cboe fetch error: " + lastError : "Loading Cboe option chain...");
                return;
            }

            if (!ReferenceEquals(s, convSnapshot))
            {
                if (!TryUpdateConversion(s))
                {
                    SetLevelsNq(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                    string msg = "Cannot compute " + (UseQQQ ? "ratio" : "basis") + ": " + convDebug
                                 + string.Format(CultureInfo.InvariantCulture, " | {0} {1:F2} from Cboe", UseQQQ ? "QQQ" : "NDX", s.UnderlyingPrice)
                                 + " | set 'Manual basis/ratio' to bypass.";
                    Status(msg);
                    Print("NQZeroGammaWalls: " + msg);
                    return;
                }
                convSnapshot = s;
            }

            double spotU = UseQQQ ? Close[0] / conv : Close[0] - conv;
            Levels lv = ComputeLevels(s, spotU, DateTime.UtcNow);

            // smooth the dynamic band (EMA over bars) so it drifts like the DeepCharts band instead of jumping
            // cash session only: no band outside 9:30-16:00 ET, and a fresh start every morning (like a VWAP)
            bandActive = !BandRthOnly || IsCashSession(BarTimeUtc());
            if (!bandActive)
            {
                emaMid = emaUpOff = emaLoOff = double.NaN;
                lv.Mid = lv.UpOff = lv.LoOff = double.NaN;
            }

            if (!double.IsNaN(lv.Mid) && !double.IsNaN(lv.UpOff) && !double.IsNaN(lv.LoOff))
            {
                double a = 2.0 / (BandSmoothing + 1.0);
                emaMid = double.IsNaN(emaMid) ? lv.Mid : emaMid + a * (lv.Mid - emaMid);
                emaUpOff = double.IsNaN(emaUpOff) ? lv.UpOff : emaUpOff + a * (lv.UpOff - emaUpOff);
                emaLoOff = double.IsNaN(emaLoOff) ? lv.LoOff : emaLoOff + a * (lv.LoOff - emaLoOff);
            }

            double zg = ToNq(lv.Zg), cw = ToNq(lv.Cw), pw = ToNq(lv.Pw);
            double mid = ToNq(emaMid);
            double scale = UseQQQ ? conv : 1.0;   // offsets are in underlying units
            double up = mid + emaUpOff * BandWidthMult * scale;
            double lo = mid - emaLoOff * BandWidthMult * scale;
            SetLevelsNq(zg, cw, pw, up, lo, mid);

            if (WriteLog && (!double.IsNaN(zg) || !double.IsNaN(mid)))
                AppendLog(BarTimeUtc(), zg, cw, pw, up, lo, mid);

            DateTime quoteEt = TimeZoneInfo.ConvertTimeFromUtc(s.QuoteTimeUtc, etZone);
            string txt = string.Format(CultureInfo.InvariantCulture,
                "Band {9} / {10} ({11} pts, exp {12}) | 0-Gamma {0} | Call wall {1} | Put wall {2} | Net GEX {3} $/1% | {4} {5:F2} | Cboe {6:HH:mm} ET (delayed) | {7} contracts{8}",
                Fmt(zg), Fmt(cw), Fmt(pw),
                double.IsNaN(lv.NetGex) ? "n/a" : (lv.NetGex / 1e9).ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + "B",
                UseQQQ ? "ratio" : "basis", conv, quoteEt, lv.Contracts,
                double.IsNaN(lv.Zg) ? " | no flip inside grid range" : "",
                Fmt(lo), Fmt(up),
                double.IsNaN(up - lo) ? "n/a" : (up - lo).ToString("F0", CultureInfo.InvariantCulture),
                lv.BandExpiry);
            if (lastError != null) txt += " | last refresh failed: " + lastError;
            Status(txt);
        }

        #region Data fetch and parsing
        private void StartFetch()
        {
            if (fetching || blocked) return;
            fetching = true;
            lastFetchStartUtc = DateTime.UtcNow;
            string url = UseQQQ
                ? "https://cdn-api.cboe.com/api/global/delayed_quotes/options/QQQ.json"
                : "https://cdn-api.cboe.com/api/global/delayed_quotes/options/_NDX.json";

            Task.Run(() =>
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    string json;
                    using (var wc = new BrowserWebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        // Cboe's CDN rejects requests that don't look like they come from the cboe.com web page
                        wc.Headers[HttpRequestHeader.UserAgent] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
                        wc.Headers[HttpRequestHeader.Accept] = "application/json, text/plain, */*";
                        wc.Headers[HttpRequestHeader.AcceptLanguage] = "en-US,en;q=0.9";
                        wc.Headers[HttpRequestHeader.Referer] = "https://www.cboe.com/";
                        wc.Headers["Origin"] = "https://www.cboe.com";
                        json = wc.DownloadString(url);
                    }
                    snapshot = Parse(json);
                    lastError = null;
                }
                catch (WebException wex)
                {
                    var resp = wex.Response as HttpWebResponse;
                    int code = resp != null ? (int)resp.StatusCode : 0;
                    lastError = (code != 0 ? "HTTP " + code + " " : "") + wex.Message + " (" + url + ")";
                    // 403/429 = blocked or rate-limited: stop for the whole session so the block is not extended
                    if (code == 403 || code == 429)
                    {
                        blocked = true;
                        lastError += " - requests STOPPED until the indicator is reloaded. Wait until cboe.com opens in your browser.";
                    }
                    Print("NQZeroGammaWalls: " + lastError);
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    Print("NQZeroGammaWalls: " + lastError);
                }
                finally
                {
                    fetching = false;
                }
            });
        }

        // WebClient that accepts gzip/deflate like a browser does
        private class BrowserWebClient : WebClient
        {
            protected override WebRequest GetWebRequest(Uri address)
            {
                var req = base.GetWebRequest(address) as HttpWebRequest;
                if (req != null)
                {
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    req.Timeout = 60000;
                }
                return req;
            }
        }

        private ChainSnapshot Parse(string json)
        {
            var snap = new ChainSnapshot { Rows = new List<OptionRow>() };

            Match pm = PriceRx.Match(json);
            if (!pm.Success) throw new Exception("current_price not found in Cboe response");
            snap.UnderlyingPrice = double.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture);

            // Quote time. If the timestamp carries a zone (Z or +hh:mm) it is used as-is, otherwise it is read as New York time.
            // If it is missing or not plausible (in the future, or older than 4 days) assume "now - 15 min".
            snap.QuoteTimeUtc = DateTime.UtcNow.AddMinutes(-15);
            Match tm = TsRx.Match(json);
            if (tm.Success)
            {
                string raw = tm.Groups[1].Value.Trim();
                snap.QuoteRaw = raw;
                bool hasZone = raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(raw, @"[+-]\d{2}:?\d{2}$");
                DateTime parsed;
                DateTime? utc = null;
                if (hasZone)
                {
                    if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out parsed))
                        utc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                }
                else if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                {
                    utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), etZone);
                }

                if (utc.HasValue)
                {
                    double ageMin = (DateTime.UtcNow - utc.Value).TotalMinutes;
                    if (ageMin > -5 && ageMin < 4 * 24 * 60)
                        snap.QuoteTimeUtc = utc.Value;
                }
            }

            foreach (Match om in OptRx.Matches(json))
            {
                // OCC-style symbol: ROOT + YYMMDD + C/P + strike*1000 (8 digits), e.g. NDXP261218C21000000
                string sym = om.Groups[1].Value;
                int n = sym.Length;
                if (n < 16) continue;

                string root = sym.Substring(0, n - 15);
                DateTime exp;
                if (!DateTime.TryParseExact(sym.Substring(n - 15, 6), "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out exp))
                    continue;
                char cp = sym[n - 9];
                long strikeRaw;
                if (!long.TryParse(sym.Substring(n - 8), NumberStyles.None, CultureInfo.InvariantCulture, out strikeRaw))
                    continue;

                double iv = Num(IvRx, om.Value);
                double oi = Num(OiRx, om.Value);
                double vol = Num(VolRx, om.Value);
                if (double.IsNaN(oi)) oi = 0;
                if (double.IsNaN(vol)) vol = 0;
                if (double.IsNaN(iv) || iv <= 0 || (oi <= 0 && vol <= 0)) continue;
                if (iv > 3.0) iv /= 100.0; // in case IV is ever given in percent

                // NDX monthlies (root "NDX") are AM-settled -> treat as expiring at the open. NDXP / QQQ expire at 16:00 ET.
                bool amSettled = root == "NDX";
                DateTime expEt = DateTime.SpecifyKind(exp.Date + (amSettled ? new TimeSpan(9, 30, 0) : new TimeSpan(16, 0, 0)), DateTimeKind.Unspecified);

                snap.Rows.Add(new OptionRow
                {
                    Strike = strikeRaw / 1000.0,
                    Iv = iv,
                    Oi = oi,
                    Vol = vol,
                    IsCall = cp == 'C',
                    ExpiryUtc = TimeZoneInfo.ConvertTimeToUtc(expEt, etZone)
                });
            }

            if (snap.Rows.Count == 0) throw new Exception("no option rows parsed from Cboe response");
            return snap;
        }

        private static double Num(Regex rx, string s)
        {
            Match m = rx.Match(s);
            double v;
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                return v;
            return double.NaN;
        }
        #endregion

        #region NDX/QQQ <-> NQ conversion
        private bool TryUpdateConversion(ChainSnapshot s)
        {
            if (ManualBasisOrRatio != 0)
            {
                conv = ManualBasisOrRatio;
                return true;
            }

            // Compare the delayed NDX/QQQ price with the NQ price at the SAME moment.
            DateTime refEt = RthReference(TimeZoneInfo.ConvertTimeFromUtc(s.QuoteTimeUtc, etZone));
            DateTime refLocal = TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(refEt, DateTimeKind.Unspecified), etZone, chartZone);

            // never look past the last processed bar
            DateTime lastBarTime = Bars.GetTime(CurrentBar);
            if (refLocal > lastBarTime) refLocal = lastBarTime;

            int idx = Bars.GetBar(refLocal);
            if (idx > CurrentBar) idx = CurrentBar;
            if (idx < 0)
            {
                convDebug = "no bar found for " + refLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                return false;
            }
            double gapMin = Math.Abs((Bars.GetTime(idx) - refLocal).TotalMinutes);
            if (gapMin > 30)
            {
                convDebug = string.Format(CultureInfo.InvariantCulture,
                    "Cboe ts '{0}' -> chart time {1:yyyy-MM-dd HH:mm}, nearest bar {2:yyyy-MM-dd HH:mm} ({3:F0} min away), first chart bar {4:yyyy-MM-dd HH:mm}",
                    s.QuoteRaw, refLocal, Bars.GetTime(idx), gapMin, Bars.GetTime(0));
                return false;
            }

            double nq = Bars.GetClose(idx);
            if (nq <= 0 || s.UnderlyingPrice <= 0)
            {
                convDebug = "invalid prices: NQ " + nq + ", underlying " + s.UnderlyingPrice;
                return false;
            }

            // sanity check: NQ - NDX basis is normally within a few hundred points
            if (!UseQQQ && Math.Abs(nq - s.UnderlyingPrice) > 1500)
            {
                convDebug = string.Format(CultureInfo.InvariantCulture, "basis looks wrong: NQ {0:F2} vs NDX {1:F2}", nq, s.UnderlyingPrice);
                return false;
            }

            conv = UseQQQ ? nq / s.UnderlyingPrice : nq - s.UnderlyingPrice;
            return true;
        }

        // Outside regular hours the Cboe "current_price" is the 16:00 ET close, so use that moment for the basis.
        private static DateTime RthReference(DateTime et)
        {
            DateTime open = et.Date.AddHours(9.5), close = et.Date.AddHours(16);
            bool weekday = et.DayOfWeek != DayOfWeek.Saturday && et.DayOfWeek != DayOfWeek.Sunday;
            if (weekday && et >= open && et <= close) return et;

            DateTime d = et >= close ? et.Date : et.Date.AddDays(-1);
            while (d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday) d = d.AddDays(-1);
            return d.AddHours(16);
        }

        private double ToNq(double x)
        {
            if (double.IsNaN(x) || double.IsNaN(conv)) return double.NaN;
            return UseQQQ ? x * conv : x + conv;
        }
        #endregion

        #region Gamma math
        private Levels ComputeLevels(ChainSnapshot s, double spot, DateTime nowUtc)
        {
            var res = new Levels();
            if (spot <= 0) return res;

            DateTime nowEt = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, etZone);
            double minT = 15.0 / (365.0 * 24.0 * 60.0); // floor at 15 minutes so 0DTE gamma doesn't explode

            var rows = new List<OptionRow>();
            var ts = new List<double>();
            foreach (OptionRow r in s.Rows)
            {
                double days = (r.ExpiryUtc - nowUtc).TotalDays;
                if (days <= 0) continue;
                if (ZeroDteOnly)
                {
                    if (TimeZoneInfo.ConvertTimeFromUtc(r.ExpiryUtc, etZone).Date != nowEt.Date) continue;
                }
                else if (days > MaxDaysToExpiry) continue;
                if (Math.Abs(r.Strike / spot - 1.0) > 0.25) continue;

                rows.Add(r);
                ts.Add(Math.Max(days / 365.0, minT));
            }
            res.Contracts = rows.Count;
            if (rows.Count == 0) return res;

            // Walls: strikes with the largest call / put gamma exposure at the current price
            var callG = new Dictionary<double, double>();
            var putG = new Dictionary<double, double>();
            for (int i = 0; i < rows.Count; i++)
            {
                OptionRow r = rows[i];
                double g = BsGamma(spot, r.Strike, ts[i], r.Iv, RiskFreeRate) * r.Oi * Multiplier * spot * spot * 0.01;
                Dictionary<double, double> d = r.IsCall ? callG : putG;
                double prev;
                d.TryGetValue(r.Strike, out prev);
                d[r.Strike] = prev + g;
            }
            if (callG.Count > 0) res.Cw = callG.OrderByDescending(kv => kv.Value).First().Key;
            if (putG.Count > 0) res.Pw = putG.OrderByDescending(kv => kv.Value).First().Key;

            res.NetGex = NetGex(rows, ts, spot);

            // Gamma profile over a price grid -> zero crossing nearest to spot
            int n = 2 * GridSteps + 1;
            double range = GridRangePct / 100.0;
            var xs = new double[n];
            var ys = new double[n];
            double maxAbs = 0;
            for (int i = 0; i < n; i++)
            {
                xs[i] = spot * (1.0 - range + range * i / GridSteps);
                ys[i] = NetGex(rows, ts, xs[i]);
                maxAbs = Math.Max(maxAbs, Math.Abs(ys[i]));
            }

            int best = -1;
            double bestDist = double.MaxValue;
            for (int i = 0; i < n - 1; i++)
            {
                if (ys[i] == 0 || Math.Sign(ys[i]) != Math.Sign(ys[i + 1]))
                {
                    double x = ys[i] == ys[i + 1] ? xs[i] : xs[i] + (xs[i + 1] - xs[i]) * (ys[i] / (ys[i] - ys[i + 1]));
                    double dist = Math.Abs(x - spot);
                    if (dist < bestDist) { bestDist = dist; best = i; res.Zg = x; }
                }
            }

            ComputeDynamicBand(s, spot, nowUtc, rows, ts, res);
            return res;
        }

        // Dynamic band.
        // Each strike gets weight = OI * gamma at the CURRENT price, with gamma computed over a FIXED short horizon
        // (BandHorizonMinutes) instead of the option's real time to expiry. That keeps the width stable through the
        // session (it doesn't balloon when the nearest expiry is tomorrow) while large OI still pulls the band.
        // Band = the strikes holding the central BandCoverage% of that gamma mass; center = weighted mean.
        private void ComputeDynamicBand(ChainSnapshot s, double spot, DateTime nowUtc, List<OptionRow> rows, List<double> ts, Levels res)
        {
            List<OptionRow> src = rows;

            if (BandNearestExpiryOnly)
            {
                DateTime nearest = DateTime.MaxValue;
                foreach (OptionRow r in s.Rows)
                    if (r.ExpiryUtc > nowUtc && r.ExpiryUtc < nearest && Math.Abs(r.Strike / spot - 1.0) <= 0.10)
                        nearest = r.ExpiryUtc;
                if (nearest == DateTime.MaxValue) return;

                src = new List<OptionRow>();
                foreach (OptionRow r in s.Rows)
                    if (r.ExpiryUtc == nearest && Math.Abs(r.Strike / spot - 1.0) <= 0.10)
                        src.Add(r);
                res.BandExpiry = TimeZoneInfo.ConvertTimeFromUtc(nearest, etZone).ToString("MM-dd", CultureInfo.InvariantCulture);
            }
            else
            {
                res.BandExpiry = "all";
            }
            if (src.Count == 0) return;

            double tH = BandHorizonMinutes / (365.0 * 24.0 * 60.0);

            // weight source: today's option volume (flow) or open interest. Before the open (no volume yet) -> OI.
            bool useVol = false;
            if (BandWeightByVolume)
            {
                double totVol = 0;
                foreach (OptionRow r in src) totVol += r.Vol;
                useVol = totVol > 0;
            }
            res.BandExpiry += useVol ? " vol" : " OI";

            // aggregate weight per strike
            var byStrike = new SortedDictionary<double, double>();
            foreach (OptionRow r in src)
            {
                double size = useVol ? r.Vol : r.Oi;
                double w = size * BsGamma(spot, r.Strike, tH, r.Iv, RiskFreeRate);
                if (w <= 0 || double.IsNaN(w)) continue;
                double prev;
                byStrike.TryGetValue(r.Strike, out prev);
                byStrike[r.Strike] = prev + w;
            }
            if (byStrike.Count == 0) return;

            double[] k = byStrike.Keys.ToArray();
            double[] w2 = byStrike.Values.ToArray();
            double sw = 0, swk = 0;
            for (int i = 0; i < k.Length; i++) { sw += w2[i]; swk += w2[i] * k[i]; }
            if (sw <= 0) return;

            double q = (1.0 - BandCoverage / 100.0) / 2.0;   // e.g. 50% coverage -> 25th / 75th percentile
            double qLo = WeightedQuantile(k, w2, sw, q);
            double qHi = WeightedQuantile(k, w2, sw, 1.0 - q);
            double mid = Math.Min(Math.Max(swk / sw, qLo), qHi);

            res.Mid = mid;
            res.UpOff = Math.Max(0, qHi - mid);
            res.LoOff = Math.Max(0, mid - qLo);
        }

        // Quantile of a discrete weighted distribution, linearly interpolated between strike midpoints
        private static double WeightedQuantile(double[] k, double[] w, double sw, double q)
        {
            double target = q * sw, cum = 0;
            for (int i = 0; i < k.Length; i++)
            {
                double next = cum + w[i];
                if (next >= target)
                {
                    double frac = w[i] > 0 ? (target - cum) / w[i] : 0.5;
                    double left = i > 0 ? (k[i - 1] + k[i]) / 2.0 : k[i];
                    double right = i < k.Length - 1 ? (k[i] + k[i + 1]) / 2.0 : k[i];
                    return left + frac * (right - left);
                }
                cum = next;
            }
            return k[k.Length - 1];
        }

        private double NetGex(List<OptionRow> rows, List<double> ts, double S)
        {
            double sum = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                OptionRow r = rows[i];
                double g = BsGamma(S, r.Strike, ts[i], r.Iv, RiskFreeRate);
                sum += (r.IsCall ? 1.0 : -1.0) * r.Oi * g;
            }
            return sum * Multiplier * S * S * 0.01; // dollar gamma per 1% move
        }

        private static double BsGamma(double S, double K, double T, double vol, double r)
        {
            double sq = vol * Math.Sqrt(T);
            if (sq <= 0 || S <= 0 || K <= 0) return 0;
            double d1 = (Math.Log(S / K) + (r + 0.5 * vol * vol) * T) / sq;
            return Math.Exp(-0.5 * d1 * d1) / (2.5066282746310002 * S * sq);
        }
        #endregion

        #region Plotting, history and helpers
        private void SetLevelsNq(double zg, double cw, double pw, double up, double lo, double mid)
        {
            if (ShowZeroGammaWalls)
            {
                SetOrCarry(Values[0], zg);
                SetOrCarry(Values[1], cw);
                SetOrCarry(Values[2], pw);
            }
            if (bandActive)
            {
                SetOrCarry(Values[3], up);
                SetOrCarry(Values[4], lo);
                SetOrCarry(Values[5], mid);
            }

            if (Values[0].IsValidDataPoint(0))
                PlotBrushes[0][0] = Close[0] >= Values[0][0] ? PositiveBrush : NegativeBrush;

            // band center: blue above the band, red below, plot color inside
            if (Values[3].IsValidDataPoint(0) && Values[4].IsValidDataPoint(0) && Values[5].IsValidDataPoint(0))
            {
                if (Close[0] > Values[3][0]) PlotBrushes[5][0] = PositiveBrush;
                else if (Close[0] < Values[4][0]) PlotBrushes[5][0] = NegativeBrush;
            }

            if (Values[3].IsValidDataPoint(0) && Values[4].IsValidDataPoint(0))
            {
                bool newRun = bandRunStart < 0 || CurrentBar == 0
                              || !Values[3].IsValidDataPoint(1) || !Values[4].IsValidDataPoint(1);
                if (newRun) bandRunStart = CurrentBar;

                if (ShowBand)
                    Draw.Region(this, "ZGBand" + bandRunStart, CurrentBar - bandRunStart, 0,
                                Values[3], Values[4], null, BandBrush, BandOpacity);
            }
        }

        private void SetOrCarry(Series<double> s, double v)
        {
            if (!double.IsNaN(v))
                s[0] = v;
            else if (CurrentBar > 0 && s.IsValidDataPoint(1))
                s[0] = s[1];
        }

        private void ApplyHistory()
        {
            if (history == null || history.Count == 0) return;

            DateTime barUtc = BarTimeUtc();
            bandActive = !BandRthOnly || IsCashSession(barUtc);
            IList<DateTime> keys = history.Keys;
            while (histIdx < keys.Count && keys[histIdx] <= barUtc) histIdx++;
            if (histIdx == 0) return;

            // Only use a logged value if it is recent relative to this bar (leave gaps where NT wasn't running)
            if ((barUtc - keys[histIdx - 1]).TotalMinutes > 20) return;

            double[] v = history.Values[histIdx - 1];
            SetLevelsNq(v[0], v[1], v[2], v[3], v[4], v[5]);
        }

        private void LoadHistory()
        {
            history = new SortedList<DateTime, double[]>();
            histIdx = 0;
            if (!WriteLog || !File.Exists(logPath)) return;
            try
            {
                foreach (string line in File.ReadAllLines(logPath))
                {
                    string[] p = line.Split(',');
                    if (p.Length < 7) continue;
                    DateTime t;
                    if (!DateTime.TryParse(p[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) continue;
                    var vals = new double[6];
                    for (int i = 0; i < 6; i++)
                        vals[i] = double.Parse(p[i + 1], CultureInfo.InvariantCulture);
                    history[t] = vals;
                }
            }
            catch (Exception ex)
            {
                Print("NQZeroGammaWalls: could not read log " + logPath + ": " + ex.Message);
            }
        }

        private void AppendLog(DateTime utc, double zg, double cw, double pw, double up, double lo, double mid)
        {
            try
            {
                string line = string.Join(",",
                    utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    zg.ToString("R", CultureInfo.InvariantCulture),
                    cw.ToString("R", CultureInfo.InvariantCulture),
                    pw.ToString("R", CultureInfo.InvariantCulture),
                    up.ToString("R", CultureInfo.InvariantCulture),
                    lo.ToString("R", CultureInfo.InvariantCulture),
                    mid.ToString("R", CultureInfo.InvariantCulture)) + Environment.NewLine;
                File.AppendAllText(logPath, line);
            }
            catch (Exception ex)
            {
                Print("NQZeroGammaWalls: could not write log: " + ex.Message);
            }
        }

        private bool IsCashSession(DateTime utc)
        {
            DateTime et = TimeZoneInfo.ConvertTimeFromUtc(utc, etZone);
            if (et.DayOfWeek == DayOfWeek.Saturday || et.DayOfWeek == DayOfWeek.Sunday) return false;
            TimeSpan t = et.TimeOfDay;
            return t > new TimeSpan(9, 30, 0) && t <= new TimeSpan(16, 0, 0);
        }

        private DateTime BarTimeUtc()
        {
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Time[0], DateTimeKind.Unspecified), chartZone);
        }

        private void Status(string text)
        {
            if (ShowStatusText)
                Draw.TextFixed(this, "ZGStatus", text, TextPosition.BottomLeft);
        }

        private static string Fmt(double v)
        {
            return double.IsNaN(v) ? "n/a" : v.ToString("F2", CultureInfo.InvariantCulture);
        }

        private static TimeZoneInfo FindEasternZone()
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
            catch { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); }
        }

        private static void FreezeBrush(Brush b)
        {
            if (b != null && !b.IsFrozen && b.CanFreeze) b.Freeze();
        }
        #endregion

        #region Properties
        [Display(Name = "Use QQQ instead of NDX", Description = "Use QQQ options (scaled by NQ/QQQ ratio) instead of NDX options.", Order = 1, GroupName = "1. Data")]
        public bool UseQQQ { get; set; }

        [Display(Name = "0DTE only", Description = "Only options expiring today.", Order = 2, GroupName = "1. Data")]
        public bool ZeroDteOnly { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Max days to expiry", Description = "Ignored when 0DTE only is on.", Order = 3, GroupName = "1. Data")]
        public int MaxDaysToExpiry { get; set; }

        [Range(5, 240)]
        [Display(Name = "Refresh chain every (min)", Description = "Minimum 5 minutes: the data is 15 min delayed anyway, and frequent requests can get your IP blocked.", Order = 4, GroupName = "1. Data")]
        public int RefreshMinutes { get; set; }

        [Display(Name = "Manual basis/ratio (0 = auto)", Description = "NDX: NQ minus NDX in points. QQQ: NQ divided by QQQ. 0 = computed automatically.", Order = 5, GroupName = "1. Data")]
        public double ManualBasisOrRatio { get; set; }

        [Range(0, 0.2)]
        [Display(Name = "Risk-free rate", Order = 1, GroupName = "2. Model")]
        public double RiskFreeRate { get; set; }

        [Range(1, 30)]
        [Display(Name = "Grid range %", Description = "How far above/below spot to search for the gamma flip.", Order = 2, GroupName = "2. Model")]
        public double GridRangePct { get; set; }

        [Display(Name = "Band: nearest expiry only", Description = "On: the dynamic band uses only the nearest expiry (0DTE on trading days). Off: same expiries as zero gamma.", Order = 3, GroupName = "2. Model")]
        public bool BandNearestExpiryOnly { get; set; }

        [Range(0.1, 5.0)]
        [Display(Name = "Band width multiplier", Description = "Scales the band edges around the center. 1 = as computed.", Order = 4, GroupName = "2. Model")]
        public double BandWidthMult { get; set; }

        [Range(5, 1440)]
        [Display(Name = "Band horizon (min)", Description = "Gamma horizon used to weight strikes. Shorter = narrower band, tighter to price. Longer = wider.", Order = 6, GroupName = "2. Model")]
        public int BandHorizonMinutes { get; set; }

        [Display(Name = "Band: weight by today's volume", Description = "On: strikes weighted by today's option volume (flow), like a VWAP of the options. Off: by open interest. Falls back to OI when there is no volume yet.", Order = 8, GroupName = "2. Model")]
        public bool BandWeightByVolume { get; set; }

        [Display(Name = "Band: cash session only", Description = "On: the band is drawn only 9:30-16:00 New York time (15:30-22:00 Italy) and restarts every morning, like DeepCharts. Off: always on.", Order = 9, GroupName = "2. Model")]
        public bool BandRthOnly { get; set; }

        [Range(10, 90)]
        [Display(Name = "Band coverage %", Description = "Share of the gamma mass inside the band (central percentile range). Lower = narrower.", Order = 7, GroupName = "2. Model")]
        public int BandCoverage { get; set; }

        [Range(1, 100)]
        [Display(Name = "Band smoothing (bars)", Description = "EMA length applied to the band. 1 = no smoothing.", Order = 5, GroupName = "2. Model")]
        public int BandSmoothing { get; set; }

        [Display(Name = "Show zero gamma and walls", Order = 0, GroupName = "3. Display")]
        public bool ShowZeroGammaWalls { get; set; }

        [Display(Name = "Show band", Order = 1, GroupName = "3. Display")]
        public bool ShowBand { get; set; }

        [Range(0, 100)]
        [Display(Name = "Band opacity %", Order = 2, GroupName = "3. Display")]
        public int BandOpacity { get; set; }

        [Display(Name = "Show status text", Order = 3, GroupName = "3. Display")]
        public bool ShowStatusText { get; set; }

        [Display(Name = "Log levels to CSV (builds history)", Order = 4, GroupName = "3. Display")]
        public bool WriteLog { get; set; }

        [XmlIgnore]
        [Display(Name = "Zero gamma color (price above)", Order = 5, GroupName = "3. Display")]
        public Brush PositiveBrush { get; set; }

        [Browsable(false)]
        public string PositiveBrushSerializable
        {
            get { return Serialize.BrushToString(PositiveBrush); }
            set { PositiveBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Zero gamma color (price below)", Order = 6, GroupName = "3. Display")]
        public Brush NegativeBrush { get; set; }

        [Browsable(false)]
        public string NegativeBrushSerializable
        {
            get { return Serialize.BrushToString(NegativeBrush); }
            set { NegativeBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Band color", Order = 7, GroupName = "3. Display")]
        public Brush BandBrush { get; set; }

        [Browsable(false)]
        public string BandBrushSerializable
        {
            get { return Serialize.BrushToString(BandBrush); }
            set { BandBrush = Serialize.StringToBrush(value); }
        }

        [Browsable(false)][XmlIgnore] public Series<double> ZeroGamma { get { return Values[0]; } }
        [Browsable(false)][XmlIgnore] public Series<double> CallWall { get { return Values[1]; } }
        [Browsable(false)][XmlIgnore] public Series<double> PutWall { get { return Values[2]; } }
        [Browsable(false)][XmlIgnore] public Series<double> BandUpper { get { return Values[3]; } }
        [Browsable(false)][XmlIgnore] public Series<double> BandLower { get { return Values[4]; } }
        [Browsable(false)][XmlIgnore] public Series<double> BandCenter { get { return Values[5]; } }
        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.NQZeroGammaWalls[] cacheNQZeroGammaWalls;
		public giuli13.NQZeroGammaWalls NQZeroGammaWalls()
		{
			return NQZeroGammaWalls(Input);
		}

		public giuli13.NQZeroGammaWalls NQZeroGammaWalls(ISeries<double> input)
		{
			if (cacheNQZeroGammaWalls != null)
				for (int idx = 0; idx < cacheNQZeroGammaWalls.Length; idx++)
					if (cacheNQZeroGammaWalls[idx] != null &&  cacheNQZeroGammaWalls[idx].EqualsInput(input))
						return cacheNQZeroGammaWalls[idx];
			return CacheIndicator<giuli13.NQZeroGammaWalls>(new giuli13.NQZeroGammaWalls(), input, ref cacheNQZeroGammaWalls);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.NQZeroGammaWalls NQZeroGammaWalls()
		{
			return indicator.NQZeroGammaWalls(Input);
		}

		public Indicators.giuli13.NQZeroGammaWalls NQZeroGammaWalls(ISeries<double> input )
		{
			return indicator.NQZeroGammaWalls(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.NQZeroGammaWalls NQZeroGammaWalls()
		{
			return indicator.NQZeroGammaWalls(Input);
		}

		public Indicators.giuli13.NQZeroGammaWalls NQZeroGammaWalls(ISeries<double> input )
		{
			return indicator.NQZeroGammaWalls(input);
		}
	}
}

#endregion
