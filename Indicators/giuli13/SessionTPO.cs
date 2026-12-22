#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Xml.Serialization;

using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
using NinjaTrader.NinjaScript.Indicators.giuli13;

using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DirectWrite;

// alias WPF brushes to avoid conflict with SharpDX.Direct2D1 brushes
using WpfBrush = System.Windows.Media.Brush;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;
using WpfColors = System.Windows.Media.Colors;
using WpfBrushes = System.Windows.Media.Brushes;
#endregion

// Session Market Profile (TPO), built ONLY from the chart's own minute bars (no extra data series,
// no tick data, no Tick Replay). Use it on 1 / 5 / 15 / 30 minute charts.
// - TPO period length is configurable (default 30 min). It must be a multiple of the chart timeframe:
//   if not, it is rounded UP to the next multiple (e.g. 20 min on a 15 min chart -> 30 min).
//   Merged sessions are drawn as one composite profile. Merges are saved with the workspace.
// - Profiles are cached; only a profile containing the live session is recomputed when it changes.
// - Only visible profiles / rows are drawn. Letters are drawn with cached TextLayouts and automatically
//   fall back to blocks when zoomed out (cells too small to read).

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public enum TpoDisplayMode
    {
        Letters = 0,    // classic letters (auto fallback to blocks when too small)
        Blocks = 1,     // one rectangle per TPO
        Histogram = 2   // one bar per row (fastest, best for many days)
    }

    public enum TpoDeltaMode
    {
        Blocks = 0,         // equal-width blocks colored by delta
        VolumeProfile = 1,  // bar length = volume, color = delta, with value area lines
        DeltaProfile = 2    // bar length = |delta|, color = delta
    }

    // Raw data of one session (written by OnBarUpdate)
    internal class TpoSessionData
    {
        public DateTime Begin;
        public DateTime End;
        public int FirstBar = -1;            // first chart bar of the session
        public int LastBar = -1;             // last chart bar of the session

        // per TPO period, in ticks (PerHi < PerLo = no trades in that period)
        public List<long> PerHi = new List<long>(64);
        public List<long> PerLo = new List<long>(64);
        public long Hi = long.MinValue;
        public long Lo = long.MaxValue;
        public long OpenTick = long.MinValue;
        public int Version;
    }

    // Computed profile of one session or of several merged sessions (render thread)
    internal class TpoProfile
    {
        // cache key
        public DateTime LastBegin;
        public long VersionSum = -1;
        public int G = -1, Va = -1, Ib = -1;

        public long RowLo;                  // row index (price in rows) of row 0
        public int NRows;
        public int[] Counts;                // TPO count per row
        public int[] Offsets;               // Cells index where each row starts
        public int[] Cells;                 // letter index of every TPO, row by row, in time order
        public int MaxCount, Poc, VaLo, VaHi;
        public long IbHi = long.MinValue, IbLo = long.MaxValue;
        public long OpenTick = long.MinValue;

        // naked levels: bar that first touched the level after the profile (-1 = still naked)
        public int NakedScanFrom = -1;
        public int PocTouch = -1, VahTouch = -1, ValTouch = -1;
    }

    public class SessionTPO : Indicator
    {
        private const string LetterSet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

        private readonly object sync = new object();
        private List<TpoSessionData> sessions;
        private SessionIterator sessionIterator;
        private bool isMinuteChart;
        private int barMinutes = 1;
        private int effPeriod = 30;   // TPO period actually used (multiple of barMinutes)

        // ---- Merge state: Begin of every session that is merged with the NEXT session ----
        private readonly HashSet<DateTime> mergeNext = new HashSet<DateTime>();

        // ---- Split state: Begin of every session shown as separate RTH and ETH profiles ----
        private readonly HashSet<DateTime> splitSessions = new HashSet<DateTime>();
        // ---- With "Split All Sessions By Default" on: Begin of every session the user joined back ----
        private readonly HashSet<DateTime> joinedSessions = new HashSet<DateTime>();

        // Is this single session shown as RTH + ETH? (call under lock)
        private bool IsSplit(DateTime begin)
        {
            return SplitAllByDefault ? !joinedSessions.Contains(begin) : splitSessions.Contains(begin);
        }

        // Toggles split / join for one session (call under lock)
        private void ToggleSplit(DateTime begin)
        {
            if (SplitAllByDefault)
            {
                if (!joinedSessions.Remove(begin)) joinedSessions.Add(begin);
            }
            else
            {
                if (!splitSessions.Remove(begin)) splitSessions.Add(begin);
            }
        }

        private class TpoSplit
        {
            public int Version = -1, LastBar = -1, G = -1, Va = -1, Ib = -1, Rs = -1, Re = -1;
            public string Tz;
            public TpoProfile Eth = new TpoProfile(), Rth = new TpoProfile();
            public int EthFirst = -1, EthLast = -1;      // ETH bars before RTH (used for position / width)
            public int RthFirst = -1, RthLast = -1;
            public DateTime RthOpen = DateTime.MinValue;  // in the RTH time zone
        }
        private readonly Dictionary<DateTime, TpoSplit> splitCache = new Dictionary<DateTime, TpoSplit>();
        private TimeZoneInfo rthTz;
        private string rthTzId;

        // ---- Live delta columns: delta per minute and price (ticks), current session only ----
        private struct DeltaTick
        {
            public DateTime Time;
            public double Price, Ask, Bid;
            public long Volume;
        }

        private class DeltaColumn
        {
            public int Period;
            public long LoRow = long.MaxValue, HiRow = long.MinValue;
            public Dictionary<long, long> Rows = new Dictionary<long, long>();   // delta per row
            public Dictionary<long, long> Vol = new Dictionary<long, long>();    // volume per row
            public long PocRow = long.MinValue;                                  // row with the most volume
            public long MaxVol;                                                  // volume of the POC row
            public long Total;                                                   // total delta of the period
            public long TotalVol;                                                // total volume of the period
            public long MaxAbsDelta;                                             // largest |delta| of the period
            public long VaLoRow = long.MinValue, VaHiRow = long.MinValue;        // value area (volume) of the period
        }

        private readonly object deltaSync = new object();
        private Dictionary<int, Dictionary<long, long>> deltaByMinute = new Dictionary<int, Dictionary<long, long>>();
        private Dictionary<int, Dictionary<long, long>> volByMinute = new Dictionary<int, Dictionary<long, long>>();
        private DateTime deltaBegin = DateTime.MinValue, deltaEnd = DateTime.MinValue;
        private bool deltaLoaded;                                    // historical ticks of the session processed
        private readonly List<DeltaTick> deltaQueue = new List<DeltaTick>();   // live ticks received while loading
        private double deltaLastPrice;
        private int deltaLastDir;
        private int deltaVersion;
        private bool deltaNoBidAskLogged;
        private BarsRequest deltaRequest;
        private SessionIterator deltaIter;

        // render-thread cache of the columns
        private List<DeltaColumn> deltaCols;
        private long deltaColsMaxAbs;
        private int deltaColsMaxLen;     // characters of the longest delta number
        private int deltaColsMaxLenShort; // same, in short form (-12.3K)
        private int deltaRthFirstPeriod = -1;
        private int deltaColsVersion = -1, deltaColsG = -1;
        private bool deltaColsFull;
        private DateTime deltaColsSegStart;

        // ---- Composite TPO of every session on the chart (render thread) ----
        private TpoProfile compositeProfile;
        private long compositeVersionSum = -1;
        private int compositeCount = -1, compositeG = -1, compositeVa = -1;

        // ---- Profiles cache (render thread), key = Begin of the first session of the profile ----
        private readonly Dictionary<DateTime, TpoProfile> profileCache = new Dictionary<DateTime, TpoProfile>();

        // ---- Selection + own context menu (UI thread) ----
        private struct TpoHit
        {
            public float L, T, R, B;     // profile bounds in render pixels
            public DateTime Begin;       // Begin of the first session of the profile
        }

        private bool uiAttached;
        private List<TpoHit> hits = new List<TpoHit>();              // profiles drawn in the last frame
        private DateTime selectedBegin = DateTime.MinValue;          // a session of the selected profile
        private DateTime menuBegin = DateTime.MinValue;              // profile the open menu acts on
        private bool rightClickOnProfile;
        private System.Windows.Controls.ContextMenu tpoMenu;
        private System.Windows.Controls.MenuItem miTitle, miMergeNext, miMergePrev, miReset, miSplit, miDeselect, miProperties;

        // ---- DirectX resources (render thread) ----
        private SolidColorBrush profileBrushDx, vaBrushDx, pocBrushDx, openBrushDx;
        private SolidColorBrush ethProfileBrushDx, ethVaBrushDx, ethPocBrushDx;
        private SolidColorBrush letterDarkDx, letterLightDx;
        private SolidColorBrush compProfileBrushDx, compVaBrushDx, compPocBrushDx;
        private SolidColorBrush deltaPosDx, deltaNegDx, deltaNeutralDx, deltaTextDx;
        private Color4 deltaPosColor, deltaNegColor;
        private WpfBrush srcDeltaPos, srcDeltaNeg;
        private TextFormat deltaTextFormat, deltaHeaderFormat, deltaTotalFormat;
        private int deltaFont = -1, deltaHeaderFont = -1, deltaTotalFont = -1;
        private WpfBrush srcCompProfile, srcCompVa, srcCompPoc;
        private readonly bool[] blockTextDark = new bool[6];   // RTH profile/VA/POC, ETH profile/VA/POC: dark text?
        private WpfBrush srcProfile, srcVa, srcPoc, srcOpen, srcEthProfile, srcEthVa, srcEthPoc;
        private float srcOpacity = -1f;

        private TextFormat letterFormat;
        private TextLayout[] letterLayouts;
        private int letterFont = -1;
        private float letterW, letterH;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "SessionTPO";
                Description = "Session Market Profile (TPO) built from the chart's own minute bars (1/5/15/30 min). Click a profile to select it; right click it for the merge menu.";
                Calculate = Calculate.OnPriceChange;
                IsOverlay = true;
                DisplayInDataBox = false;
                DrawOnPricePanel = true;
                PaintPriceMarkers = false;
                IsSuspendedWhileInactive = true;
                BarsRequiredToPlot = 0;
                MaximumBarsLookBack = MaximumBarsLookBack.TwoHundredFiftySix;

                // Profile
                TpoPeriodMinutes = 30;
                TicksPerRow = 4;
                ValueAreaPercent = 70;
                IbPeriods = 2;
                SessionsToDisplay = 30;

                // Display
                DisplayMode = TpoDisplayMode.Letters;
                ProfileWidthPercent = 80;
                LetterFontMin = 7;
                LetterFontMax = 14;

                // Colors
                ProfileBrush = MakeBrush("#FF003C85");
                ValueAreaBrush = MakeBrush("#FFCACACA");
                PocBrush = MakeBrush("#FFFFC83D");

                // ETH colors (used when a session is split RTH / ETH)
                EthProfileBrush = MakeBrush("#FF4A4F5C");
                EthValueAreaBrush = MakeBrush("#FF8C7BB8");
                EthPocBrush = MakeBrush("#FFFF8A50");
                Opacity = 0.85f;

                // Lines
                ShowPocLine = true;
                PocStroke = new Stroke(MakeBrush("#FFFFC83D"), DashStyleHelper.Solid, 1);
                ShowVahLine = true;
                VahStroke = new Stroke(MakeBrush("#FFCACACA"), DashStyleHelper.Dash, 1);
                ShowValLine = true;
                ValStroke = new Stroke(MakeBrush("#FFCACACA"), DashStyleHelper.Dash, 1);
                ShowInitialBalance = true;
                IbStroke = new Stroke(MakeBrush("#FFE0E0E0"), DashStyleHelper.Solid, 3);
                IbOffsetPx = 6;
                ShowOpen = true;
                OpenMarkerSize = 12;
                OpenBrush = MakeBrush("#FFFF5252");

                // Naked levels
                ShowNakedPoc = true;
                NakedPocStroke = new Stroke(MakeBrush("#FFFFC83D"), DashStyleHelper.Dash, 1);
                ShowNakedVa = false;
                NakedVaStroke = new Stroke(MakeBrush("#FFCACACA"), DashStyleHelper.Dot, 1);

                // RTH / ETH split (times in the RTH time zone, DST handled automatically)
                RthStartTime = 930;
                RthEndTime = 1600;
                RthTimeZone = "Eastern Standard Time";
                SplitAllByDefault = false;

                // Composite TPO in the right margin
                ShowComposite = false;
                CompositeWidthPx = 200;
                CompositeOffsetPx = 0;
                CompositeTicksPerRow = 0;   // 0 = same as Ticks Per Row
                CompositeProfileBrush = MakeBrush("#FF2E3139");
                CompositeValueAreaBrush = MakeBrush("#FF5B6473");
                CompositePocBrush = MakeBrush("#FFA8CAEC");

                // Live delta columns
                ShowDeltaColumns = false;
                DeltaFullSession = true;
                DeltaColumnWidthPercent = 100;
                DeltaColumnGapPx = 2;
                DeltaMode = TpoDeltaMode.Blocks;
                ShowDeltaVaLines = true;
                DeltaVaStroke = new Stroke(MakeBrush("#FFCACACA"), DashStyleHelper.Dash, 1);
                ShowDeltaTotal = true;
                ShowDeltaTotalVolume = true;
                DeltaProfileWidthPercent = 180;
                ShowDeltaPoc = true;
                DeltaPocStroke = new Stroke(MakeBrush("#FFFFD600"), DashStyleHelper.Solid, 1);
                DeltaOffsetPx = 10;
                DeltaPositiveBrush = MakeBrush("#FF26A69A");
                DeltaNegativeBrush = MakeBrush("#FFEF5350");
                ShowMergedFrame = true;
                MergedFrameStroke = new Stroke(MakeBrush("#FF9AA0A6"), DashStyleHelper.Dot, 1);
                SelectionStroke = new Stroke(MakeBrush("#FFFFD600"), DashStyleHelper.Solid, 2);
            }
            else if (State == State.DataLoaded)
            {
                sessions = new List<TpoSessionData>(64);
                sessionIterator = new SessionIterator(Bars);
                deltaIter = new SessionIterator(Bars);

                isMinuteChart = BarsPeriod.BarsPeriodType == BarsPeriodType.Minute && BarsPeriod.Value > 0;
                barMinutes = isMinuteChart ? BarsPeriod.Value : 1;

                // period must be a multiple of the bar size: round UP
                int req = Math.Max(1, TpoPeriodMinutes);
                effPeriod = (int)Math.Ceiling(req / (double)barMinutes) * barMinutes;

                if (!isMinuteChart)
                    Log("SessionTPO: use it on a Minute chart (1, 5, 15 or 30 min). Nothing is drawn on other bar types.", LogLevel.Warning);
                else if (effPeriod != req)
                    Log(string.Format("SessionTPO: TPO period {0} min is not a multiple of the {1} min chart, using {2} min.", req, barMinutes, effPeriod), LogLevel.Information);
            }
            else if (State == State.Historical)
            {
                if (ChartControl != null && !uiAttached)
                {
                    uiAttached = true;
                    ChartControl.Dispatcher.InvokeAsync(AttachUi);
                }
            }
            else if (State == State.Realtime)
            {
                if (ShowDeltaColumns && isMinuteChart)
                    StartDeltaRequest();
                else
                    lock (deltaSync) { deltaLoaded = true; }
            }
            else if (State == State.Terminated)
            {
                try { if (deltaRequest != null) deltaRequest.Dispose(); } catch { }
                deltaRequest = null;
                if (ChartControl != null && uiAttached)
                {
                    uiAttached = false;
                    ChartControl.Dispatcher.InvokeAsync(DetachUi);
                }
                DisposeDx();
            }
        }

        // =====================================================================
        //  DATA
        // =====================================================================
        protected override void OnBarUpdate()
        {
            if (sessions == null || !isMinuteChart || CurrentBar < 0)
                return;

            int bar = CurrentBar;
            DateTime t = Time[0];   // bar END time

            lock (sync)
            {
                TpoSessionData s = sessions.Count > 0 ? sessions[sessions.Count - 1] : null;

                // new session: first bar of a session (checked once per bar, also with OnPriceChange)
                bool isNew = s == null
                    || t > s.End
                    || (Bars.IsFirstBarOfSession && s.FirstBar < bar);

                if (isNew)
                {
                    sessionIterator.GetNextSession(t, true);
                    s = new TpoSessionData
                    {
                        Begin = sessionIterator.ActualSessionBegin,
                        End = sessionIterator.ActualSessionEnd,
                        FirstBar = bar,
                        LastBar = bar
                    };
                    sessions.Add(s);
                }

                if (bar > s.LastBar)
                    s.LastBar = bar;

                // TPO period of this bar (uses the bar's START time)
                DateTime start = t.AddMinutes(-barMinutes);
                int p = (int)Math.Floor((start - s.Begin).TotalMinutes / effPeriod);
                if (p < 0) p = 0;
                if (p > 5000) return;

                while (s.PerHi.Count <= p)
                {
                    s.PerHi.Add(long.MinValue);
                    s.PerLo.Add(long.MaxValue);
                }

                long hi = (long)Math.Round(High[0] / TickSize);
                long lo = (long)Math.Round(Low[0] / TickSize);
                bool changed = false;

                if (hi > s.PerHi[p]) { s.PerHi[p] = hi; changed = true; }
                if (lo < s.PerLo[p]) { s.PerLo[p] = lo; changed = true; }
                if (hi > s.Hi) s.Hi = hi;
                if (lo < s.Lo) s.Lo = lo;
                if (s.OpenTick == long.MinValue) { s.OpenTick = (long)Math.Round(Open[0] / TickSize); changed = true; }

                if (changed)
                    s.Version++;
            }
        }

        // =====================================================================
        //  LIVE DELTA (current session ticks: BarsRequest for the past, OnMarketData live)
        // =====================================================================
        private void StartDeltaRequest()
        {
            DateTime begin;
            lock (sync)
            {
                if (sessions == null || sessions.Count == 0) { lock (deltaSync) { deltaLoaded = true; } return; }
                begin = sessions[sessions.Count - 1].Begin;
            }

            lock (deltaSync)
            {
                deltaLoaded = false;
                deltaQueue.Clear();
                ResetDelta(begin);
            }

            try
            {
                deltaRequest = new BarsRequest(Instrument, begin, Core.Globals.Now.AddMinutes(1));
                deltaRequest.BarsPeriod = new BarsPeriod { BarsPeriodType = BarsPeriodType.Tick, Value = 1 };
                deltaRequest.TradingHours = Bars.TradingHours;
                deltaRequest.Request(OnDeltaBars);
            }
            catch (Exception ex)
            {
                Log("SessionTPO: could not request the session ticks for the delta columns: " + ex.Message, LogLevel.Warning);
                FinishDeltaLoad();
            }
        }

        // Session ticks arrived (background thread)
        private void OnDeltaBars(BarsRequest req, ErrorCode err, string msg)
        {
            try
            {
                if (err != ErrorCode.NoError || req == null || req.Bars == null)
                {
                    Log("SessionTPO: delta tick request failed: " + msg, LogLevel.Warning);
                }
                else
                {
                    var b = req.Bars;
                    lock (deltaSync)
                    {
                        // live ticks already queued win: historical ticks stop where the queue starts
                        DateTime cut = deltaQueue.Count > 0 ? deltaQueue[0].Time : DateTime.MaxValue;
                        for (int i = 0; i < b.Count; i++)
                        {
                            DateTime t = b.GetTime(i);
                            if (t >= cut) break;
                            ApplyTick(t, b.GetClose(i), b.GetVolume(i), b.GetAsk(i), b.GetBid(i));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("SessionTPO: error reading the session ticks: " + ex.Message, LogLevel.Warning);
            }

            FinishDeltaLoad();
            try { req.Dispose(); } catch { }
            deltaRequest = null;
            ForceRefresh();
        }

        private void FinishDeltaLoad()
        {
            lock (deltaSync)
            {
                foreach (DeltaTick q in deltaQueue)
                    ApplyTick(q.Time, q.Price, q.Volume, q.Ask, q.Bid);
                deltaQueue.Clear();
                deltaLoaded = true;
                deltaVersion++;
            }
        }

        protected override void OnMarketData(MarketDataEventArgs e)
        {
            if (!ShowDeltaColumns || State != State.Realtime || e.MarketDataType != MarketDataType.Last)
                return;

            lock (deltaSync)
            {
                if (!deltaLoaded)
                {
                    deltaQueue.Add(new DeltaTick { Time = e.Time, Price = e.Price, Volume = e.Volume, Ask = e.Ask, Bid = e.Bid });
                    return;
                }
                ApplyTick(e.Time, e.Price, e.Volume, e.Ask, e.Bid);
            }
        }

        private void ResetDelta(DateTime anyTimeInSession)
        {
            deltaIter.GetNextSession(anyTimeInSession, true);
            deltaBegin = deltaIter.ActualSessionBegin;
            deltaEnd = deltaIter.ActualSessionEnd;
            deltaByMinute = new Dictionary<int, Dictionary<long, long>>();
            volByMinute = new Dictionary<int, Dictionary<long, long>>();
            deltaLastDir = 0;
            deltaLastPrice = 0;
            deltaVersion++;
        }

        // One trade (call under deltaSync). Buy = at/above ask, sell = at/below bid, otherwise tick rule.
        private void ApplyTick(DateTime time, double price, long volume, double ask, double bid)
        {
            if (deltaBegin == DateTime.MinValue || time > deltaEnd)
                ResetDelta(time);                       // new session
            if (time <= deltaBegin) return;

            int dir;
            bool hasQuote = ask > 0 && bid > 0 && ask >= bid;
            if (hasQuote && price >= ask) dir = 1;
            else if (hasQuote && price <= bid) dir = -1;
            else if (deltaLastPrice > 0 && price > deltaLastPrice) dir = 1;
            else if (deltaLastPrice > 0 && price < deltaLastPrice) dir = -1;
            else dir = deltaLastDir;

            if (!hasQuote && !deltaNoBidAskLogged)
            {
                deltaNoBidAskLogged = true;
                Log("SessionTPO: some ticks have no bid/ask, the tick rule is used for them (delta less precise).", LogLevel.Information);
            }

            deltaLastPrice = price;
            if (dir != 0) deltaLastDir = dir;

            int minute = (int)Math.Floor((time - deltaBegin).TotalMinutes);
            Dictionary<long, long> m;
            if (!deltaByMinute.TryGetValue(minute, out m))
            {
                m = new Dictionary<long, long>();
                deltaByMinute[minute] = m;
            }

            long tick = (long)Math.Round(price / TickSize);
            long ex;
            m[tick] = (m.TryGetValue(tick, out ex) ? ex : 0) + dir * volume;

            Dictionary<long, long> vm;
            if (!volByMinute.TryGetValue(minute, out vm))
            {
                vm = new Dictionary<long, long>();
                volByMinute[minute] = vm;
            }
            vm[tick] = (vm.TryGetValue(tick, out ex) ? ex : 0) + volume;
            deltaVersion++;
        }

        // =====================================================================
        //  MERGE GROUPS
        // =====================================================================
        // Group (a..b) containing session k: sessions joined by mergeNext
        private void GetGroup(TpoSessionData[] arr, int k, out int a, out int b)
        {
            a = k;
            while (a > 0 && mergeNext.Contains(arr[a - 1].Begin)) a--;
            b = k;
            while (b < arr.Length - 1 && mergeNext.Contains(arr[b].Begin)) b++;
        }

        private int IndexOfBegin(TpoSessionData[] arr, DateTime begin)
        {
            for (int i = arr.Length - 1; i >= 0; i--)
                if (arr[i].Begin == begin) return i;
            return -1;
        }

        // =====================================================================
        //  SELECTION + OWN CONTEXT MENU (UI thread)
        // =====================================================================
        private void AttachUi()
        {
            if (ChartControl == null) return;

            miTitle = new System.Windows.Controls.MenuItem { Header = "TPO", IsEnabled = false, FontWeight = System.Windows.FontWeights.Bold };
            miMergeNext = new System.Windows.Controls.MenuItem { Header = "Merge next" };
            miMergePrev = new System.Windows.Controls.MenuItem { Header = "Merge previous" };
            miReset = new System.Windows.Controls.MenuItem { Header = "Reset merge" };
            miSplit = new System.Windows.Controls.MenuItem { Header = "Split RTH / ETH" };
            miDeselect = new System.Windows.Controls.MenuItem { Header = "Deselect" };
            miProperties = new System.Windows.Controls.MenuItem { Header = "Properties..." };

            miMergeNext.Click += OnMergeNextClick;
            miMergePrev.Click += OnMergePrevClick;
            miReset.Click += OnResetClick;
            miSplit.Click += OnSplitClick;
            miDeselect.Click += OnDeselectClick;
            miProperties.Click += OnPropertiesClick;

            tpoMenu = new System.Windows.Controls.ContextMenu();
            tpoMenu.Items.Add(miTitle);
            tpoMenu.Items.Add(new System.Windows.Controls.Separator());
            tpoMenu.Items.Add(miMergeNext);
            tpoMenu.Items.Add(miMergePrev);
            tpoMenu.Items.Add(miReset);
            tpoMenu.Items.Add(new System.Windows.Controls.Separator());
            tpoMenu.Items.Add(miSplit);
            tpoMenu.Items.Add(new System.Windows.Controls.Separator());
            tpoMenu.Items.Add(miDeselect);
            tpoMenu.Items.Add(new System.Windows.Controls.Separator());
            tpoMenu.Items.Add(miProperties);

            ChartControl.PreviewMouseLeftButtonDown += OnChartLeftDown;
            ChartControl.PreviewMouseRightButtonDown += OnChartRightDown;
            ChartControl.ContextMenuOpening += OnContextMenuOpening;
        }

        private void DetachUi()
        {
            if (ChartControl != null)
            {
                ChartControl.PreviewMouseLeftButtonDown -= OnChartLeftDown;
                ChartControl.PreviewMouseRightButtonDown -= OnChartRightDown;
                ChartControl.ContextMenuOpening -= OnContextMenuOpening;
            }

            if (tpoMenu != null) tpoMenu.IsOpen = false;
            if (miMergeNext != null) miMergeNext.Click -= OnMergeNextClick;
            if (miMergePrev != null) miMergePrev.Click -= OnMergePrevClick;
            if (miReset != null) miReset.Click -= OnResetClick;
            if (miSplit != null) miSplit.Click -= OnSplitClick;
            if (miDeselect != null) miDeselect.Click -= OnDeselectClick;
            if (miProperties != null) miProperties.Click -= OnPropertiesClick;
            tpoMenu = null;
        }

        // Profile under the mouse (bounds of the last frame), or DateTime.MinValue
        private DateTime HitTest(System.Windows.Input.MouseButtonEventArgs e)
        {
            if (ChartControl == null || hits == null) return DateTime.MinValue;

            System.Windows.Point pos = e.GetPosition(ChartControl as System.Windows.IInputElement);
            float x = ChartingExtensions.ConvertToHorizontalPixels(pos.X, ChartControl.PresentationSource);
            float y = ChartingExtensions.ConvertToVerticalPixels(pos.Y, ChartControl.PresentationSource);
            const float pad = 3f;

            foreach (TpoHit h in hits)
                if (x >= h.L - pad && x <= h.R + pad && y >= h.T - pad && y <= h.B + pad)
                    return h.Begin;

            return DateTime.MinValue;
        }

        // Left click: select the profile under the mouse, or deselect when clicking elsewhere.
        // The event is NOT handled, so the chart keeps working normally (drag, drawing tools...).
        private void OnChartLeftDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            DateTime hit = HitTest(e);
            if (hit != selectedBegin)
            {
                selectedBegin = hit;
                ForceRefresh();
            }
        }

        // Right click on a profile: select it and remember it for the menu
        private void OnChartRightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            DateTime hit = HitTest(e);
            rightClickOnProfile = hit != DateTime.MinValue;
            if (rightClickOnProfile)
            {
                menuBegin = hit;
                if (hit != selectedBegin)
                {
                    selectedBegin = hit;
                    ForceRefresh();
                }
            }
        }

        // On a profile: cancel the chart menu and open ours. Elsewhere: the normal chart menu.
        private void OnContextMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
        {
            if (!rightClickOnProfile || tpoMenu == null || sessions == null)
                return;

            rightClickOnProfile = false;
            e.Handled = true;

            TpoSessionData[] arr;
            lock (sync) { arr = sessions.ToArray(); }

            int k = IndexOfBegin(arr, menuBegin);
            if (k < 0) return;

            int a, b;
            lock (sync) { GetGroup(arr, k, out a, out b); }
            menuBegin = arr[a].Begin;

            int n = b - a + 1;
            miTitle.Header = n == 1
                ? string.Format("TPO  {0:ddd dd MMM}", arr[a].End)
                : string.Format("TPO  {0:dd MMM} - {1:dd MMM}  ({2} sessions)", arr[a].End, arr[b].End, n);

            miMergeNext.IsEnabled = b < arr.Length - 1;
            miMergePrev.IsEnabled = a > 0;
            miReset.IsEnabled = n > 1;
            miReset.Header = n > 1 ? string.Format("Reset merge ({0} sessions)", n) : "Reset merge";

            bool isSplit;
            lock (sync) { isSplit = n == 1 && IsSplit(arr[a].Begin); }
            miSplit.IsEnabled = n == 1;     // merged profiles cannot be split (item shown greyed out)
            miSplit.Header = isSplit ? "Join RTH / ETH" : "Split RTH / ETH";

            tpoMenu.PlacementTarget = ChartControl;
            tpoMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            tpoMenu.IsOpen = true;
        }

        private void OnMergeNextClick(object sender, System.Windows.RoutedEventArgs e) { ApplyMerge(1); }
        private void OnMergePrevClick(object sender, System.Windows.RoutedEventArgs e) { ApplyMerge(-1); }
        private void OnResetClick(object sender, System.Windows.RoutedEventArgs e) { ApplyMerge(0); }
        private void OnSplitClick(object sender, System.Windows.RoutedEventArgs e)
        {
            if (sessions == null || menuBegin == DateTime.MinValue) return;

            lock (sync)
            {
                TpoSessionData[] arr = sessions.ToArray();
                int k = IndexOfBegin(arr, menuBegin);
                if (k < 0) return;

                int a, b;
                GetGroup(arr, k, out a, out b);
                if (a != b) return;   // only single sessions

                ToggleSplit(arr[a].Begin);
            }

            ForceRefresh();
        }

        private void OnDeselectClick(object sender, System.Windows.RoutedEventArgs e)
        {
            selectedBegin = DateTime.MinValue;
            ForceRefresh();
        }

        // "Properties...": opens NinjaTrader's own Indicators window for this chart, by running the
        // chart menu's "Indicators..." command (the same window you get from the normal chart menu).
        private void OnPropertiesClick(object sender, System.Windows.RoutedEventArgs e)
        {
            if (ChartControl == null) return;

            System.Windows.Controls.MenuItem target = ChartControl.ContextMenu != null
                ? FindMenuItem(ChartControl.ContextMenu.Items, "Indicators")
                : null;

            if (target == null)
            {
                Log("SessionTPO: could not find the chart's 'Indicators...' menu item. Use right click on empty chart space > Indicators.", LogLevel.Warning);
                return;
            }

            try
            {
                System.Windows.Input.ICommand cmd = target.Command;
                object param = target.CommandParameter;

                if (cmd != null)
                {
                    var routed = cmd as System.Windows.Input.RoutedCommand;
                    System.Windows.IInputElement cmdTarget = target.CommandTarget ?? (ChartControl as System.Windows.IInputElement);

                    if (routed != null)
                    {
                        if (routed.CanExecute(param, cmdTarget)) routed.Execute(param, cmdTarget);
                    }
                    else if (cmd.CanExecute(param))
                    {
                        cmd.Execute(param);
                    }
                }
                else
                {
                    target.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                }
            }
            catch (Exception ex)
            {
                Log("SessionTPO: could not open the Indicators window: " + ex.Message, LogLevel.Warning);
            }
        }

        private static System.Windows.Controls.MenuItem FindMenuItem(System.Windows.Controls.ItemCollection items, string text)
        {
            if (items == null) return null;

            foreach (object o in items)
            {
                var mi = o as System.Windows.Controls.MenuItem;
                if (mi == null) continue;

                string header = mi.Header as string ?? (mi.Header != null ? mi.Header.ToString() : string.Empty);
                if (header.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                    return mi;

                var sub = FindMenuItem(mi.Items, text);
                if (sub != null) return sub;
            }
            return null;
        }

        // +1 = merge next, -1 = merge previous, 0 = reset
        private void ApplyMerge(int action)
        {
            if (sessions == null || menuBegin == DateTime.MinValue) return;

            lock (sync)
            {
                TpoSessionData[] arr = sessions.ToArray();
                int k = IndexOfBegin(arr, menuBegin);
                if (k < 0) return;

                int a, b;
                GetGroup(arr, k, out a, out b);

                if (action > 0 && b < arr.Length - 1)
                    mergeNext.Add(arr[b].Begin);
                else if (action < 0 && a > 0)
                    mergeNext.Add(arr[a - 1].Begin);
                else if (action == 0)
                    for (int j = a; j < b; j++)
                        mergeNext.Remove(arr[j].Begin);

                // a merged profile cannot stay split: clear the split of every session in the new group
                if (action != 0)
                {
                    int na, nb;
                    GetGroup(arr, k, out na, out nb);
                    // (with Split All By Default on, they go back to split if the merge is reset later)
                    for (int j = na; j <= nb; j++) { splitSessions.Remove(arr[j].Begin); joinedSessions.Remove(arr[j].Begin); }
                    a = na;
                }

                // keep the selection on the clicked profile (after a reset: its first session)
                selectedBegin = arr[a].Begin;
            }

            ForceRefresh();
        }

        // =====================================================================
        //  PROFILE COMPUTATION (render thread)
        // =====================================================================
        private static long FloorDiv(long a, long b)
        {
            long q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
            return q;
        }

        // Profile of sessions a..b (cached; recomputed only when one of them changes)
        private TpoProfile GetProfile(TpoSessionData[] arr, int a, int b, int g)
        {
            long versionSum = 0;
            for (int j = a; j <= b; j++) versionSum += arr[j].Version;

            TpoProfile pr;
            if (profileCache.TryGetValue(arr[a].Begin, out pr)
                && pr.LastBegin == arr[b].Begin && pr.VersionSum == versionSum
                && pr.G == g && pr.Va == ValueAreaPercent && pr.Ib == IbPeriods)
                return pr;

            if (profileCache.Count > 5000) profileCache.Clear();

            pr = new TpoProfile { LastBegin = arr[b].Begin, VersionSum = versionSum, G = g, Va = ValueAreaPercent, Ib = IbPeriods };
            profileCache[arr[a].Begin] = pr;

            lock (sync)
            {
                Build(pr, arr, a, b, g, true, true);
            }
            return pr;
        }

        // First TPO period (index from the session start) that begins at or after the RTH open.
        // int.MaxValue when the session has no RTH open inside it (e.g. an RTH-only trading hours template).
        private int RthFirstPeriod(TpoSessionData s)
        {
            int mins = MinutesToRthOpen(s.Begin);
            if (s.End != DateTime.MinValue && s.Begin.AddMinutes(mins) >= s.End) return int.MaxValue;
            return (int)Math.Ceiling(mins / (double)effPeriod);
        }

        // resetAtRth: letters restart at A at the RTH open (full and merged profiles). The split
        // RTH / ETH segments are already built from their own start, so they pass false.
        private void Build(TpoProfile pr, TpoSessionData[] arr, int a, int b, int g, bool allowIb, bool resetAtRth = false)
        {
            pr.NRows = 0;
            pr.MaxCount = 0;

            long hiT = long.MinValue, loT = long.MaxValue;
            for (int j = a; j <= b; j++)
            {
                if (arr[j].Hi > hiT) hiT = arr[j].Hi;
                if (arr[j].Lo < loT) loT = arr[j].Lo;
            }
            if (hiT < loT)
                return;

            long rLo = FloorDiv(loT, g);
            long rHi = FloorDiv(hiT, g);
            long n = rHi - rLo + 1;
            if (n <= 0 || n > 50000)
                return;

            int nRows = (int)n;

            var counts = new int[nRows];
            for (int j = a; j <= b; j++)
            {
                TpoSessionData s = arr[j];
                for (int p = 0; p < s.PerHi.Count; p++)
                {
                    if (s.PerHi[p] < s.PerLo[p]) continue;
                    int r0 = (int)(FloorDiv(s.PerLo[p], g) - rLo);
                    int r1 = (int)(FloorDiv(s.PerHi[p], g) - rLo);
                    for (int r = r0; r <= r1; r++) counts[r]++;
                }
            }

            var offsets = new int[nRows + 1];
            for (int r = 0; r < nRows; r++) offsets[r + 1] = offsets[r] + counts[r];

            // sessions in time order, periods in time order -> cells in time order within every row
            var cells = new int[offsets[nRows]];
            var fill = new int[nRows];
            for (int j = a; j <= b; j++)
            {
                TpoSessionData s = arr[j];
                int rthP = resetAtRth ? RthFirstPeriod(s) : int.MaxValue;
                for (int p = 0; p < s.PerHi.Count; p++)
                {
                    if (s.PerHi[p] < s.PerLo[p]) continue;
                    int letter = p >= rthP ? p - rthP : p;     // ETH from A, RTH again from A
                    int r0 = (int)(FloorDiv(s.PerLo[p], g) - rLo);
                    int r1 = (int)(FloorDiv(s.PerHi[p], g) - rLo);
                    for (int r = r0; r <= r1; r++) cells[offsets[r] + fill[r]++] = letter;
                }
            }

            // POC (ties: row closest to the middle of the range)
            int maxCount = 0, poc = 0;
            long total = 0;
            for (int r = 0; r < nRows; r++)
            {
                total += counts[r];
                if (counts[r] > maxCount) { maxCount = counts[r]; poc = r; }
            }
            double mid = (nRows - 1) / 2.0;
            for (int r = 0; r < nRows; r++)
                if (counts[r] == maxCount && Math.Abs(r - mid) < Math.Abs(poc - mid))
                    poc = r;

            // Value area: standard two-row expansion from the POC, on TPO counts
            int vaLo = poc, vaHi = poc;
            double target = total * (ValueAreaPercent / 100.0);
            double acc = counts[poc];
            while (acc < target && (vaLo > 0 || vaHi < nRows - 1))
            {
                long up = 0, dn = 0;
                if (vaHi + 1 < nRows) up += counts[vaHi + 1];
                if (vaHi + 2 < nRows) up += counts[vaHi + 2];
                if (vaLo - 1 >= 0) dn += counts[vaLo - 1];
                if (vaLo - 2 >= 0) dn += counts[vaLo - 2];

                bool takeUp = vaHi + 1 >= nRows ? false : (vaLo - 1 < 0 ? true : up >= dn);
                if (takeUp)
                {
                    acc += counts[++vaHi];
                    if (vaHi + 1 < nRows) acc += counts[++vaHi];
                }
                else
                {
                    acc += counts[--vaLo];
                    if (vaLo - 1 >= 0) acc += counts[--vaLo];
                }
            }

            // Initial balance: only for a single (not merged) session
            long ibHi = long.MinValue, ibLo = long.MaxValue;
            if (a == b && allowIb)
            {
                TpoSessionData s = arr[a];
                for (int p = 0; p < Math.Min(IbPeriods, s.PerHi.Count); p++)
                {
                    if (s.PerHi[p] < s.PerLo[p]) continue;
                    if (s.PerHi[p] > ibHi) ibHi = s.PerHi[p];
                    if (s.PerLo[p] < ibLo) ibLo = s.PerLo[p];
                }
            }

            pr.RowLo = rLo;
            pr.NRows = nRows;
            pr.Counts = counts;
            pr.Offsets = offsets;
            pr.Cells = cells;
            pr.MaxCount = maxCount;
            pr.Poc = poc;
            pr.VaLo = vaLo;
            pr.VaHi = vaHi;
            pr.IbHi = ibHi;
            pr.IbLo = ibLo;
            pr.OpenTick = arr[a].OpenTick;
        }

        // =====================================================================
        //  RENDERING
        // =====================================================================
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            base.OnRender(chartControl, chartScale);

            if (ChartBars == null || ChartBars.Bars == null || sessions == null || RenderTarget == null)
                return;

            TpoSessionData[] arr;
            lock (sync)
            {
                if (sessions.Count == 0) return;
                arr = sessions.ToArray();
            }

            EnsureDxResources();

            int from = ChartBars.FromIndex;
            int to = ChartBars.ToIndex;
            int g = Math.Max(1, TicksPerRow);
            float rowPx = Math.Abs(chartScale.GetYByValue(TickSize * g) - chartScale.GetYByValue(0));
            float panelTop = ChartPanel.Y;
            float panelBottom = ChartPanel.Y + ChartPanel.H;
            int oldest = Math.Max(0, arr.Length - SessionsToDisplay);
            int lastChartBar = ChartBars.Bars.Count - 1;

            var frameHits = new List<TpoHit>(16);
            bool naked = ShowNakedPoc || ShowNakedVa;

            // newest -> oldest, one profile per merge group (or two for a split session)
            int i = arr.Length - 1;
            while (i >= oldest)
            {
                int a, b;
                bool split;
                lock (sync)
                {
                    GetGroup(arr, i, out a, out b);
                    split = a == b && IsSplit(arr[a].Begin);
                }
                i = a - 1;

                int firstBar = arr[a].FirstBar;
                int lastBar = Math.Min(arr[b].LastBar, lastChartBar);
                if (firstBar < 0 || lastBar < 0 || firstBar > lastChartBar) continue;
                if (firstBar > to) continue;        // right of the visible range
                if (lastBar < from && !naked) break; // older profiles are further left, off screen

                bool hasLive = b == arr.Length - 1;
                bool selected = selectedBegin != DateTime.MinValue && selectedBegin >= arr[a].Begin && selectedBegin <= arr[b].Begin;

                if (split)
                {
                    TpoSplit sp = GetSplit(arr[a], lastChartBar, g);

                    // ETH: positioned on the bars before RTH. Live: reserve the time left until the RTH open.
                    if (sp.EthFirst >= 0)
                    {
                        bool ethLive = hasLive && sp.RthFirst < 0;
                        int nEth = Math.Max(1, sp.EthLast - sp.EthFirst + 1);
                        if (ethLive) nEth = Math.Max(nEth, MinutesToRthOpen(arr[a].Begin) / barMinutes);
                        DrawOne(chartControl, chartScale, sp.Eth, sp.EthFirst, sp.EthLast, nEth, ethLive, false, true, true, selected,
                            arr[a].Begin, g, rowPx, panelTop, panelBottom, from, lastChartBar, frameHits);
                    }

                    // RTH (open -> end of session). Live: reserve the width up to the session end.
                    if (sp.RthFirst >= 0)
                    {
                        bool rthLive = hasLive && sp.RthLast >= lastChartBar;
                        int nRth = Math.Max(1, sp.RthLast - sp.RthFirst + 1);
                        if (rthLive)
                        {
                            int mins = (int)(ToRthTime(arr[a].End) - sp.RthOpen).TotalMinutes;
                            if (mins <= 0) mins = RthLengthMinutes();
                            nRth = Math.Max(nRth, mins / barMinutes);
                        }
                        DrawOne(chartControl, chartScale, sp.Rth, sp.RthFirst, sp.RthLast, nRth, rthLive, false, false, true, selected,
                            arr[a].Begin, g, rowPx, panelTop, panelBottom, from, lastChartBar, frameHits);
                    }
                    continue;
                }

                TpoProfile pr = GetProfile(arr, a, b, g);

                // a profile that contains the live session reserves the width of the full session
                int nBars = Math.Max(1, lastBar - firstBar + 1);
                if (hasLive && isMinuteChart)
                {
                    int expected = (int)Math.Ceiling((arr[b].End - arr[b].Begin).TotalMinutes / barMinutes);
                    nBars = Math.Max(nBars, arr[b].FirstBar - firstBar + expected);
                }

                DrawOne(chartControl, chartScale, pr, firstBar, lastBar, nBars, hasLive, b > a, false, false, selected,
                    arr[a].Begin, g, rowPx, panelTop, panelBottom, from, lastChartBar, frameHits);
            }

            if (ShowComposite)
                RenderComposite(chartScale, arr, panelTop, panelBottom);

            // drawn last: always on top of the session profiles and of the composite
            if (ShowDeltaColumns)
                RenderDeltaColumns(chartControl, chartScale, g, rowPx, panelTop, panelBottom, lastChartBar);

            hits = frameHits;
        }

        // Live delta columns: one column per TPO period of the current session, right of the last candle.
        // Each block = delta traded at that row during that period. Same rows as the TPO profiles.
        private void RenderDeltaColumns(ChartControl cc, ChartScale cs, int g, float rowPx, float panelTop, float panelBottom, int lastChartBar)
        {
            lock (deltaSync)
            {
                if (!deltaLoaded || deltaByMinute == null || deltaByMinute.Count == 0 || deltaBegin == DateTime.MinValue)
                    return;

                // which part of the session: full, or only the current part (ETH before the RTH open, RTH after)
                int lastMinute = int.MinValue;
                foreach (int mi in deltaByMinute.Keys) if (mi > lastMinute) lastMinute = mi;
                int minsToOpen = MinutesToRthOpen(deltaBegin);
                DateTime rthOpen = deltaBegin.AddMinutes(minsToOpen);
                deltaRthFirstPeriod = rthOpen < deltaEnd ? (int)Math.Ceiling(minsToOpen / (double)effPeriod) : -1;
                DateTime lastTime = deltaBegin.AddMinutes(lastMinute);

                DateTime segStart = deltaBegin, segEnd = DateTime.MaxValue;
                if (!DeltaFullSession)
                {
                    if (lastTime >= rthOpen) segStart = rthOpen;
                    else segEnd = rthOpen;
                }

                if (deltaCols == null || deltaColsVersion != deltaVersion || deltaColsG != g
                    || deltaColsFull != DeltaFullSession || deltaColsSegStart != segStart)
                {
                    var cols = new Dictionary<int, DeltaColumn>();
                    long maxAbs = 0;
                    int maxLen = 1, maxLenShort = 1;

                    foreach (var km in deltaByMinute)
                    {
                        DateTime mt = deltaBegin.AddMinutes(km.Key);
                        if (mt < segStart || mt >= segEnd) continue;

                        int p = (int)Math.Floor((mt - segStart).TotalMinutes / effPeriod);
                        DeltaColumn col;
                        if (!cols.TryGetValue(p, out col)) { col = new DeltaColumn { Period = p }; cols[p] = col; }

                        foreach (var kv in km.Value)
                        {
                            long row = FloorDiv(kv.Key, g);
                            long ex;
                            col.Rows[row] = (col.Rows.TryGetValue(row, out ex) ? ex : 0) + kv.Value;
                            if (row < col.LoRow) col.LoRow = row;
                            if (row > col.HiRow) col.HiRow = row;
                        }

                        Dictionary<long, long> vm;
                        if (volByMinute.TryGetValue(km.Key, out vm))
                            foreach (var kv in vm)
                            {
                                long row = FloorDiv(kv.Key, g);
                                long ex;
                                col.Vol[row] = (col.Vol.TryGetValue(row, out ex) ? ex : 0) + kv.Value;
                            }
                    }

                    var list = new List<DeltaColumn>(cols.Values);
                    list.Sort((x, y) => x.Period.CompareTo(y.Period));
                    foreach (DeltaColumn col in list)
                    {
                        foreach (long v in col.Rows.Values)
                        {
                            col.Total += v;
                            if (Math.Abs(v) > maxAbs) maxAbs = Math.Abs(v);
                            int len = v.ToString(CultureInfo.InvariantCulture).Length;
                            if (len > maxLen) maxLen = len;
                            int lenS = ShortNumber(v).Length;
                            if (lenS > maxLenShort) maxLenShort = lenS;
                        }

                        // period POC = row with the most volume (ties: closest to the middle of the column)
                        long best = -1;
                        double mid = (col.LoRow + col.HiRow) / 2.0;
                        foreach (var kv in col.Vol)
                            if (kv.Value > best || (kv.Value == best && Math.Abs(kv.Key - mid) < Math.Abs(col.PocRow - mid)))
                            {
                                best = kv.Value;
                                col.PocRow = kv.Key;
                            }
                        col.MaxVol = Math.Max(0, best);
                        foreach (long tv in col.Vol.Values) col.TotalVol += tv;
                        foreach (long dv in col.Rows.Values) if (Math.Abs(dv) > col.MaxAbsDelta) col.MaxAbsDelta = Math.Abs(dv);
                        ComputeColumnVa(col);
                    }

                    deltaCols = list;
                    deltaColsMaxAbs = maxAbs;
                    deltaColsMaxLen = maxLen;
                    deltaColsMaxLenShort = maxLenShort;
                    deltaColsVersion = deltaVersion;
                    deltaColsG = g;
                    deltaColsFull = DeltaFullSession;
                    deltaColsSegStart = segStart;
                }
            }

            List<DeltaColumn> columns = deltaCols;
            if (columns == null || columns.Count == 0 || deltaPosDx == null) return;

            float barDist = (float)cc.Properties.BarDistance;
            float xStart = cc.GetXByBarIndex(ChartBars, lastChartBar) + barDist * 0.5f + DeltaOffsetPx;
            // scales with zoom like the profile blocks: one column = one TPO period wide
            // (30 min TPO on a 30 min chart = 1 bar), the column fills Column Width % of it
            // column width = Column Width % of one TPO period (scales with zoom); the gap is added
            // BETWEEN columns, so changing it never changes the column width
            float periodPx = (effPeriod / (float)barMinutes) * barDist;
            TpoDeltaMode dmode = DeltaMode;
            bool profileMode = dmode != TpoDeltaMode.Blocks;
            // Column Width works in both modes; in Profile Mode it never goes below Profile Mode Min Width
            int widthPct = profileMode ? Math.Max(DeltaColumnWidthPercent, DeltaProfileWidthPercent) : DeltaColumnWidthPercent;
            float colW = Math.Max(1f, periodPx * (widthPct / 100f));
            float step = colW + DeltaColumnGapPx;
            float gapY = rowPx >= 4f ? 1f : 0f;
            int firstP = columns[0].Period;
            double maxAbsDelta = Math.Max(1, deltaColsMaxAbs);

            // numbers: all or none, all in the same form. Full numbers when the LONGEST one fits in a block,
            // otherwise short form (-12345 -> -12.3K) when the longest short one fits, otherwise none.
            int font = (int)Math.Min(12, Math.Floor(rowPx * 0.55f));
            bool rowsOk = font >= 7 && rowPx >= 11f;
            bool fullFits = deltaColsMaxLen * font * 0.62f <= colW - 2f;
            bool shortFits = deltaColsMaxLenShort * font * 0.62f <= colW - 2f;
            bool numbers = rowsOk && (fullFits || shortFits);
            bool shortNumbers = numbers && !fullFits;
            if (numbers) EnsureDeltaTextFormat(font);

            foreach (DeltaColumn col in columns)
            {
                if (col.HiRow < col.LoRow) continue;
                float x = xStart + (col.Period - firstP) * step;

                for (long row = col.LoRow; row <= col.HiRow; row++)
                {
                    long t0 = row * g;
                    float yTop = cs.GetYByValue((t0 + g - 0.5) * TickSize);
                    float yBot = cs.GetYByValue((t0 - 0.5) * TickSize);
                    float top = Math.Min(yTop, yBot);
                    float h = Math.Max(1f, Math.Abs(yBot - yTop) - gapY);
                    if (top + h < panelTop || top > panelBottom) continue;

                    long d;
                    col.Rows.TryGetValue(row, out d);

                    // Volume Profile: length = volume / period POC volume. Delta Profile: length = |delta| / period max |delta|.
                    // In both, the color is the delta (green / red, stronger = bigger delta).
                    float bw = colW;
                    if (dmode == TpoDeltaMode.VolumeProfile)
                    {
                        long v;
                        if (!col.Vol.TryGetValue(row, out v) || v <= 0 || col.MaxVol <= 0) continue;
                        bw = Math.Max(1f, colW * (v / (float)col.MaxVol));
                    }
                    else if (dmode == TpoDeltaMode.DeltaProfile)
                    {
                        if (!col.Vol.ContainsKey(row)) continue;
                        bw = col.MaxAbsDelta > 0 ? Math.Max(1f, colW * (Math.Abs(d) / (float)col.MaxAbsDelta)) : 1f;
                    }

                    SolidColorBrush br;
                    if (d == 0) br = deltaNeutralDx;
                    else
                    {
                        float a = (float)(0.25 + 0.75 * Math.Abs(d) / maxAbsDelta);
                        Color4 c = d > 0 ? deltaPosColor : deltaNegColor;
                        br = d > 0 ? deltaPosDx : deltaNegDx;
                        br.Color = new Color4(c.Red, c.Green, c.Blue, a);
                    }
                    RenderTarget.FillRectangle(new RectangleF(x, top, bw, h), br);

                    if (ShowDeltaPoc && row == col.PocRow && DeltaPocStroke != null && DeltaPocStroke.BrushDX != null)
                    {
                        float sw = DeltaPocStroke.Width;
                        RenderTarget.DrawRectangle(new RectangleF(x + sw * 0.5f, top + sw * 0.5f, bw - sw, h - sw),
                            DeltaPocStroke.BrushDX, sw, DeltaPocStroke.StrokeStyle);
                    }

                    if (numbers && col.Rows.ContainsKey(row) && deltaTextFormat != null)
                        RenderTarget.DrawText(shortNumbers ? ShortNumber(d) : d.ToString(CultureInfo.InvariantCulture),
                            deltaTextFormat, new RectangleF(x, top, colW, h), deltaTextDx);
                }

                // value area lines of the period (Volume Profile mode)
                if (dmode == TpoDeltaMode.VolumeProfile && ShowDeltaVaLines && col.VaHiRow != long.MinValue
                    && DeltaVaStroke != null && DeltaVaStroke.BrushDX != null)
                {
                    float yVah = cs.GetYByValue((col.VaHiRow * g + (g - 1) / 2.0) * TickSize);
                    float yVal = cs.GetYByValue((col.VaLoRow * g + (g - 1) / 2.0) * TickSize);
                    RenderTarget.DrawLine(new Vector2(x, yVah), new Vector2(x + colW, yVah), DeltaVaStroke.BrushDX, DeltaVaStroke.Width, DeltaVaStroke.StrokeStyle);
                    RenderTarget.DrawLine(new Vector2(x, yVal), new Vector2(x + colW, yVal), DeltaVaStroke.BrushDX, DeltaVaStroke.Width, DeltaVaStroke.StrokeStyle);
                }

                // total delta of the period below the column: same bold font as the letter, green / red
                if (ShowDeltaTotal)
                {
                    int tf = TotalsFontSize(colW);
                    EnsureDeltaTotalFormat(tf);
                    float yFoot = cs.GetYByValue((col.LoRow * g - 0.5) * TickSize);
                    string tot = col.Total.ToString(CultureInfo.InvariantCulture);
                    if (tot.Length * tf * 0.65f > colW) tot = ShortNumber(col.Total);
                    float boxW = Math.Max(colW, tot.Length * tf * 0.65f + 4f);
                    SolidColorBrush tb = deltaTextDx;
                    if (col.Total != 0)
                    {
                        Color4 c = col.Total > 0 ? deltaPosColor : deltaNegColor;
                        tb = col.Total > 0 ? deltaPosDx : deltaNegDx;
                        tb.Color = new Color4(c.Red, c.Green, c.Blue, 1f);
                    }
                    RenderTarget.DrawText(tot, deltaTotalFormat,
                        new RectangleF(x + colW * 0.5f - boxW * 0.5f, yFoot + tf * 0.1f, boxW, tf * 1.4f), tb);
                }

                // total volume of the period: below the total delta (or right below the column without it)
                if (ShowDeltaTotalVolume)
                {
                    int vf = TotalsFontSize(colW);
                    EnsureDeltaTotalFormat(vf);
                    float yFoot = cs.GetYByValue((col.LoRow * g - 0.5) * TickSize) + vf * 0.1f;
                    if (ShowDeltaTotal) yFoot += vf * 1.4f;
                    // full number when it fits in the column, otherwise short form (50660 -> 50.7K)
                    string tv = col.TotalVol.ToString(CultureInfo.InvariantCulture);
                    if (tv.Length * vf * 0.65f > colW) tv = ShortNumber(col.TotalVol);
                    float boxW = Math.Max(colW, tv.Length * vf * 0.65f + 4f);
                    RenderTarget.DrawText(tv, deltaTotalFormat,
                        new RectangleF(x + colW * 0.5f - boxW * 0.5f, yFoot, boxW, vf * 1.4f), deltaTextDx);
                }

                // period letter above the column: always shown, bold, sized on the column width (10-20 px)
                {
                    int hf = (int)Math.Max(10, Math.Min(20, colW * 0.8f));
                    EnsureDeltaHeaderFormat(hf);
                    float yHead = cs.GetYByValue((col.HiRow * g + g - 0.5) * TickSize);
                    int li = col.Period;
                    if (deltaColsSegStart == deltaBegin && deltaRthFirstPeriod >= 0 && li >= deltaRthFirstPeriod)
                        li -= deltaRthFirstPeriod;                     // full session: RTH again from A
                    string letter = LetterSet[li % LetterSet.Length].ToString();
                    float boxW = Math.Max(colW, hf * 1.2f);
                    RenderTarget.DrawText(letter, deltaHeaderFormat,
                        new RectangleF(x + colW * 0.5f - boxW * 0.5f, yHead - hf * 1.5f, boxW, hf * 1.4f), deltaTextDx);
                }
            }
        }

        // 950 -> "950", 50660 -> "50.7K", 250400 -> "250K", 1234567 -> "1.23M"
        private static string ShortNumber(long v)
        {
            double a = Math.Abs((double)v);
            string sign = v < 0 ? "-" : "";
            if (a >= 1000000) return sign + (a / 1000000.0).ToString(a >= 10000000 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + "M";
            if (a >= 100000) return sign + (a / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "K";
            if (a >= 1000) return sign + (a / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
            return v.ToString(CultureInfo.InvariantCulture);
        }

        // Value area of one period column, on volume: standard two-row expansion from the period POC
        private void ComputeColumnVa(DeltaColumn col)
        {
            if (col.HiRow < col.LoRow || col.PocRow == long.MinValue) return;

            int n = (int)(col.HiRow - col.LoRow + 1);
            var vols = new long[n];
            long total = 0;
            for (int i = 0; i < n; i++)
            {
                long v;
                col.Vol.TryGetValue(col.LoRow + i, out v);
                vols[i] = v;
                total += v;
            }

            int poc = (int)(col.PocRow - col.LoRow);
            int lo = poc, hi = poc;
            double target = total * (ValueAreaPercent / 100.0);
            double acc = vols[poc];
            while (acc < target && (lo > 0 || hi < n - 1))
            {
                long up = 0, dn = 0;
                if (hi + 1 < n) up += vols[hi + 1];
                if (hi + 2 < n) up += vols[hi + 2];
                if (lo - 1 >= 0) dn += vols[lo - 1];
                if (lo - 2 >= 0) dn += vols[lo - 2];

                bool takeUp = hi + 1 >= n ? false : (lo - 1 < 0 ? true : up >= dn);
                if (takeUp)
                {
                    acc += vols[++hi];
                    if (hi + 1 < n) acc += vols[++hi];
                }
                else
                {
                    acc += vols[--lo];
                    if (lo - 1 >= 0) acc += vols[--lo];
                }
            }

            col.VaLoRow = col.LoRow + lo;
            col.VaHiRow = col.LoRow + hi;
        }

        // totals font: about half of the period letter (letter = 10-20 px, totals = 7-10 px)
        private static int TotalsFontSize(float colW)
        {
            return (int)Math.Max(7, Math.Min(10, colW * 0.4f));
        }

        private void EnsureDeltaTotalFormat(int font)
        {
            if (deltaTotalFormat != null && deltaTotalFont == font) return;
            try { deltaTotalFormat?.Dispose(); } catch { }
            deltaTotalFormat = new TextFormat(Core.Globals.DirectWriteFactory, "Segoe UI",
                SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, font)
            {
                TextAlignment = SharpDX.DirectWrite.TextAlignment.Center,
                ParagraphAlignment = ParagraphAlignment.Center,
                WordWrapping = WordWrapping.NoWrap
            };
            deltaTotalFont = font;
        }

        private void EnsureDeltaHeaderFormat(int font)
        {
            if (deltaHeaderFormat != null && deltaHeaderFont == font) return;
            try { deltaHeaderFormat?.Dispose(); } catch { }
            deltaHeaderFormat = new TextFormat(Core.Globals.DirectWriteFactory, "Segoe UI",
                SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, font)
            {
                TextAlignment = SharpDX.DirectWrite.TextAlignment.Center,
                ParagraphAlignment = ParagraphAlignment.Center,
                WordWrapping = WordWrapping.NoWrap
            };
            deltaHeaderFont = font;
        }

        private void EnsureDeltaTextFormat(int font)
        {
            if (deltaTextFormat != null && deltaFont == font) return;
            try { deltaTextFormat?.Dispose(); } catch { }
            deltaTextFormat = new TextFormat(Core.Globals.DirectWriteFactory, "Consolas", font)
            {
                TextAlignment = SharpDX.DirectWrite.TextAlignment.Center,
                ParagraphAlignment = ParagraphAlignment.Center,
                WordWrapping = WordWrapping.NoWrap
            };
            deltaFont = font;
        }

        // Composite TPO of ALL sessions on the chart, drawn in the right margin: bars grow from the right
        // edge (minus Composite Offset) toward the left. Same rows (Ticks Per Row) as the session profiles.
        private void RenderComposite(ChartScale cs, TpoSessionData[] arr, float panelTop, float panelBottom)
        {
            if (arr.Length == 0) return;

            // own grouping, 0 = same as the session profiles
            int g = CompositeTicksPerRow > 0 ? CompositeTicksPerRow : Math.Max(1, TicksPerRow);
            float rowPx = Math.Abs(cs.GetYByValue(TickSize * g) - cs.GetYByValue(0));

            long versionSum = 0;
            for (int j = 0; j < arr.Length; j++) versionSum += arr[j].Version;

            if (compositeProfile == null || versionSum != compositeVersionSum || arr.Length != compositeCount
                || g != compositeG || ValueAreaPercent != compositeVa)
            {
                var pr = new TpoProfile();
                lock (sync) { Build(pr, arr, 0, arr.Length - 1, g, false); }
                compositeProfile = pr;
                compositeVersionSum = versionSum;
                compositeCount = arr.Length;
                compositeG = g;
                compositeVa = ValueAreaPercent;
            }

            TpoProfile c = compositeProfile;
            if (c.NRows == 0 || c.MaxCount <= 0) return;

            float right = ChartPanel.X + ChartPanel.W - CompositeOffsetPx;
            float gapY = rowPx >= 4f ? 1f : 0f;

            for (int r = 0; r < c.NRows; r++)
            {
                int n = c.Counts[r];
                if (n == 0) continue;

                long t0 = (c.RowLo + r) * g;
                float yTop = cs.GetYByValue((t0 + g - 0.5) * TickSize);
                float yBot = cs.GetYByValue((t0 - 0.5) * TickSize);
                float top = Math.Min(yTop, yBot);
                float h = Math.Max(1f, Math.Abs(yBot - yTop) - gapY);

                if (top + h < panelTop || top > panelBottom)
                    continue;

                float w = CompositeWidthPx * (n / (float)c.MaxCount);
                if (w < 0.5f) continue;

                SolidColorBrush brush = r == c.Poc ? compPocBrushDx : ((r >= c.VaLo && r <= c.VaHi) ? compVaBrushDx : compProfileBrushDx);
                RenderTarget.FillRectangle(new RectangleF(right - w, top, w, h), brush);
            }
        }

        // Draws one profile (naked levels, profile, hit box, selection box)
        private void DrawOne(ChartControl cc, ChartScale cs, TpoProfile pr, int firstBar, int lastBar, int nBars,
            bool isLive, bool merged, bool eth, bool split, bool selected, DateTime hitBegin,
            int g, float rowPx, float panelTop, float panelBottom, int from, int lastChartBar, List<TpoHit> frameHits)
        {
            if (pr == null || pr.NRows == 0 || pr.MaxCount <= 0 || firstBar < 0)
                return;

            float barDist = (float)cc.Properties.BarDistance;
            float left = cc.GetXByBarIndex(ChartBars, firstBar) - barDist * 0.5f;
            float sessW = nBars * barDist;
            float panelRight = ChartPanel.X + ChartPanel.W;

            // ---- naked POC / VAH / VAL: from the end of the profile to the right edge ----
            if ((ShowNakedPoc || ShowNakedVa) && !isLive)
            {
                UpdateNaked(pr, lastBar + 1, lastChartBar, g);
                float x0 = Math.Max(left + sessW, ChartPanel.X);
                if (x0 < panelRight)
                {
                    if (ShowNakedVa && pr.ValTouch < 0) DrawRowLine(cs, NakedVaStroke, pr, pr.VaLo, g, x0, panelRight, panelTop, panelBottom);
                    if (ShowNakedVa && pr.VahTouch < 0) DrawRowLine(cs, NakedVaStroke, pr, pr.VaHi, g, x0, panelRight, panelTop, panelBottom);
                    if (ShowNakedPoc && pr.PocTouch < 0) DrawRowLine(cs, NakedPocStroke, pr, pr.Poc, g, x0, panelRight, panelTop, panelBottom);
                }
            }

            if (Math.Max(lastBar, firstBar + nBars - 1) < from)
                return;   // off screen on the left

            float bl, bt, br, bb;
            if (!RenderProfile(cc, cs, pr, left, sessW, merged, eth, split, isLive, g, rowPx, panelTop, panelBottom, out bl, out bt, out br, out bb))
                return;

            frameHits.Add(new TpoHit { L = bl, T = bt, R = br, B = bb, Begin = hitBegin });

            if (selected && SelectionStroke != null && SelectionStroke.BrushDX != null)
            {
                var box = new RectangleF(bl - 3f, bt - 3f, (br - bl) + 6f, (bb - bt) + 6f);
                RenderTarget.DrawRectangle(box, SelectionStroke.BrushDX, SelectionStroke.Width, SelectionStroke.StrokeStyle);
            }
        }

        // ---------------- RTH / ETH ----------------
        private TimeZoneInfo GetRthTz()
        {
            if (rthTz != null && rthTzId == RthTimeZone)
                return rthTz;

            rthTzId = RthTimeZone;
            try { rthTz = TimeZoneInfo.FindSystemTimeZoneById(RthTimeZone); }
            catch
            {
                rthTz = Core.Globals.GeneralOptions.TimeZoneInfo;
                Log("SessionTPO: unknown RTH time zone '" + RthTimeZone + "', using the NinjaTrader time zone.", LogLevel.Warning);
            }
            return rthTz;
        }

        // chart time (NinjaTrader time zone) -> RTH time zone
        private DateTime ToRthTime(DateTime chartTime)
        {
            try { return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(chartTime, DateTimeKind.Unspecified), Core.Globals.GeneralOptions.TimeZoneInfo, GetRthTz()); }
            catch { return chartTime; }
        }

        private static TimeSpan HhmmToSpan(int hhmm)
        {
            return new TimeSpan(Math.Max(0, Math.Min(23, hhmm / 100)), Math.Max(0, Math.Min(59, hhmm % 100)), 0);
        }

        private bool InRth(DateTime rthTime)
        {
            TimeSpan tod = rthTime.TimeOfDay, rs = HhmmToSpan(RthStartTime), re = HhmmToSpan(RthEndTime);
            return rs < re ? (tod >= rs && tod < re) : (tod >= rs || tod < re);   // also handles RTH across midnight
        }

        // RTH open (in RTH time) of the RTH that contains rthTime
        private DateTime RthOpenFor(DateTime rthTime)
        {
            TimeSpan rs = HhmmToSpan(RthStartTime);
            DateTime open = rthTime.Date + rs;
            if (open > rthTime) open = open.AddDays(-1);
            return open;
        }

        private int RthLengthMinutes()
        {
            double m = (HhmmToSpan(RthEndTime) - HhmmToSpan(RthStartTime)).TotalMinutes;
            if (m <= 0) m += 1440;
            return (int)m;
        }

        // minutes from the session start to the next RTH open
        private int MinutesToRthOpen(DateTime sessionBegin)
        {
            DateTime b = ToRthTime(sessionBegin);
            DateTime open = b.Date + HhmmToSpan(RthStartTime);
            if (open <= b) open = open.AddDays(1);
            return (int)(open - b).TotalMinutes;
        }

        private void AddToSegment(TpoSessionData seg, DateTime barStart, DateTime segBegin, double h, double l, double o)
        {
            int p = (int)Math.Floor((barStart - segBegin).TotalMinutes / effPeriod);
            if (p < 0) p = 0;
            if (p > 5000) return;

            while (seg.PerHi.Count <= p)
            {
                seg.PerHi.Add(long.MinValue);
                seg.PerLo.Add(long.MaxValue);
            }

            long hi = (long)Math.Round(h / TickSize), lo = (long)Math.Round(l / TickSize);
            if (hi > seg.PerHi[p]) seg.PerHi[p] = hi;
            if (lo < seg.PerLo[p]) seg.PerLo[p] = lo;
            if (hi > seg.Hi) seg.Hi = hi;
            if (lo < seg.Lo) seg.Lo = lo;
            if (seg.OpenTick == long.MinValue) seg.OpenTick = (long)Math.Round(o / TickSize);
        }

        // RTH and ETH profiles of one session, built from the chart bars (cached; rebuilt only when the session changes).
        // RTH letters start at A at the RTH open. ETH = every bar of the session outside RTH.
        private TpoSplit GetSplit(TpoSessionData s, int lastChartBar, int g)
        {
            TpoSplit sp;
            int last = Math.Min(s.LastBar, lastChartBar);
            if (splitCache.TryGetValue(s.Begin, out sp)
                && sp.Version == s.Version && sp.LastBar == last && sp.G == g && sp.Va == ValueAreaPercent && sp.Ib == IbPeriods
                && sp.Rs == RthStartTime && sp.Re == RthEndTime && sp.Tz == RthTimeZone)
                return sp;

            sp = new TpoSplit
            {
                Version = s.Version,
                LastBar = last,
                G = g,
                Va = ValueAreaPercent,
                Ib = IbPeriods,
                Rs = RthStartTime,
                Re = RthEndTime,
                Tz = RthTimeZone
            };
            splitCache[s.Begin] = sp;

            var bars = ChartBars.Bars;
            var eth = new TpoSessionData { Begin = s.Begin };
            var rth = new TpoSessionData();
            DateTime rthOpen = DateTime.MinValue;

            for (int k = Math.Max(0, s.FirstBar); k <= last; k++)
            {
                DateTime start = bars.GetTime(k).AddMinutes(-barMinutes);   // chart time zone
                DateTime rthStart = ToRthTime(start);
                double h = bars.GetHigh(k), l = bars.GetLow(k), o = bars.GetOpen(k);

                // ETH = from the session start to the RTH open. From the RTH open to the end of the
                // session (including the hour after the RTH close) everything belongs to RTH.
                if (sp.RthFirst >= 0 || InRth(rthStart))
                {
                    if (sp.RthFirst < 0) { sp.RthFirst = k; rthOpen = RthOpenFor(rthStart); sp.RthOpen = rthOpen; }
                    sp.RthLast = k;
                    AddToSegment(rth, rthStart, rthOpen, h, l, o);
                }
                else
                {
                    if (sp.EthFirst < 0) sp.EthFirst = k;
                    sp.EthLast = k;
                    AddToSegment(eth, start, s.Begin, h, l, o);
                }
            }

            if (sp.EthFirst >= 0) Build(sp.Eth, new[] { eth }, 0, 0, g, true);    // IB = first periods of ETH
            if (sp.RthFirst >= 0) Build(sp.Rth, new[] { rth }, 0, 0, g, true);

            if (splitCache.Count > 2000) splitCache.Clear();
            return sp;
        }

        // Price of the center of a row
        private double RowPrice(TpoProfile pr, int row, int g)
        {
            return ((pr.RowLo + row) * g + (g - 1) / 2.0) * TickSize;
        }

        // Finds the first bar after the profile that touched its POC / VAH / VAL. Incremental: closed bars are
        // scanned once; only the forming bar is checked again on the next frame.
        private void UpdateNaked(TpoProfile pr, int startBar, int lastChartBar, int g)
        {
            if (pr.PocTouch >= 0 && pr.VahTouch >= 0 && pr.ValTouch >= 0)
                return;

            if (pr.NakedScanFrom < startBar) pr.NakedScanFrom = startBar;

            double pPoc = RowPrice(pr, pr.Poc, g);
            double pVah = RowPrice(pr, pr.VaHi, g);
            double pVal = RowPrice(pr, pr.VaLo, g);
            var bars = ChartBars.Bars;

            for (int k = pr.NakedScanFrom; k <= lastChartBar; k++)
            {
                double h = bars.GetHigh(k), l = bars.GetLow(k);
                if (pr.PocTouch < 0 && l <= pPoc && h >= pPoc) pr.PocTouch = k;
                if (pr.VahTouch < 0 && l <= pVah && h >= pVah) pr.VahTouch = k;
                if (pr.ValTouch < 0 && l <= pVal && h >= pVal) pr.ValTouch = k;
                if (pr.PocTouch >= 0 && pr.VahTouch >= 0 && pr.ValTouch >= 0) break;
            }

            // next time start again from the forming bar (its high / low can still change)
            pr.NakedScanFrom = Math.Max(startBar, lastChartBar);
        }

        // Draws one profile; returns its bounds (left, top, right, bottom) in render pixels
        private bool RenderProfile(ChartControl cc, ChartScale cs, TpoProfile pr, float left, float sessW, bool merged, bool eth, bool split, bool isLive,
            int g, float rowPx, float panelTop, float panelBottom,
            out float boxL, out float boxT, out float boxR, out float boxB)
        {
            boxL = boxT = boxR = boxB = 0f;
            if (pr.NRows == 0 || pr.MaxCount <= 0 || pr.Counts == null)
                return false;

            float right = left + sessW;

            // longest row = exactly ProfileWidthPercent % of the session width.
            // Live profile only: one TPO is never wider than its own time period (1 bar for 30 min TPO on a
            // 30 min chart), so a young session does not stretch its first letters across the whole session.
            float cellW = sessW * (ProfileWidthPercent / 100f) / pr.MaxCount;
            if (isLive)
            {
                float periodPx = (effPeriod / (float)barMinutes) * (float)ChartControl.Properties.BarDistance;
                cellW = Math.Min(cellW, periodPx);
            }
            if (cellW < 0.3f) cellW = 0.3f;

            // letters only when they are readable, otherwise blocks.
            // Split RTH / ETH profiles: always blocks, with the letter drawn on each block when it fits.
            int font = (int)Math.Floor(Math.Min(rowPx, cellW * 1.5f) * 0.85f);
            bool lettersFit = font >= LetterFontMin;
            if (lettersFit) EnsureLetterLayouts(Math.Min(font, LetterFontMax));

            TpoDisplayMode mode = split ? TpoDisplayMode.Blocks : DisplayMode;
            if (mode == TpoDisplayMode.Letters && !lettersFit) mode = TpoDisplayMode.Blocks;
            bool lettersOnBlocks = split && lettersFit;

            float gapX = (mode == TpoDisplayMode.Blocks && cellW >= 4f) ? 1f : 0f;
            float gapY = rowPx >= 4f ? 1f : 0f;

            int[] counts = pr.Counts, offsets = pr.Offsets, cells = pr.Cells;

            for (int r = 0; r < pr.NRows; r++)
            {
                int c = counts[r];
                if (c == 0) continue;

                long t0 = (pr.RowLo + r) * g;
                float yTop = cs.GetYByValue((t0 + g - 0.5) * TickSize);
                float yBot = cs.GetYByValue((t0 - 0.5) * TickSize);
                float top = Math.Min(yTop, yBot);
                float h = Math.Max(1f, Math.Abs(yBot - yTop));

                if (top + h < panelTop || top > panelBottom)
                    continue;

                int kind = r == pr.Poc ? 2 : ((r >= pr.VaLo && r <= pr.VaHi) ? 1 : 0);   // 0 profile, 1 VA, 2 POC
                SolidColorBrush brush = eth
                    ? (kind == 2 ? ethPocBrushDx : (kind == 1 ? ethVaBrushDx : ethProfileBrushDx))
                    : (kind == 2 ? pocBrushDx : (kind == 1 ? vaBrushDx : profileBrushDx));
                float hh = Math.Max(1f, h - gapY);

                if (mode == TpoDisplayMode.Histogram)
                {
                    RenderTarget.FillRectangle(new RectangleF(left, top, c * cellW, hh), brush);
                }
                else if (mode == TpoDisplayMode.Letters)
                {
                    float cy = top + h * 0.5f - letterH * 0.5f;
                    int o = offsets[r];
                    for (int k = 0; k < c; k++)
                    {
                        TextLayout lay = letterLayouts[cells[o + k] % LetterSet.Length];
                        float cx = left + k * cellW + cellW * 0.5f - letterW * 0.5f;
                        RenderTarget.DrawTextLayout(new Vector2(cx, cy), lay, brush);
                    }
                }
                else
                {
                    float w = Math.Max(0.3f, cellW - gapX);
                    for (int k = 0; k < c; k++)
                        RenderTarget.FillRectangle(new RectangleF(left + k * cellW, top, w, hh), brush);

                    // letters on the blocks (split profiles, zoomed in): black or white for contrast with the block
                    if (lettersOnBlocks)
                    {
                        SolidColorBrush txt = blockTextDark[(eth ? 3 : 0) + kind] ? letterDarkDx : letterLightDx;
                        float cy = top + h * 0.5f - letterH * 0.5f;
                        int o = offsets[r];
                        for (int k = 0; k < c; k++)
                        {
                            TextLayout lay = letterLayouts[cells[o + k] % LetterSet.Length];
                            float cx = left + k * cellW + w * 0.5f - letterW * 0.5f;
                            RenderTarget.DrawTextLayout(new Vector2(cx, cy), lay, txt);
                        }
                    }
                }
            }

            // ---- POC / VAH / VAL lines across the profile ----
            if (ShowValLine) DrawRowLine(cs, ValStroke, pr, pr.VaLo, g, left, right, panelTop, panelBottom);
            if (ShowVahLine) DrawRowLine(cs, VahStroke, pr, pr.VaHi, g, left, right, panelTop, panelBottom);
            if (ShowPocLine) DrawRowLine(cs, PocStroke, pr, pr.Poc, g, left, right, panelTop, panelBottom);

            // ---- Initial balance (single sessions only): vertical line IbOffsetPx left of the profile ----
            float markRight = left - 2f;   // right edge available for the open marker
            if (ShowInitialBalance && pr.IbHi >= pr.IbLo && IbStroke != null && IbStroke.BrushDX != null)
            {
                long ibTopRow = FloorDiv(pr.IbHi, g) * g + g;
                long ibBotRow = FloorDiv(pr.IbLo, g) * g;
                float y0 = cs.GetYByValue((ibTopRow - 0.5) * TickSize);
                float y1 = cs.GetYByValue((ibBotRow - 0.5) * TickSize);
                float x = left - IbOffsetPx - IbStroke.Width * 0.5f;
                RenderTarget.DrawLine(new Vector2(x, y0), new Vector2(x, y1), IbStroke.BrushDX, IbStroke.Width, IbStroke.StrokeStyle);
                markRight = x - IbStroke.Width * 0.5f - 3f;
            }

            // ---- Open marker (first session of the profile): horizontal bar left of the IB line ----
            if (ShowOpen && pr.OpenTick != long.MinValue && openBrushDx != null)
            {
                long ot = FloorDiv(pr.OpenTick, g) * g;
                float y = cs.GetYByValue((ot + (g - 1) / 2.0) * TickSize);
                float len = OpenMarkerSize;
                //float thick = Math.Max(3f, OpenMarkerSize / 3f);
                //float thick = Math.Max(3f, OpenMarkerSize * 2f / 3f);
                float thick = Math.Max(3f, OpenMarkerSize);
                if (y + thick >= panelTop && y - thick <= panelBottom)
                    RenderTarget.FillRectangle(new RectangleF(markRight - len, y - thick * 0.5f, len, thick), openBrushDx);
            }

            float yHi = cs.GetYByValue(((pr.RowLo + pr.NRows) * g - 0.5) * TickSize);
            float yLo = cs.GetYByValue((pr.RowLo * g - 0.5) * TickSize);

            // ---- Frame around merged profiles ----
            if (merged && ShowMergedFrame && MergedFrameStroke != null && MergedFrameStroke.BrushDX != null)
            {
                var rect = new RectangleF(left, Math.Min(yHi, yLo), sessW, Math.Abs(yLo - yHi));
                RenderTarget.DrawRectangle(rect, MergedFrameStroke.BrushDX, MergedFrameStroke.Width, MergedFrameStroke.StrokeStyle);
            }

            // bounds = the drawn profile (longest row), at least a few pixels wide so it is clickable
            boxL = left;
            boxR = left + Math.Max(6f, pr.MaxCount * cellW);
            boxT = Math.Min(yHi, yLo);
            boxB = Math.Max(yHi, yLo);
            return true;
        }

        private void DrawRowLine(ChartScale cs, Stroke stroke, TpoProfile pr, int row, int g,
            float x0, float x1, float panelTop, float panelBottom)
        {
            if (stroke == null || stroke.BrushDX == null || x1 <= x0)
                return;

            float y = cs.GetYByValue(RowPrice(pr, row, g));
            if (y < panelTop || y > panelBottom)
                return;

            RenderTarget.DrawLine(new Vector2(x0, y), new Vector2(x1, y), stroke.BrushDX, stroke.Width, stroke.StrokeStyle);
        }

        // 52 cached letter layouts, rebuilt only when the font size changes
        private void EnsureLetterLayouts(int font)
        {
            if (font == letterFont && letterLayouts != null)
                return;

            DisposeLetters();

            letterFormat = new TextFormat(Core.Globals.DirectWriteFactory, "Consolas", font)
            {
                TextAlignment = SharpDX.DirectWrite.TextAlignment.Center,
                ParagraphAlignment = ParagraphAlignment.Center,
                WordWrapping = WordWrapping.NoWrap
            };

            letterW = font * 1.0f;
            letterH = font * 1.3f;
            letterLayouts = new TextLayout[LetterSet.Length];
            for (int i = 0; i < LetterSet.Length; i++)
                letterLayouts[i] = new TextLayout(Core.Globals.DirectWriteFactory, LetterSet[i].ToString(), letterFormat, letterW, letterH);

            letterFont = font;
        }

        private void EnsureDxResources()
        {
            bool rebuild = profileBrushDx == null
                || !ReferenceEquals(srcProfile, ProfileBrush)
                || !ReferenceEquals(srcVa, ValueAreaBrush)
                || !ReferenceEquals(srcPoc, PocBrush)
                || !ReferenceEquals(srcOpen, OpenBrush)
                || !ReferenceEquals(srcEthProfile, EthProfileBrush)
                || !ReferenceEquals(srcEthVa, EthValueAreaBrush)
                || !ReferenceEquals(srcEthPoc, EthPocBrush)
                || !ReferenceEquals(srcCompProfile, CompositeProfileBrush)
                || !ReferenceEquals(srcCompVa, CompositeValueAreaBrush)
                || !ReferenceEquals(srcCompPoc, CompositePocBrush)
                || !ReferenceEquals(srcDeltaPos, DeltaPositiveBrush)
                || !ReferenceEquals(srcDeltaNeg, DeltaNegativeBrush)
                || Math.Abs(srcOpacity - Opacity) > 0.0001f;

            if (!rebuild)
                return;

            DisposeBrushes();

            profileBrushDx = new SolidColorBrush(RenderTarget, ToDx(ProfileBrush, Opacity));
            vaBrushDx = new SolidColorBrush(RenderTarget, ToDx(ValueAreaBrush, Opacity));
            pocBrushDx = new SolidColorBrush(RenderTarget, ToDx(PocBrush, Opacity));
            openBrushDx = new SolidColorBrush(RenderTarget, ToDx(OpenBrush, 1f));
            ethProfileBrushDx = new SolidColorBrush(RenderTarget, ToDx(EthProfileBrush, Opacity));
            ethVaBrushDx = new SolidColorBrush(RenderTarget, ToDx(EthValueAreaBrush, Opacity));
            ethPocBrushDx = new SolidColorBrush(RenderTarget, ToDx(EthPocBrush, Opacity));
            compProfileBrushDx = new SolidColorBrush(RenderTarget, ToDx(CompositeProfileBrush, Opacity));
            compVaBrushDx = new SolidColorBrush(RenderTarget, ToDx(CompositeValueAreaBrush, Opacity));
            compPocBrushDx = new SolidColorBrush(RenderTarget, ToDx(CompositePocBrush, Opacity));
            deltaPosColor = ToDx(DeltaPositiveBrush, 1f);
            deltaNegColor = ToDx(DeltaNegativeBrush, 1f);
            deltaPosDx = new SolidColorBrush(RenderTarget, deltaPosColor);
            deltaNegDx = new SolidColorBrush(RenderTarget, deltaNegColor);
            deltaNeutralDx = new SolidColorBrush(RenderTarget, new Color4(0.5f, 0.5f, 0.5f, 0.25f));
            deltaTextDx = new SolidColorBrush(RenderTarget, new Color4(1f, 1f, 1f, 1f));
            letterDarkDx = new SolidColorBrush(RenderTarget, new Color4(0.07f, 0.07f, 0.07f, 1f));
            letterLightDx = new SolidColorBrush(RenderTarget, new Color4(1f, 1f, 1f, 1f));

            blockTextDark[0] = IsLight(ProfileBrush);
            blockTextDark[1] = IsLight(ValueAreaBrush);
            blockTextDark[2] = IsLight(PocBrush);
            blockTextDark[3] = IsLight(EthProfileBrush);
            blockTextDark[4] = IsLight(EthValueAreaBrush);
            blockTextDark[5] = IsLight(EthPocBrush);

            srcProfile = ProfileBrush;
            srcVa = ValueAreaBrush;
            srcPoc = PocBrush;
            srcOpen = OpenBrush;
            srcEthProfile = EthProfileBrush;
            srcEthVa = EthValueAreaBrush;
            srcEthPoc = EthPocBrush;
            srcCompProfile = CompositeProfileBrush;
            srcCompVa = CompositeValueAreaBrush;
            srcCompPoc = CompositePocBrush;
            srcDeltaPos = DeltaPositiveBrush;
            srcDeltaNeg = DeltaNegativeBrush;
            srcOpacity = Opacity;
        }

        private void DisposeBrushes()
        {
            try
            {
                profileBrushDx?.Dispose();
                vaBrushDx?.Dispose();
                pocBrushDx?.Dispose();
                openBrushDx?.Dispose();
                ethProfileBrushDx?.Dispose();
                ethVaBrushDx?.Dispose();
                ethPocBrushDx?.Dispose();
                letterDarkDx?.Dispose();
                letterLightDx?.Dispose();
                compProfileBrushDx?.Dispose();
                compVaBrushDx?.Dispose();
                compPocBrushDx?.Dispose();
                deltaPosDx?.Dispose();
                deltaNegDx?.Dispose();
                deltaNeutralDx?.Dispose();
                deltaTextDx?.Dispose();
            }
            catch { }
            profileBrushDx = vaBrushDx = pocBrushDx = openBrushDx = null;
            ethProfileBrushDx = ethVaBrushDx = ethPocBrushDx = null;
            letterDarkDx = letterLightDx = null;
            compProfileBrushDx = compVaBrushDx = compPocBrushDx = null;
            deltaPosDx = deltaNegDx = deltaNeutralDx = deltaTextDx = null;
        }

        private void DisposeLetters()
        {
            try
            {
                if (letterLayouts != null)
                    foreach (TextLayout l in letterLayouts)
                        l?.Dispose();
                letterFormat?.Dispose();
            }
            catch { }
            letterLayouts = null;
            letterFormat = null;
            letterFont = -1;
        }

        private void DisposeDx()
        {
            DisposeBrushes();
            DisposeLetters();
            try { deltaTextFormat?.Dispose(); } catch { }
            try { deltaHeaderFormat?.Dispose(); } catch { }
            try { deltaTotalFormat?.Dispose(); } catch { }
            deltaTextFormat = deltaHeaderFormat = deltaTotalFormat = null;
            deltaFont = deltaHeaderFont = deltaTotalFont = -1;
        }

        public override void OnRenderTargetChanged()
        {
            DisposeDx();

            if (RenderTarget != null)
            {
                try
                {
                    if (PocStroke != null) PocStroke.RenderTarget = RenderTarget;
                    if (VahStroke != null) VahStroke.RenderTarget = RenderTarget;
                    if (ValStroke != null) ValStroke.RenderTarget = RenderTarget;
                    if (IbStroke != null) IbStroke.RenderTarget = RenderTarget;
                    if (MergedFrameStroke != null) MergedFrameStroke.RenderTarget = RenderTarget;
                    if (SelectionStroke != null) SelectionStroke.RenderTarget = RenderTarget;
                    if (NakedPocStroke != null) NakedPocStroke.RenderTarget = RenderTarget;
                    if (NakedVaStroke != null) NakedVaStroke.RenderTarget = RenderTarget;
                    if (DeltaPocStroke != null) DeltaPocStroke.RenderTarget = RenderTarget;
                    if (DeltaVaStroke != null) DeltaVaStroke.RenderTarget = RenderTarget;
                }
                catch { }
            }

            base.OnRenderTargetChanged();
        }

        private static WpfBrush MakeBrush(string hex)
        {
            var b = new WpfSolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        // true when the color is light enough to need dark text on it
        private static bool IsLight(WpfBrush b)
        {
            var c = (b as WpfSolidColorBrush)?.Color ?? WpfColors.White;
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0 > 0.55;
        }

        private static Color4 ToDx(WpfBrush b, float alphaMult)
        {
            var c = (b as WpfSolidColorBrush)?.Color ?? WpfColors.White;
            return new Color4(c.R / 255f, c.G / 255f, c.B / 255f, (c.A / 255f) * alphaMult);
        }

        #region Properties

        // ===== Profile =====
        [Range(1, 1440)]
        [Display(Name = "TPO Period (minutes)", Order = 0, GroupName = "1. Profile",
            Description = "Length of one TPO letter. Classic Market Profile = 30. Must be a multiple of the chart timeframe (rounded up otherwise).")]
        public int TpoPeriodMinutes { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Ticks Per Row", Order = 1, GroupName = "1. Profile",
            Description = "Row height in ticks. ES: 4 = 1 point. NQ: try 20-40. Higher = fewer rows = faster.")]
        public int TicksPerRow { get; set; }

        [Range(10, 100)]
        [Display(Name = "Value Area %", Order = 2, GroupName = "1. Profile")]
        public int ValueAreaPercent { get; set; }

        [Range(0, 20)]
        [Display(Name = "Initial Balance (periods)", Order = 3, GroupName = "1. Profile",
            Description = "Number of TPO periods in the initial balance (2 = first hour with 30 min periods). Not shown on merged profiles.")]
        public int IbPeriods { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Sessions To Display", Order = 4, GroupName = "1. Profile")]
        public int SessionsToDisplay { get; set; }

        // ===== Display =====
        [Display(Name = "Display Mode", Order = 0, GroupName = "2. Display",
            Description = "Letters (auto switches to blocks when zoomed out), Blocks, or Histogram (fastest).")]
        public TpoDisplayMode DisplayMode { get; set; }

        [Range(1, 100)]
        [Display(Name = "Profile Width (% of session)", Order = 1, GroupName = "2. Display",
            Description = "Width of the longest row as a % of the session width. 100 = the profile fills the whole session.")]
        public int ProfileWidthPercent { get; set; }

        [Range(5, 30)]
        [Display(Name = "Letter Font Min", Order = 3, GroupName = "2. Display",
            Description = "Below this size letters are replaced by blocks.")]
        public int LetterFontMin { get; set; }

        [Range(5, 40)]
        [Display(Name = "Letter Font Max", Order = 4, GroupName = "2. Display")]
        public int LetterFontMax { get; set; }

        // ===== Colors =====
        [XmlIgnore]
        [Display(Name = "Profile Color", Order = 0, GroupName = "3. Colors")]
        public WpfBrush ProfileBrush { get; set; }

        [Browsable(false)]
        public string ProfileBrushSerialize
        {
            get { return Serialize.BrushToString(ProfileBrush); }
            set { ProfileBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Value Area Color", Order = 1, GroupName = "3. Colors")]
        public WpfBrush ValueAreaBrush { get; set; }

        [Browsable(false)]
        public string ValueAreaBrushSerialize
        {
            get { return Serialize.BrushToString(ValueAreaBrush); }
            set { ValueAreaBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "POC Color", Order = 2, GroupName = "3. Colors")]
        public WpfBrush PocBrush { get; set; }

        [Browsable(false)]
        public string PocBrushSerialize
        {
            get { return Serialize.BrushToString(PocBrush); }
            set { PocBrush = Serialize.StringToBrush(value); }
        }

        [Range(0.05, 1.0)]
        [Display(Name = "Opacity", Order = 3, GroupName = "3. Colors")]
        public float Opacity { get; set; }

        [XmlIgnore]
        [Display(Name = "ETH Profile Color", Order = 4, GroupName = "3. Colors", Description = "Used only on sessions split RTH / ETH.")]
        public WpfBrush EthProfileBrush { get; set; }

        [Browsable(false)]
        public string EthProfileBrushSerialize
        {
            get { return Serialize.BrushToString(EthProfileBrush); }
            set { EthProfileBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "ETH Value Area Color", Order = 5, GroupName = "3. Colors")]
        public WpfBrush EthValueAreaBrush { get; set; }

        [Browsable(false)]
        public string EthValueAreaBrushSerialize
        {
            get { return Serialize.BrushToString(EthValueAreaBrush); }
            set { EthValueAreaBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "ETH POC Color", Order = 6, GroupName = "3. Colors")]
        public WpfBrush EthPocBrush { get; set; }

        [Browsable(false)]
        public string EthPocBrushSerialize
        {
            get { return Serialize.BrushToString(EthPocBrush); }
            set { EthPocBrush = Serialize.StringToBrush(value); }
        }

        // ===== Lines =====
        [Display(Name = "Show POC Line", Order = 0, GroupName = "4. Lines")]
        public bool ShowPocLine { get; set; }

        [Display(Name = "POC Line", Order = 1, GroupName = "4. Lines")]
        public Stroke PocStroke { get; set; }

        [Display(Name = "Show VAH Line", Order = 2, GroupName = "4. Lines")]
        public bool ShowVahLine { get; set; }

        [Display(Name = "VAH Line", Order = 3, GroupName = "4. Lines")]
        public Stroke VahStroke { get; set; }

        [Display(Name = "Show VAL Line", Order = 4, GroupName = "4. Lines")]
        public bool ShowValLine { get; set; }

        [Display(Name = "VAL Line", Order = 5, GroupName = "4. Lines")]
        public Stroke ValStroke { get; set; }

        [Display(Name = "Show Initial Balance", Order = 6, GroupName = "4. Lines")]
        public bool ShowInitialBalance { get; set; }

        [Display(Name = "Initial Balance Line", Order = 7, GroupName = "4. Lines")]
        public Stroke IbStroke { get; set; }

        [Range(0, 100)]
        [Display(Name = "Initial Balance Offset (px)", Order = 8, GroupName = "4. Lines",
            Description = "Gap between the profile and the initial balance line.")]
        public int IbOffsetPx { get; set; }

        [Display(Name = "Show Session Open", Order = 9, GroupName = "4. Lines")]
        public bool ShowOpen { get; set; }

        [XmlIgnore]
        [Display(Name = "Session Open Color", Order = 10, GroupName = "4. Lines")]
        public WpfBrush OpenBrush { get; set; }

        [Range(3, 100)]
        [Display(Name = "Session Open Size (px)", Order = 11, GroupName = "4. Lines",
            Description = "Length of the open marker. (minimum 3 px).")]
        public int OpenMarkerSize { get; set; }

        [Browsable(false)]
        public string OpenBrushSerialize
        {
            get { return Serialize.BrushToString(OpenBrush); }
            set { OpenBrush = Serialize.StringToBrush(value); }
        }

        // ===== Naked levels =====
        [Display(Name = "Show Naked POC", Order = 0, GroupName = "4b. Naked Levels",
            Description = "POC of previous profiles not touched yet by price, extended to the right edge. Disappears when touched.")]
        public bool ShowNakedPoc { get; set; }

        [Display(Name = "Naked POC Line", Order = 1, GroupName = "4b. Naked Levels")]
        public Stroke NakedPocStroke { get; set; }

        [Display(Name = "Show Naked Value Area", Order = 2, GroupName = "4b. Naked Levels",
            Description = "VAH / VAL of previous profiles not touched yet by price, extended to the right edge. Each disappears when touched.")]
        public bool ShowNakedVa { get; set; }

        [Display(Name = "Naked VA Line", Order = 3, GroupName = "4b. Naked Levels")]
        public Stroke NakedVaStroke { get; set; }

        // ===== Merge =====
        [Display(Name = "Show Merged Frame", Order = 0, GroupName = "5. Merge",
            Description = "Draws a frame around merged profiles so you can tell them apart from single sessions.")]
        public bool ShowMergedFrame { get; set; }

        [Display(Name = "Merged Frame", Order = 1, GroupName = "5. Merge")]
        public Stroke MergedFrameStroke { get; set; }

        [Display(Name = "Selection Box", Order = 2, GroupName = "5. Merge",
            Description = "Box drawn around the selected profile (left or right click on a profile).")]
        public Stroke SelectionStroke { get; set; }

        // ===== RTH / ETH split =====
        [Display(Name = "Split All Sessions By Default", Order = -1, GroupName = "6. RTH / ETH Split",
            Description = "Off: every session is one full profile, right click > Split RTH / ETH on the ones you want. On: every session starts split RTH / ETH, right click > Join RTH / ETH to make it one full profile.")]
        public bool SplitAllByDefault { get; set; }

        [Range(0, 2359)]
        [Display(Name = "RTH Start (HHmm)", Order = 0, GroupName = "6. RTH / ETH Split",
            Description = "RTH open in the RTH time zone, e.g. 930 = 09:30 New York (CME equity index futures).")]
        public int RthStartTime { get; set; }

        [Range(0, 2359)]
        [Display(Name = "RTH End (HHmm)", Order = 1, GroupName = "6. RTH / ETH Split",
            Description = "RTH close in the RTH time zone, e.g. 1600 = 16:00 New York. Bars after the close until the end of the session stay in the RTH profile.")]
        public int RthEndTime { get; set; }

        [Display(Name = "RTH Time Zone", Order = 2, GroupName = "6. RTH / ETH Split",
            Description = "Windows time zone id, e.g. 'Eastern Standard Time' (New York), 'Central Standard Time' (Chicago), 'W. Europe Standard Time' (Frankfurt). Daylight saving is handled automatically.")]
        public string RthTimeZone { get; set; }

        // Saved with the workspace: Begin (ticks) of every session split RTH / ETH
        [Browsable(false)]
        public string SplitData
        {
            get { lock (sync) { return DatesToString(splitSessions); } }
            set { lock (sync) { StringToDates(value, splitSessions); } }
        }

        private static string DatesToString(HashSet<DateTime> set)
        {
            var sb = new StringBuilder();
            foreach (DateTime d in set)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(d.Ticks.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static void StringToDates(string value, HashSet<DateTime> set)
        {
            set.Clear();
            if (string.IsNullOrEmpty(value)) return;
            foreach (string part in value.Split(','))
            {
                long ticks;
                if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                    set.Add(new DateTime(ticks));
            }
        }

        // ===== Composite TPO =====
        [Display(Name = "Show Composite TPO", Order = 0, GroupName = "7. Composite TPO",
            Description = "Composite TPO of all sessions loaded on the chart, in the right margin. Same Ticks Per Row as the session profiles. Increase the chart's Right Side Margin to make room.")]
        public bool ShowComposite { get; set; }

        [Range(10, 2000)]
        [Display(Name = "Composite Width (px)", Order = 1, GroupName = "7. Composite TPO",
            Description = "Width of the longest row of the composite.")]
        public int CompositeWidthPx { get; set; }

        [Range(0, 2000)]
        [Display(Name = "Composite Offset (px)", Order = 2, GroupName = "7. Composite TPO",
            Description = "Moves the composite to the left, away from the price axis. 0 = touching the right edge.")]
        public int CompositeOffsetPx { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Composite Ticks Per Row", Order = 3, GroupName = "7. Composite TPO",
            Description = "Row height of the composite in ticks. 0 = same as the session profiles (Ticks Per Row).")]
        public int CompositeTicksPerRow { get; set; }

        [XmlIgnore]
        [Display(Name = "Composite Color", Order = 4, GroupName = "7. Composite TPO", Description = "Rows outside the value area.")]
        public WpfBrush CompositeProfileBrush { get; set; }

        [Browsable(false)]
        public string CompositeProfileBrushSerialize
        {
            get { return Serialize.BrushToString(CompositeProfileBrush); }
            set { CompositeProfileBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Composite Value Area Color", Order = 5, GroupName = "7. Composite TPO")]
        public WpfBrush CompositeValueAreaBrush { get; set; }

        [Browsable(false)]
        public string CompositeValueAreaBrushSerialize
        {
            get { return Serialize.BrushToString(CompositeValueAreaBrush); }
            set { CompositeValueAreaBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Composite POC Color", Order = 6, GroupName = "7. Composite TPO")]
        public WpfBrush CompositePocBrush { get; set; }

        [Browsable(false)]
        public string CompositePocBrushSerialize
        {
            get { return Serialize.BrushToString(CompositePocBrush); }
            set { CompositePocBrush = Serialize.StringToBrush(value); }
        }

        // ===== Live delta columns =====
        [Display(Name = "Show Live Delta Columns", Order = 0, GroupName = "8. Live Delta Columns",
            Description = "Current session only: one column per TPO period, right of the last candle; each block shows the delta traded at that row in that period. Loads the ticks of the current session only (in the background) when the chart goes live.")]
        public bool ShowDeltaColumns { get; set; }

        [Display(Name = "Full Session", Order = 1, GroupName = "8. Live Delta Columns",
            Description = "On: columns for the whole session. Off: only the current part (ETH before the RTH open, RTH after it, using the RTH Start of group 6).")]
        public bool DeltaFullSession { get; set; }

        [Range(10, 500)]
        [Display(Name = "Column Width (% of period)", Order = 2, GroupName = "8. Live Delta Columns",
            Description = "Columns scale with the chart zoom: one column per TPO period (1 bar for 30 min TPO on a 30 min chart).")]
        public int DeltaColumnWidthPercent { get; set; }

        [Display(Name = "Show Period Total Delta", Order = 11, GroupName = "8. Live Delta Columns",
            Description = "Total delta of each period, written below its column (green positive, red negative).")]
        public bool ShowDeltaTotal { get; set; }

        [Display(Name = "Show Period Total Volume", Order = 12, GroupName = "8. Live Delta Columns",
            Description = "Total volume of each period, written below the total delta.")]
        public bool ShowDeltaTotalVolume { get; set; }

        [Display(Name = "Column Mode", Order = 9, GroupName = "8. Live Delta Columns",
            Description = "Blocks: equal-width blocks colored by delta. VolumeProfile: bar length = volume, color = delta, with value area lines. DeltaProfile: bar length = |delta|, color = delta.")]
        public TpoDeltaMode DeltaMode { get; set; }

        [Display(Name = "Show Period VA Lines", Order = 13, GroupName = "8. Live Delta Columns",
            Description = "VolumeProfile mode: VAH / VAL of each period (on volume, Value Area % of group 1).")]
        public bool ShowDeltaVaLines { get; set; }

        [Display(Name = "Period VA Lines", Order = 14, GroupName = "8. Live Delta Columns")]
        public Stroke DeltaVaStroke { get; set; }

        [Range(10, 1000)]
        [Display(Name = "Profile Mode Min Width (% of period)", Order = 10, GroupName = "8. Live Delta Columns",
            Description = "VolumeProfile / DeltaProfile modes: minimum width of each period's profile (its POC row). Column Width is used when it is larger.")]
        public int DeltaProfileWidthPercent { get; set; }

        [Range(0, 50)]
        [Display(Name = "Column Gap (px)", Order = 3, GroupName = "8. Live Delta Columns",
            Description = "Fixed space between columns, in pixels. It does not change the column width.")]
        public int DeltaColumnGapPx { get; set; }

        [Range(0, 2000)]
        [Display(Name = "Offset From Last Candle (px)", Order = 4, GroupName = "8. Live Delta Columns")]
        public int DeltaOffsetPx { get; set; }

        [Display(Name = "Show Period POC", Order = 7, GroupName = "8. Live Delta Columns",
            Description = "Border around the block with the most volume of each period.")]
        public bool ShowDeltaPoc { get; set; }

        [Display(Name = "Period POC Border", Order = 8, GroupName = "8. Live Delta Columns")]
        public Stroke DeltaPocStroke { get; set; }

        [XmlIgnore]
        [Display(Name = "Positive Delta Color", Order = 5, GroupName = "8. Live Delta Columns")]
        public WpfBrush DeltaPositiveBrush { get; set; }

        [Browsable(false)]
        public string DeltaPositiveBrushSerialize
        {
            get { return Serialize.BrushToString(DeltaPositiveBrush); }
            set { DeltaPositiveBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Negative Delta Color", Order = 6, GroupName = "8. Live Delta Columns")]
        public WpfBrush DeltaNegativeBrush { get; set; }

        [Browsable(false)]
        public string DeltaNegativeBrushSerialize
        {
            get { return Serialize.BrushToString(DeltaNegativeBrush); }
            set { DeltaNegativeBrush = Serialize.StringToBrush(value); }
        }

        // Saved with the workspace: Begin (ticks) of every session joined back (Split All By Default on)
        [Browsable(false)]
        public string JoinData
        {
            get { lock (sync) { return DatesToString(joinedSessions); } }
            set { lock (sync) { StringToDates(value, joinedSessions); } }
        }

        // Saved with the workspace: Begin (ticks) of every session merged with the next one
        [Browsable(false)]
        public string MergeData
        {
            get
            {
                lock (sync)
                {
                    var sb = new StringBuilder();
                    foreach (DateTime d in mergeNext)
                    {
                        if (sb.Length > 0) sb.Append(',');
                        sb.Append(d.Ticks.ToString(CultureInfo.InvariantCulture));
                    }
                    return sb.ToString();
                }
            }
            set
            {
                lock (sync)
                {
                    mergeNext.Clear();
                    if (string.IsNullOrEmpty(value)) return;
                    foreach (string part in value.Split(','))
                    {
                        long ticks;
                        if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                            mergeNext.Add(new DateTime(ticks));
                    }
                }
            }
        }

        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.SessionTPO[] cacheSessionTPO;
		public giuli13.SessionTPO SessionTPO()
		{
			return SessionTPO(Input);
		}

		public giuli13.SessionTPO SessionTPO(ISeries<double> input)
		{
			if (cacheSessionTPO != null)
				for (int idx = 0; idx < cacheSessionTPO.Length; idx++)
					if (cacheSessionTPO[idx] != null &&  cacheSessionTPO[idx].EqualsInput(input))
						return cacheSessionTPO[idx];
			return CacheIndicator<giuli13.SessionTPO>(new giuli13.SessionTPO(), input, ref cacheSessionTPO);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.SessionTPO SessionTPO()
		{
			return indicator.SessionTPO(Input);
		}

		public Indicators.giuli13.SessionTPO SessionTPO(ISeries<double> input )
		{
			return indicator.SessionTPO(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.SessionTPO SessionTPO()
		{
			return indicator.SessionTPO(Input);
		}

		public Indicators.giuli13.SessionTPO SessionTPO(ISeries<double> input )
		{
			return indicator.SessionTPO(input);
		}
	}
}

#endregion
