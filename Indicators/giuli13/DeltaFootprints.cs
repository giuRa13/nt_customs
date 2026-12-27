#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Windows.Media;
using System.Xml.Serialization;

using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
using NinjaTrader.NinjaScript.Indicators.giuli13;

using SW = System.Windows;
using SWC = System.Windows.Controls;
#endregion

// Delta Footprint - step 1 + 2
// Overlay on the price panel. Every chart bar slot is drawn as:
//   [ candle ][ delta profile, rows grow from left to right ]
// Data: 1-tick series (no Tick Replay, no Order Flow+), works on any bar type.
// Each row = one price level. Row length = |delta| at that price (ask - bid), compared with the
// biggest |delta| of the same bar. Row color: green = positive delta, violet = negative delta;
// the bigger the delta, the more intense the color; small deltas stay close to the neutral gray.
// The chart's own candles are hidden (option) because the indicator draws its own candle on the left.
// Widen the bars with the chart's Bar Spacing to give the profile room.

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public enum DeltaFootprintMapSource
    {
        BarDelta = 0,           // raw delta of each bar
        EmaDelta = 1,           // EMA of the bar delta over "Period" bars
        CumulativeChange = 2    // sum of the last "Period" bar deltas
    }

    public enum DeltaFootprintValueType
    {
        Delta = 0,      // ask - bid
        Volume = 1,     // ask + bid
        BidAsk = 2      // "bid x ask"
    }

    public class DeltaFootprint : Indicator
    {
        private class Level
        {
            public double Ask;      // contracts executed at the ask (aggressive buys)
            public double Bid;      // contracts executed at the bid (aggressive sells)
        }

        private class Ladder
        {
            public readonly Dictionary<int, Level> Levels = new Dictionary<int, Level>();
            public int MinTick = int.MaxValue;
            public int MaxTick = int.MinValue;
            public double MaxAbsDelta;
            public double TotalAsk, TotalBid;   // whole bar

            // 1-tick volume: value area and POC are always calculated from it (finest resolution),
            // whatever the row grouping of the delta profile and of the volume profile
            public readonly Dictionary<int, double> TickVol = new Dictionary<int, double>();
            public int TMin = int.MaxValue;     // tick range of TickVol
            public int TMax = int.MinValue;

            // ask / bid per imbalance row ("Imbalance Ticks Per Row", 1 = single ticks)
            public readonly Dictionary<int, Level> TickAB = new Dictionary<int, Level>();
            public int IMin = int.MaxValue;
            public int IMax = int.MinValue;

            // volume profile (own row grouping: "VP Ticks Per Row")
            public readonly Dictionary<int, double> VolLevels = new Dictionary<int, double>();
            public int VMin = int.MaxValue;
            public int VMax = int.MinValue;
            public double VMaxVol;
        }

        // ---- data (instrument thread writes, UI thread reads -> lock) ----
        private readonly object sync = new object();
        private List<Ladder> ladders;       // index = chart bar index

        private double lastPrice;
        private int lastSide = 1;
        private DateTime calcStart = DateTime.MinValue;

        // ---- native candles hiding ----
        private bool nativeHidden;
        private Brush origUp, origDown;
        private Stroke origStroke, origStroke2;

        // ---- SharpDX (UI thread) ----
        private SharpDX.Direct2D1.SolidColorBrush dxRow;
        private SharpDX.Direct2D1.Brush dxCandleUp, dxCandleDown, dxVaFill;
        private SharpDX.Color4 cPos, cNeg, cNeutral, cZoneBuy, cZoneSell;
        private SharpDX.Color4 cMapBullWeak, cMapBullStrong, cMapBearWeak, cMapBearStrong;
        private SharpDX.Direct2D1.SolidColorBrush dxCandleMap;
        private SharpDX.Direct2D1.SolidColorBrush dxZoneText;
        private SharpDX.DirectWrite.TextFormat dxZoneFormat, dxZoneFormatRight;
        private float zoneLabelH;
        private SharpDX.Direct2D1.Brush dxText, dxTextBuy, dxTextSell, dxLevelBorder;
        private SharpDX.Direct2D1.Brush dxVpInside, dxVpOutside, dxVpPoc;
        private SharpDX.Direct2D1.Brush dxTotalBuy, dxTotalSell;
        private SharpDX.DirectWrite.TextFormat dxTotalDeltaFormat, dxTotalVolFormat;
        private float totalDeltaH, totalVolH;
        private bool totalsWereShown;
        private SharpDX.DirectWrite.TextFormat dxTextFormat;
        private float charW, textH;
        private bool textWasShown;      // last render decision, for the text on / off hysteresis

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "DeltaFootprint";
                Description = "Delta footprint: candle on the left of every bar, delta profile on the right growing left to right." +
                    "\r\n- Row length: |delta| at the price, compared with the biggest |delta| of the bar." +
                    "\r\n- Row color: green = positive delta, violet = negative delta. Bigger delta = more intense color, small delta = close to neutral gray." +
                    "\r\n- Widen the chart Bar Spacing to give the profile room.";
                Calculate = Calculate.OnEachTick;
                IsOverlay = true;
                IsAutoScale = false;    // the indicator never changes the price scale (no plots: would pull it to 0)
                DisplayInDataBox = false;
                PaintPriceMarkers = false;
                IsSuspendedWhileInactive = false;
                BarsRequiredToPlot = 0;
                ScaleJustification = ScaleJustification.Right;

                // Parameters
                DaysToCalculate = 1;
                ShowQuickBar = true;

                // Delta map candles
                UseDeltaMapCandles = false;
                MapSource = DeltaFootprintMapSource.EmaDelta;
                MapPeriod = 5;
                MapLookback = 30;
                MapFullAtMultiple = 2.0;
                MapBullWeak = MakeBrush("#FF214364");
                MapBullStrong = MakeBrush("#FF54AAFF");
                MapBearWeak = MakeBrush("#FF62231A");
                MapBearStrong = MakeBrush("#FFFF5941");
                TicksPerRow = 1;

                // Profile
                PositiveColor = MakeBrush("#FF3598F9");
                NegativeColor = MakeBrush("#FFD23B3B");
                NeutralColor = MakeBrush("#FF6E6E6E");
                FullColorAt = 40;
                NeutralBelow = 15;
                ProfileOpacity = 85;
                ColorByVisibleArea = false;
                UseNeutralColor = true;
                MinOpacity = 15;
                ShowLevelBorders = true;
                LevelBorderColor = Brushes.Black;

                // Candle
                HideChartCandles = true;
                CandleWidth = 6;
                CandleUpColor = MakeBrush("#FF3598F9");
                CandleDownColor = MakeBrush("#FFD23B3B");
                SlotGap = 6;

                // Value area
                ValueAreaPercent = 70;
                ShowValueArea = false;
                ExtendVaOverVp = true;
                ValueAreaHighStroke = new Stroke(Brushes.Gold, DashStyleHelper.Dash, 1f);
                ValueAreaLowStroke = new Stroke(Brushes.Gold, DashStyleHelper.Dash, 1f);
                HighlightValueArea = false;
                ValueAreaColor = MakeBrush("#FF4A5568");
                ValueAreaOpacity = 25;

                // Volume profile
                ShowVolumeProfile = false;
                VolumeProfileTicksPerRow = 1;
                VolumeProfileWidth = 75;
                VolumeProfileVaColor = MakeBrush("#FF5B6473");
                VolumeProfileOutsideColor = MakeBrush("#FF2E3139");
                VolumeProfilePocColor = MakeBrush("#FFFFFFFF");

                // Stacked imbalance
                ShowStackedImbalance = true;
                ImbalanceRatio = 3;
                StackRows = 3;
                MaxGapRows = 1;
                StackOpacity = 25;
                ExtendUntilTouch = true;
                MinImbalanceVolume = 0;
                ImbalanceTicksPerRow = 1;
                BuyZoneColor = MakeBrush("#FF3598F9");
                SellZoneColor = MakeBrush("#FFD23B3B");
                ShowZoneLabels = true;
                ZoneLabelSize = 9;

                // POC
                ShowPoc = false;
                PocStroke = new Stroke(Brushes.White, DashStyleHelper.Solid, 1f);

                // Values
                ShowValues = true;
                RowValueType = DeltaFootprintValueType.Delta;
                TextColor = Brushes.White;
                BuyTextColor = MakeBrush("#FFA8CAEC");
                ShowTotalDelta = true;
                ShowTotalVolume = true;
                TotalDeltaTextSize = 9;
                TotalVolumeTextSize = 9;
                TotalsPadding = 6;
                SellTextColor = MakeBrush("#FFFF3755");
                TextSize = 6;
                TextBold = false;
            }
            else if (State == State.Configure)
            {
                AddDataSeries(BarsPeriodType.Tick, 1);
            }
            else if (State == State.DataLoaded)
            {
                ladders = new List<Ladder>();
                lastPrice = 0;
                lastSide = 1;

                calcStart = DateTime.MinValue;
                if (DaysToCalculate > 0 && BarsArray[0].Count > 0)
                {
                    int sessions = 0;
                    for (int i = BarsArray[0].Count - 1; i >= 0; i--)
                    {
                        if (BarsArray[0].IsFirstBarOfSessionByIndex(i) && ++sessions >= DaysToCalculate)
                        {
                            if (i > 0) calcStart = BarsArray[0].GetTime(i - 1);
                            break;
                        }
                    }
                }
            }
            else if (State == State.Transition)
            {
                // one-line check in the NinjaScript Output window: settings in use + what was found in history
                if (ShowStackedImbalance)
                {
                    int buyImb = 0, sellImb = 0, buyStacks = 0, sellStacks = 0;
                    var tmp = new List<ImbStack>();
                    lock (sync)
                        foreach (var lad in ladders)
                        {
                            if (lad == null || lad.TickAB.Count == 0) continue;
                            for (int t = lad.IMin; t <= lad.IMax; t++)
                            {
                                if (IsImbalance(lad, t, true)) buyImb++;
                                if (IsImbalance(lad, t, false)) sellImb++;
                            }
                            tmp.Clear();
                            FindStacks(lad, true, tmp);
                            buyStacks += tmp.Count;
                            tmp.Clear();
                            FindStacks(lad, false, tmp);
                            sellStacks += tmp.Count;
                        }
                    Print(string.Format("DeltaFootprint {0}: ratio {1}, stack rows {2}, max gap {3}, zone opacity {4}% -> imbalances buy {5} / sell {6}, stacks buy {7} / sell {8}",
                        Instrument.FullName, ImbalanceRatio, StackRows, MaxGapRows, StackOpacity, buyImb, sellImb, buyStacks, sellStacks));
                }
                else
                    Print("DeltaFootprint " + Instrument.FullName + ": Show Stacked Imbalance is OFF");
            }
            else if (State == State.Historical)
            {
                if (HideChartCandles && ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(HideNativeCandles);
                if (ShowQuickBar && ChartControl != null && quickGroup == null)
                    ChartControl.Dispatcher.InvokeAsync(AddQuickBar);
            }
            else if (State == State.Terminated)
            {
                RemoveQuickBar();
                if (nativeHidden && ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(RestoreNativeCandles);
                DisposeDx();
            }
        }

        // =====================================================================
        //  NATIVE CANDLES (hidden while the indicator is on the chart, restored when removed)
        // =====================================================================
        private void HideNativeCandles()
        {
            try
            {
                if (ChartBars == null || ChartBars.Properties == null || ChartBars.Properties.ChartStyle == null)
                    return;
                var cs = ChartBars.Properties.ChartStyle;
                origUp = cs.UpBrush;
                origDown = cs.DownBrush;
                origStroke = cs.Stroke;
                origStroke2 = cs.Stroke2;
                cs.UpBrush = Brushes.Transparent;
                cs.DownBrush = Brushes.Transparent;
                cs.Stroke = new Stroke(Brushes.Transparent, 1f);
                cs.Stroke2 = new Stroke(Brushes.Transparent, 1f);
                nativeHidden = true;
                ChartControl.InvalidateVisual();
            }
            catch (Exception e)
            {
                Print("DeltaFootprint: could not hide the chart candles (" + e.Message + "). Set them to Transparent in Data Series.");
            }
        }

        private void RestoreNativeCandles()
        {
            try
            {
                if (!nativeHidden || ChartBars == null || ChartBars.Properties == null || ChartBars.Properties.ChartStyle == null)
                    return;
                var cs = ChartBars.Properties.ChartStyle;
                if (origUp != null) cs.UpBrush = origUp;
                if (origDown != null) cs.DownBrush = origDown;
                if (origStroke != null) cs.Stroke = origStroke;
                if (origStroke2 != null) cs.Stroke2 = origStroke2;
                nativeHidden = false;
            }
            catch { }
        }

        // =====================================================================
        //  QUICK BAR: toggle buttons at the bottom right of the chart window (tab strip)
        // =====================================================================
        // The bar itself is shared with the other giuli13 indicators (GiuliQuickBar.cs):
        // this indicator adds its own group of switches to it.
        private NinjaTrader.Gui.Chart.Chart chartWindow;
        private SWC.StackPanel quickGroup;

        private void AddQuickBar()
        {
            try
            {
                if (quickGroup != null || ChartControl == null || State >= State.Terminated)
                    return;
                NinjaTrader.Gui.Chart.Chart w;
                quickGroup = GiuliQuickBar.AddGroup(ChartControl, out w);
                chartWindow = w;
                if (quickGroup == null)
                    return;

                // ---- switches (add new ones here) ----
                AddToggle("Volume Profile", "Volume profile on / off", ShowVolumeProfile, on => ShowVolumeProfile = on);
                AddToggle("Values", "Numbers in the delta profile rows on / off", ShowValues, on => ShowValues = on);
                AddToggle("POC", "POC border on the delta profile on / off", ShowPoc, on => ShowPoc = on);
                AddToggle("VA Lines", "Value area high / low lines on / off", ShowValueArea, on => ShowValueArea = on);
                AddToggle("VA Highlight", "Value area highlight on / off", HighlightValueArea, on => HighlightValueArea = on);
                AddToggle("Delta Map", "Candles colored by delta dominance (on) or plain up / down colors (off)", UseDeltaMapCandles, on => UseDeltaMapCandles = on);

                if (chartWindow.MainTabControl != null)
                    chartWindow.MainTabControl.SelectionChanged += OnTabChanged;
                GiuliQuickBar.UpdateVisibility(chartWindow, ChartControl, quickGroup);
            }
            catch (Exception e)
            {
                Print("DeltaFootprint: quick bar not available (" + e.Message + ")");
            }
        }

        private void AddToggle(string text, string tip, bool state, Action<bool> apply)
        {
            GiuliQuickBar.AddSwitch(quickGroup, text, tip, state, on =>
            {
                apply(on);
                ForceRefresh();
            });
        }

        private void RemoveQuickBar()
        {
            var cw = chartWindow;
            var g = quickGroup;
            chartWindow = null;
            quickGroup = null;
            if (cw == null || g == null)
                return;

            cw.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (cw.MainTabControl != null)
                        cw.MainTabControl.SelectionChanged -= OnTabChanged;
                    GiuliQuickBar.RemoveGroup(cw, g);
                }
                catch { }
            });
        }

        // the group is shown only while the tab of this chart is selected
        private void OnTabChanged(object sender, SWC.SelectionChangedEventArgs e)
        {
            if (chartWindow != null && e.Source == chartWindow.MainTabControl)
                GiuliQuickBar.UpdateVisibility(chartWindow, ChartControl, quickGroup);
        }

        // =====================================================================
        //  CALCULATION
        // =====================================================================
        protected override void OnBarUpdate()
        {
            if (BarsInProgress == 1)
            {
                ProcessTick();
                return;
            }

            // Per-bar override of the native candle colors (body, outline and wick): applied on every
            // update of the primary bar, so the chart candle never shows through when a bar changes
            // from up to down or a new bar opens. Overrides disappear when the indicator is removed.
            if (BarsInProgress == 0 && HideChartCandles)
            {
                BarBrushes[0] = Brushes.Transparent;
                CandleOutlineBrushes[0] = Brushes.Transparent;
            }
        }

        private void ProcessTick()
        {
            if (CurrentBars[1] < 0)
                return;

            DateTime t = Times[1][0];
            if (t <= calcStart)
                return;

            double price = Closes[1][0];
            double vol = Volumes[1][0];
            int side = ClassifySide(price);
            lastPrice = price;
            lastSide = side;

            // chart bar of this trade (bars are stamped with their close time)
            int idx = (CurrentBars[0] < 0 || t > Times[0][0]) ? CurrentBars[0] + 1 : CurrentBars[0];
            if (idx < 0)
                return;

            // row key: price in ticks, grouped by "Ticks Per Row" (floor division, aligned to multiples of N ticks)
            int tick = (int)Math.Round(price / TickSize);
            int n = Math.Max(1, TicksPerRow);
            int key = tick >= 0 ? tick / n : -((-tick + n - 1) / n);

            lock (sync)
            {
                while (ladders.Count <= idx)
                    ladders.Add(null);
                Ladder lad = ladders[idx];
                if (lad == null)
                    ladders[idx] = lad = new Ladder();

                Level lv;
                if (!lad.Levels.TryGetValue(key, out lv))
                {
                    lv = new Level();
                    lad.Levels.Add(key, lv);
                    if (key < lad.MinTick) lad.MinTick = key;
                    if (key > lad.MaxTick) lad.MaxTick = key;
                }
                if (side > 0) { lv.Ask += vol; lad.TotalAsk += vol; }
                else { lv.Bid += vol; lad.TotalBid += vol; }

                double d = Math.Abs(lv.Ask - lv.Bid);
                if (d > lad.MaxAbsDelta) lad.MaxAbsDelta = d;

                double tv;
                lad.TickVol.TryGetValue(tick, out tv);
                lad.TickVol[tick] = tv + vol;

                if (tick < lad.TMin) lad.TMin = tick;
                if (tick > lad.TMax) lad.TMax = tick;

                int irow = FloorDiv(tick, Math.Max(1, ImbalanceTicksPerRow));
                Level tab;
                if (!lad.TickAB.TryGetValue(irow, out tab))
                    lad.TickAB.Add(irow, tab = new Level());
                if (side > 0) tab.Ask += vol; else tab.Bid += vol;
                if (irow < lad.IMin) lad.IMin = irow;
                if (irow > lad.IMax) lad.IMax = irow;

                // always collected, so the volume profile can be switched on live (quick bar) with full history
                {
                    int nv = Math.Max(1, VolumeProfileTicksPerRow);
                    int vkey = tick >= 0 ? tick / nv : -((-tick + nv - 1) / nv);
                    double vv;
                    lad.VolLevels.TryGetValue(vkey, out vv);
                    vv += vol;
                    lad.VolLevels[vkey] = vv;
                    if (vkey < lad.VMin) lad.VMin = vkey;
                    if (vkey > lad.VMax) lad.VMax = vkey;
                    if (vv > lad.VMaxVol) lad.VMaxVol = vv;
                }
            }
        }

        // Aggressor side: at/above ask = buy, at/below bid = sell, otherwise tick rule
        private int ClassifySide(double price)
        {
            int tickRule = lastPrice == 0 ? lastSide
                : price > lastPrice ? 1
                : price < lastPrice ? -1
                : lastSide;

            double ask, bid;
            if (State == State.Realtime)
            {
                ask = GetCurrentAsk(1);
                bid = GetCurrentBid(1);
            }
            else
            {
                ask = BarsArray[1].GetAsk(CurrentBars[1]);
                bid = BarsArray[1].GetBid(CurrentBars[1]);
            }

            if (ask > 0 && bid > 0 && ask > bid)
            {
                if (price >= ask) return 1;
                if (price <= bid) return -1;
            }
            return tickRule;
        }

        // =====================================================================
        //  RENDERING
        // =====================================================================
        // safety net: if the scale ever asks this indicator for its range, give the visible high / low, never 0
        public override void OnCalculateMinMax()
        {
            if (ChartBars == null || BarsArray == null || BarsArray[0].Count == 0)
                return;
            double min = double.MaxValue, max = double.MinValue;
            int from = Math.Max(0, ChartBars.FromIndex);
            int to = Math.Min(ChartBars.ToIndex, BarsArray[0].Count - 1);
            for (int i = from; i <= to; i++)
            {
                min = Math.Min(min, BarsArray[0].GetLow(i));
                max = Math.Max(max, BarsArray[0].GetHigh(i));
            }
            if (min <= max)
            {
                MinValue = min;
                MaxValue = max;
            }
        }

        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            if (ChartBars == null || ladders == null || RenderTarget == null)
                return;
            if (dxRow == null)
                OnRenderTargetChanged();
            if (dxRow == null)
                return;

            var oldAA = RenderTarget.AntialiasMode;
            RenderTarget.AntialiasMode = SharpDX.Direct2D1.AntialiasMode.Aliased;

            float d = (float)chartControl.Properties.BarDistance;          // width of one bar slot
            float cw = Math.Max(1f, Math.Min(CandleWidth, d * 0.4f));     // candle never takes more than 40% of the slot
            float rowOpacity = ProfileOpacity / 100f;
            float fullAt = FullColorAt / 100f;
            float neutralBelow = Math.Min(NeutralBelow / 100f, fullAt * 0.99f);   // always below Full Color At
            float minOpacity = MinOpacity / 100f;
            float panelTop = ChartPanel.Y, panelBottom = ChartPanel.Y + ChartPanel.H;
            double tickSize = TickSize;
            int tpr = Math.Max(1, TicksPerRow);
            // row k covers ticks [k*tpr, k*tpr + tpr - 1]; edges are half a tick outside them
            Func<int, double> rowTopPrice = k => (k * tpr + tpr - 1) * tickSize + tickSize / 2.0;
            Func<int, double> rowBottomPrice = k => k * tpr * tickSize - tickSize / 2.0;

            int from = Math.Max(0, ChartBars.FromIndex);
            int to = Math.Min(ChartBars.ToIndex, BarsArray[0].Count - 1);

            float vaPct = ValueAreaPercent / 100f;
            if (ShowValueArea && ValueAreaHighStroke != null) ValueAreaHighStroke.RenderTarget = RenderTarget;
            if (ShowValueArea && ValueAreaLowStroke != null) ValueAreaLowStroke.RenderTarget = RenderTarget;
            if (ShowPoc && PocStroke != null) PocStroke.RenderTarget = RenderTarget;

            // color intensity reference: biggest |delta| of all visible bars (option), otherwise of each bar
            double visibleMaxDelta = 0;
            if (ColorByVisibleArea)
                lock (sync)
                    for (int i = from; i <= to && i < ladders.Count; i++)
                        if (ladders[i] != null && ladders[i].MaxAbsDelta > visibleMaxDelta)
                            visibleMaxDelta = ladders[i].MaxAbsDelta;

            // text: all or nothing. Every slot has the same width and every row the same height, so the
            // numbers are shown only if the widest visible number fits in a row; otherwise none is shown.
            bool showText = false;
            if (ShowValues && dxTextFormat != null && to >= from)
            {
                // row height in pixels (one row = Ticks Per Row ticks), minus the 1 px gap and 1 px rounding
                // measured over 100 rows, so pixel rounding does not change it while the price moves
                double refPrice = BarsArray[0].GetClose(to);
                float rowPix = Math.Abs(chartScale.GetYByValue(refPrice) - chartScale.GetYByValue(refPrice + 100.0 * tpr * tickSize)) / 100f;
                if (rowPix >= 4f) rowPix -= 1f;
                rowPix -= 1f;

                // hysteresis: to turn ON the text must fit with a margin, to turn OFF it must really stop fitting.
                // Without it the text flashes on / off when it is right at the limit (e.g. the live bar adds a digit).
                float marginW = textWasShown ? 0f : 3f;
                float marginH = textWasShown ? 0f : 1.5f;

                // text width available in the profile (same layout as the drawing below, minus rounding)
                float slotW = d - 1f - SlotGap;
                float mainW = ShowVolumeProfile ? slotW / (1f + VolumeProfileWidth / 100f) : slotW;
                float textAvail = mainW - cw - 2f - 3f - 3f;

                if (textH + marginH <= rowPix + 1f && textAvail > 4f)
                {
                    string widest = null;
                    lock (sync)
                    {
                        for (int i = from; i <= to && i < ladders.Count; i++)
                        {
                            Ladder lad = ladders[i];
                            if (lad == null) continue;
                            foreach (var lv in lad.Levels.Values)
                            {
                                string t = RowText(lv);
                                if (widest == null || t.Length > widest.Length) widest = t;
                            }
                        }
                    }
                    if (widest != null && widest.Length * charW * 0.8f + marginW <= textAvail)
                        using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, widest, dxTextFormat, 2000, 1000))
                            showText = tl.Metrics.Width + marginW <= textAvail;
                }
            }
            textWasShown = showText;

            // totals (delta above the bar, volume below): all or nothing, like the row values
            bool showTotals = false;
            if ((ShowTotalDelta || ShowTotalVolume) && dxTotalDeltaFormat != null && dxTotalVolFormat != null && to >= from)
            {
                // width of the delta profile part of the slot (totals are centered on it)
                float slotW2 = d - 1f - SlotGap;
                float mainW2 = ShowVolumeProfile ? slotW2 / (1f + VolumeProfileWidth / 100f) : slotW2;
                float avail = mainW2 - cw - 2f - 2f;

                string widestD = null, widestV = null;
                lock (sync)
                    for (int i = from; i <= to && i < ladders.Count; i++)
                    {
                        Ladder lt = ladders[i];
                        if (lt == null) continue;
                        string td = (lt.TotalAsk - lt.TotalBid).ToString("0", CultureInfo.InvariantCulture);
                        string tv = (lt.TotalAsk + lt.TotalBid).ToString("0", CultureInfo.InvariantCulture);
                        if (widestD == null || td.Length > widestD.Length) widestD = td;
                        if (widestV == null || tv.Length > widestV.Length) widestV = tv;
                    }

                float marginT = totalsWereShown ? 0f : 3f;
                float need = 0;
                if (ShowTotalDelta && widestD != null)
                    using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, widestD, dxTotalDeltaFormat, 2000, 1000))
                        need = Math.Max(need, tl.Metrics.Width);
                if (ShowTotalVolume && widestV != null)
                    using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, widestV, dxTotalVolFormat, 2000, 1000))
                        need = Math.Max(need, tl.Metrics.Width);
                showTotals = (widestD != null || widestV != null) && need + marginT <= avail;
            }
            totalsWereShown = showTotals;

            float vpFrac = VolumeProfileWidth / 100f;
            int tprV = Math.Max(1, VolumeProfileTicksPerRow);

            // ---------- delta map candle colors (states up to the last bar) ----------
            MapState lastMap = new MapState();
            int lastBar = BarsArray[0].Count - 1;
            if (UseDeltaMapCandles && lastBar >= 0)
                lock (sync)
                {
                    // closed bars are cached once the indicator is realtime (during the historical load they are still filling)
                    if (State != State.Realtime)
                        mapCache.Clear();
                    while (mapCache.Count < lastBar)
                    {
                        int k = mapCache.Count;
                        mapCache.Add(ComputeMap(k, k > 0 ? mapCache[k - 1] : new MapState()));
                    }
                    lastMap = ComputeMap(lastBar, lastBar > 0 ? mapCache[lastBar - 1] : new MapState());
                }

            // ---------- stacked imbalance extensions: from the bar that made the zone to the first touch ----------
            // drawn first, so every bar (candle, profiles) is painted over them
            if (ShowStackedImbalance && ExtendUntilTouch)
                DrawZoneExtensions(chartControl, chartScale, d, cw, vpFrac, from, to);

            for (int i = from; i <= to; i++)
            {
                float xc = chartControl.GetXByBarIndex(ChartBars, i);
                float left = (float)Math.Round((double)(xc - d / 2f + 1f));
                float right = (float)Math.Round((double)(xc + d / 2f - SlotGap));

                // split the slot: [candle + delta profile][volume profile]
                float vpX0 = 0, vpW = 0;
                if (ShowVolumeProfile)
                {
                    float slotRight = right;
                    right = (float)Math.Round((double)(left + (slotRight - left) / (1f + vpFrac)));
                    vpX0 = right + 2f;
                    vpW = slotRight - vpX0;
                }

                lock (sync)
                {
                    Ladder lad = i < ladders.Count ? ladders[i] : null;
                    bool hasProfile = lad != null && lad.Levels.Count > 0;

                    // ---------- value area (from volume, not delta) ----------
                    // value area and POC in 1-tick units (exact prices), shared by every part of the bar
                    bool hasTickVa = false;
                    int tLo = 0, tHi = 0, tPoc = 0;
                    if (lad != null && lad.TickVol.Count > 0 && (ShowValueArea || HighlightValueArea || ShowPoc || ShowVolumeProfile))
                    {
                        Ladder L0 = lad;
                        ComputeValueArea(L0.TMin, L0.TMax, k => { double x; return L0.TickVol.TryGetValue(k, out x) ? x : 0; },
                            vaPct, out tLo, out tHi, out tPoc);
                        hasTickVa = true;
                    }

                    bool hasVa = false;
                    float yVah = 0, yVal = 0;
                    int poc = 0;   // delta profile row that contains the POC tick
                    if (hasProfile && hasTickVa && (ShowValueArea || HighlightValueArea || ShowPoc))
                    {
                        poc = FloorDiv(tPoc, tpr);
                        yVah = (float)chartScale.GetYByValue(tHi * tickSize + tickSize / 2.0);   // top edge of the VAH tick
                        yVal = (float)chartScale.GetYByValue(tLo * tickSize - tickSize / 2.0);   // bottom edge of the VAL tick
                        hasVa = true;

                        // background first, so candle and profile stay on top
                        if (HighlightValueArea && dxVaFill != null)
                        {
                            dxVaFill.Opacity = ValueAreaOpacity / 100f;
                            // over the delta profile, and over the volume profile too (Extend Over Volume Profile)
                            float hiEnd = (ExtendVaOverVp && ShowVolumeProfile && vpW > 0) ? vpX0 + vpW : right;
                            RenderTarget.FillRectangle(new SharpDX.RectangleF(left, yVah, hiEnd - left, Math.Max(1f, yVal - yVah)), dxVaFill);
                        }
                    }

                    // ---------- candle (left side of the slot) ----------
                    double o = BarsArray[0].GetOpen(i), h = BarsArray[0].GetHigh(i);
                    double l = BarsArray[0].GetLow(i), c = BarsArray[0].GetClose(i);
                    bool up = c >= o;
                    var candleBrush = up ? dxCandleUp : dxCandleDown;
                    if (UseDeltaMapCandles && i <= lastBar)
                    {
                        MapState ms = i < lastBar ? (i < mapCache.Count ? mapCache[i] : new MapState()) : lastMap;
                        if (ms.Active)
                        {
                            // hue = sign of the dominance, shade = strength vs the previous bars (weak -> strong)
                            float kk = (float)MapIntensity(i, ms.Value, lastMap);
                            dxCandleMap.Color = ms.Bull ? Lerp(cMapBullWeak, cMapBullStrong, kk) : Lerp(cMapBearWeak, cMapBearStrong, kk);
                            candleBrush = dxCandleMap;
                        }
                        // bars without tick data keep the up / down colors
                    }

                    float yHigh = chartScale.GetYByValue(h), yLow = chartScale.GetYByValue(l);
                    float yOpen = chartScale.GetYByValue(o), yClose = chartScale.GetYByValue(c);
                    float bodyTop = Math.Min(yOpen, yClose);
                    float bodyH = Math.Max(1f, Math.Abs(yOpen - yClose));
                    float wickX = left + (float)Math.Floor((double)(cw / 2f)) + 0.5f;

                    RenderTarget.DrawLine(new SharpDX.Vector2(wickX, yHigh), new SharpDX.Vector2(wickX, yLow), candleBrush, 1f);
                    RenderTarget.FillRectangle(new SharpDX.RectangleF(left, bodyTop, cw, bodyH), candleBrush);

                    // ---------- delta profile (right of the candle, left to right) ----------
                    float px0 = left + cw + 2f;
                    float pw = right - px0;

                    // ---------- stacked imbalances (diagonal bid x ask on imbalance rows), behind the delta rows ----------
                    if (ShowStackedImbalance && lad != null && lad.TickAB.Count > 0 && pw >= 2f)
                    {
                        stackBuf.Clear();
                        FindStacks(lad, true, stackBuf);
                        FindStacks(lad, false, stackBuf);
                        float sOp = StackOpacity / 100f;
                        foreach (var st in stackBuf)
                        {
                            float zTop = chartScale.GetYByValue(ImbRowHighPrice(st.Hi) + tickSize / 2.0);
                            float zBot = chartScale.GetYByValue(ImbRowLowPrice(st.Lo) - tickSize / 2.0);
                            SharpDX.Color4 zc = st.Buy ? cZoneBuy : cZoneSell;
                            dxRow.Color = new SharpDX.Color4(zc.Red, zc.Green, zc.Blue, zc.Alpha * sOp);
                            RenderTarget.FillRectangle(new SharpDX.RectangleF(px0, (float)Math.Round((double)zTop), pw, Math.Max(1f, zBot - zTop)), dxRow);
                        }
                    }

                    if (hasProfile && pw >= 2f)
                    {
                        double maxDelta = lad.MaxAbsDelta;                                       // row length: always per bar
                        double colorMax = ColorByVisibleArea ? visibleMaxDelta : maxDelta;       // color intensity

                        for (int k = lad.MinTick; k <= lad.MaxTick; k++)
                        {
                            Level lv;
                            if (!lad.Levels.TryGetValue(k, out lv))
                                continue;

                            float yTop = chartScale.GetYByValue(rowTopPrice(k));
                            float yBot = chartScale.GetYByValue(rowBottomPrice(k));
                            if (yBot < panelTop || yTop > panelBottom)
                                continue;

                            float rh = yBot - yTop;
                            if (rh >= 4f) rh -= 1f;          // 1 px gap between rows when there is room
                            if (rh < 1f) rh = 1f;

                            double delta = lv.Ask - lv.Bid;
                            double size = maxDelta > 0 ? Math.Abs(delta) / maxDelta : 0.0;   // 0..1

                            // length = |delta|
                            float w = (float)(size * pw);
                            if (w < 1f) w = 1f;   // delta 0: 1 px neutral mark, so the traded level stays visible

                            // color: neutral gray -> green / violet, more intense as |delta| grows
                            // color from DELTA only: |delta| of the row vs the biggest |delta| (bar or visible area).
                            //   below "Neutral Below"      -> pure neutral
                            //   from there to "Full Color At" -> blend neutral -> buy / sell
                            //   above "Full Color At"     -> full buy / sell color
                            double colorSize = colorMax > 0 ? Math.Abs(delta) / colorMax : 0.0;
                            float kc = colorSize <= neutralBelow ? 0f
                                : colorSize >= fullAt ? 1f
                                : (float)((colorSize - neutralBelow) / (fullAt - neutralBelow));
                            SharpDX.Color4 col;
                            float alpha = rowOpacity;
                            if (UseNeutralColor)
                                col = Lerp(cNeutral, delta >= 0 ? cPos : cNeg, kc);     // gray -> green / red
                            else
                            {
                                col = delta >= 0 ? cPos : cNeg;                          // only buy / sell color,
                                alpha *= minOpacity + (1f - minOpacity) * kc;            // magnitude = opacity
                            }
                            dxRow.Color = new SharpDX.Color4(col.Red, col.Green, col.Blue, col.Alpha * alpha);

                            float ry = (float)Math.Round((double)yTop);
                            RenderTarget.FillRectangle(new SharpDX.RectangleF(px0, ry, w, rh), dxRow);

                            // level border (skipped when the bar is too small: it would cover the color)
                            if (ShowLevelBorders && dxLevelBorder != null && w >= 3f && rh >= 3f)
                                RenderTarget.DrawRectangle(new SharpDX.RectangleF(px0 + 0.5f, ry + 0.5f, w - 1f, rh - 1f), dxLevelBorder, 1f);

                            // number, only if it fits in the row
                            if (showText)
                                DrawRowText(RowText(lv), new SharpDX.RectangleF(px0 + 3f, ry, pw - 3f, rh),
                                    delta > 0 ? dxTextBuy : delta < 0 ? dxTextSell : dxText);
                        }

                        // ---------- POC row border (highest volume row) ----------
                        if (ShowPoc && PocStroke != null && PocStroke.BrushDX != null)
                        {
                            float pTop = (float)Math.Round((double)chartScale.GetYByValue(rowTopPrice(poc)));
                            float pBot = (float)Math.Round((double)chartScale.GetYByValue(rowBottomPrice(poc)));
                            float pw2 = PocStroke.Width;
                            float inset = pw2 / 2f;   // keep the border inside the row
                            var r = new SharpDX.RectangleF(px0 + inset, pTop + inset,
                                Math.Max(1f, pw - pw2), Math.Max(1f, pBot - pTop - pw2));
                            RenderTarget.DrawRectangle(r, PocStroke.BrushDX, pw2, PocStroke.StrokeStyle);
                        }
                    }

                    // ---------- VAH / VAL lines (on top) ----------
                    if (hasVa && ShowValueArea)
                    {
                        // optionally extended over the volume profile, up to the end of the slot
                        float lineEnd = (ExtendVaOverVp && ShowVolumeProfile && vpW > 0) ? vpX0 + vpW : right;
                        DrawHLine(ValueAreaHighStroke, left, lineEnd, yVah);
                        DrawHLine(ValueAreaLowStroke, left, lineEnd, yVal);
                    }

                    // ---------- volume profile (right part of the slot, left to right) ----------
                    if (ShowVolumeProfile && hasTickVa && vpW >= 2f && lad.VolLevels.Count > 0 && lad.VMaxVol > 0)
                    {
                        int vPoc = FloorDiv(tPoc, tprV);   // row that contains the POC tick

                        for (int k = lad.VMin; k <= lad.VMax; k++)
                        {
                            double v;
                            if (!lad.VolLevels.TryGetValue(k, out v) || v <= 0)
                                continue;

                            float yTop = chartScale.GetYByValue((k * tprV + tprV - 1) * tickSize + tickSize / 2.0);
                            float yBot = chartScale.GetYByValue(k * tprV * tickSize - tickSize / 2.0);
                            if (yBot < panelTop || yTop > panelBottom)
                                continue;

                            float rh = yBot - yTop;
                            if (rh >= 4f) rh -= 1f;
                            if (rh < 1f) rh = 1f;

                            float w = Math.Max(1f, (float)(v / lad.VMaxVol * vpW));
                            // row covers ticks [k*tprV, k*tprV + tprV - 1]: inside if any of them is in the value area
                            bool inVa = k * tprV <= tHi && k * tprV + tprV - 1 >= tLo;
                            var brush = k == vPoc ? dxVpPoc : (inVa ? dxVpInside : dxVpOutside);
                            RenderTarget.FillRectangle(new SharpDX.RectangleF(vpX0, (float)Math.Round((double)yTop), w, rh), brush);
                        }
                    }

                    // ---------- totals: delta above the high, volume below the low ----------
                    if (showTotals && lad != null)
                    {
                        // centered on the delta profile part of the slot
                        float tx = px0, tw = Math.Max(1f, right - px0);
                        if (ShowTotalDelta)
                        {
                            double td = lad.TotalAsk - lad.TotalBid;
                            var b = td > 0 ? dxTotalBuy : td < 0 ? dxTotalSell : dxText;
                            RenderTarget.DrawText(td.ToString("0", CultureInfo.InvariantCulture), dxTotalDeltaFormat,
                                new SharpDX.RectangleF(tx, yHigh - TotalsPadding - totalDeltaH, tw, totalDeltaH), b);
                        }
                        if (ShowTotalVolume)
                        {
                            RenderTarget.DrawText((lad.TotalAsk + lad.TotalBid).ToString("0", CultureInfo.InvariantCulture), dxTotalVolFormat,
                                new SharpDX.RectangleF(tx, yLow + TotalsPadding, tw, totalVolH), dxText);
                        }
                    }
                }
            }

            // stacked imbalance price labels, on top of everything
            if (ShowStackedImbalance && ShowZoneLabels)
                DrawZoneLabels(chartControl, chartScale, d, cw, vpFrac, from, to);

            RenderTarget.AntialiasMode = oldAA;
        }

        // Value area from the volume at each price (ask + bid), classic method:
        // start at the POC (highest volume row) and add the bigger neighbour row (above or below)
        // until the area holds "Value Area %" of the bar volume. Call inside lock.
        private static void ComputeValueArea(int min, int max, Func<int, double> volumeAt, double pct, out int vaLow, out int vaHigh, out int poc)
        {
            double total = 0, maxV = -1;
            poc = min;
            for (int k = min; k <= max; k++)
            {
                double v = volumeAt(k);
                total += v;
                if (v > maxV) { maxV = v; poc = k; }
            }

            double target = total * pct;
            double acc = maxV;
            int lo = poc, hi = poc;
            while (acc < target && (lo > min || hi < max))
            {
                double vUp = hi < max ? volumeAt(hi + 1) : -1;
                double vDn = lo > min ? volumeAt(lo - 1) : -1;
                if (vUp >= vDn) { hi++; acc += vUp; }
                else { lo--; acc += vDn; }
            }
            vaLow = lo;
            vaHigh = hi;
        }

        private string RowText(Level lv)
        {
            switch (RowValueType)
            {
                case DeltaFootprintValueType.Volume:
                    return (lv.Ask + lv.Bid).ToString("0", CultureInfo.InvariantCulture);
                case DeltaFootprintValueType.BidAsk:
                    return lv.Bid.ToString("0", CultureInfo.InvariantCulture) + " x " + lv.Ask.ToString("0", CultureInfo.InvariantCulture);
                default:
                    return (lv.Ask - lv.Bid).ToString("0", CultureInfo.InvariantCulture);
            }
        }

        // draws the text left aligned and vertically centered (the fit is decided once per render, see showText)
        private void DrawRowText(string s, SharpDX.RectangleF rect, SharpDX.Direct2D1.Brush brush)
        {
            if (brush == null || rect.Width < 1f || rect.Height < 1f)
                return;
            RenderTarget.DrawText(s, dxTextFormat, rect, brush, SharpDX.Direct2D1.DrawTextOptions.None);
        }

        private struct ImbStack
        {
            public int Lo, Hi;      // ticks, inclusive
            public bool Buy;
        }
        private readonly List<ImbStack> stackBuf = new List<ImbStack>();

        // Diagonal imbalances on imbalance rows ("Imbalance Ticks Per Row", t = row):
        //   buy  at t: Ask(t) >= ratio x Bid(t - 1)
        //   sell at t: Bid(t) >= ratio x Ask(t + 1)
        // a missing / zero opposite side counts as 1 (a single lot is not an infinite imbalance).
        private bool IsImbalance(Ladder lad, int t, bool buy)
        {
            Level here, other;
            lad.TickAB.TryGetValue(t, out here);
            lad.TickAB.TryGetValue(buy ? t - 1 : t + 1, out other);
            double v = here == null ? 0 : (buy ? here.Ask : here.Bid);
            double o = other == null ? 0 : (buy ? other.Bid : other.Ask);
            return v > 0 && v >= MinImbalanceVolume && v >= ImbalanceRatio * Math.Max(1.0, o);
        }

        // Stacks: imbalances of the same side with at most "Max Gap Rows" non-imbalance ticks between them;
        // the stack length is the span from the first to the last imbalance (gaps included). Call inside lock.
        private void FindStacks(Ladder lad, bool buy, List<ImbStack> outList)
        {
            int start = int.MinValue, end = int.MinValue, gap = 0;
            for (int t = lad.IMin; t <= lad.IMax + 1; t++)
            {
                bool imb = t <= lad.IMax && IsImbalance(lad, t, buy);
                if (imb)
                {
                    if (start == int.MinValue) start = t;
                    end = t;
                    gap = 0;
                }
                else if (start != int.MinValue)
                {
                    gap++;
                    if (gap > MaxGapRows || t > lad.IMax)
                    {
                        if (end - start + 1 >= StackRows)
                            outList.Add(new ImbStack { Lo = start, Hi = end, Buy = buy });
                        start = end = int.MinValue;
                        gap = 0;
                    }
                }
            }
        }

        // A stacked imbalance zone and how far it extends
        private class Zone
        {
            public int Bar;             // bar that made the zone
            public int Lo, Hi;          // ticks, inclusive
            public bool Buy;
            public int EndBar = -1;     // first bar that came back into it (-1 = not touched yet)
            public int Checked;         // next closed bar to check
            public bool Left;           // price has traded completely away from the zone (closed bar)
        }
        private readonly Dictionary<int, List<Zone>> zoneCache = new Dictionary<int, List<Zone>>();   // closed bars only (UI thread)
        private readonly List<Zone> liveZones = new List<Zone>();

        // x of the right end of the delta profile of bar i (same layout as OnRender)
        private float ProfileRight(ChartControl cc, int i, float d, float vpFrac)
        {
            float xc = cc.GetXByBarIndex(ChartBars, i);
            float left = (float)Math.Round((double)(xc - d / 2f + 1f));
            float right = (float)Math.Round((double)(xc + d / 2f - SlotGap));
            if (ShowVolumeProfile)
                right = (float)Math.Round((double)(left + (right - left) / (1f + vpFrac)));
            return right;
        }

        private float WickX(ChartControl cc, int i, float d, float cw)
        {
            float xc = cc.GetXByBarIndex(ChartBars, i);
            float left = (float)Math.Round((double)(xc - d / 2f + 1f));
            return left + (float)Math.Floor((double)(cw / 2f)) + 0.5f;
        }

        // zones of bar i. Closed bars: calculated once and cached. Forming bar: recalculated (not cached). Call inside lock.
        private List<Zone> GetZones(int i, Ladder lad, bool closed)
        {
            List<Zone> zones;
            if (closed && zoneCache.TryGetValue(i, out zones))
                return zones;
            zones = new List<Zone>();
            stackBuf.Clear();
            FindStacks(lad, true, stackBuf);
            FindStacks(lad, false, stackBuf);
            foreach (var st in stackBuf)
                zones.Add(new Zone { Bar = i, Lo = st.Lo, Hi = st.Hi, Buy = st.Buy, Checked = i + 1 });
            if (closed)
                zoneCache[i] = zones;
            return zones;
        }

        // Imbalance digits ("dominant x opposite", e.g. 10 x 3) on every imbalanced tick of a zone:
        // at the start of the zone and, for untested zones, in a column next to the last bar.
        // Shown only when zoomed in enough for one tick row to hold the text. Drawn last, on top of everything.
        private void DrawZoneLabels(ChartControl cc, ChartScale cs, float d, float cw, float vpFrac, int from, int to)
        {
            int last = BarsArray[0].Count - 1;
            if (last < 0 || dxZoneFormat == null) return;
            double ts = TickSize;

            // one tick row in pixels (measured over 100 ticks, stable while the price moves)
            double refP = BarsArray[0].GetClose(last);
            float rowPix = Math.Abs(cs.GetYByValue(refP) - cs.GetYByValue(refP + 100.0 * ts)) / 100f * Math.Max(1, ImbalanceTicksPerRow);
            if (rowPix < zoneLabelH)
                return;   // zoomed out: no digits

            float endX = cc.GetXByBarIndex(ChartBars, last) + d / 2f + 2f;   // column right of the last bar

            lock (sync)
            {
                int maxBar = Math.Min(Math.Min(last, to), ladders.Count - 1);
                for (int i = 0; i <= maxBar; i++)
                {
                    Ladder lad = ladders[i];
                    if (lad == null || lad.TickAB.Count == 0) continue;
                    bool closed = i < last;
                    bool startVisible = i >= from;
                    if (!startVisible && !ExtendUntilTouch) continue;

                    foreach (var z in GetZones(i, lad, closed))
                    {
                        bool showEnd = ExtendUntilTouch && closed && z.EndBar < 0;                          // untested: next to the last bar
                        bool showTouched = ExtendUntilTouch && closed && z.EndBar >= from && z.EndBar <= to;  // closed by a touch: at its end
                        if (!startVisible && !showEnd && !showTouched) continue;

                        SharpDX.Color4 zc = z.Buy ? cZoneBuy : cZoneSell;
                        dxZoneText.Color = new SharpDX.Color4(zc.Red, zc.Green, zc.Blue, 1f);
                        // start: after the whole slot of the bar (past the volume profile too)
                        float startX = cc.GetXByBarIndex(ChartBars, i) + d / 2f - SlotGap + 3f;
                        // touched: right-aligned, ending just before the candle that touched the zone
                        float touchX = showTouched ? WickX(cc, z.EndBar, d, cw) - 3f : 0f;

                        for (int t = z.Lo; t <= z.Hi; t++)
                        {
                            if (!IsImbalance(lad, t, z.Buy)) continue;   // gap rows: no digits

                            Level here, other;
                            lad.TickAB.TryGetValue(t, out here);
                            lad.TickAB.TryGetValue(z.Buy ? t - 1 : t + 1, out other);
                            double v = here == null ? 0 : (z.Buy ? here.Ask : here.Bid);
                            double o = other == null ? 0 : (z.Buy ? other.Bid : other.Ask);
                            string txt = v.ToString("0", CultureInfo.InvariantCulture) + " x " + o.ToString("0", CultureInfo.InvariantCulture);

                            float yMid = cs.GetYByValue((ImbRowLowPrice(t) + ImbRowHighPrice(t)) / 2.0);
                            var r0 = new SharpDX.RectangleF(0f, yMid - zoneLabelH / 2f, 500f, zoneLabelH);
                            if (startVisible)
                            {
                                r0.X = startX;
                                RenderTarget.DrawText(txt, dxZoneFormat, r0, dxZoneText);
                            }
                            if (showEnd)
                            {
                                r0.X = endX;
                                RenderTarget.DrawText(txt, dxZoneFormat, r0, dxZoneText);
                            }
                            if (showTouched)
                            {
                                RenderTarget.DrawText(txt, dxZoneFormatRight,
                                    new SharpDX.RectangleF(touchX - 500f, yMid - zoneLabelH / 2f, 500f, zoneLabelH), dxZoneText);
                            }
                        }
                    }
                }
            }
        }

        private void DrawZoneExtensions(ChartControl cc, ChartScale cs, float d, float cw, float vpFrac, int from, int to)
        {
            int count = BarsArray[0].Count;
            int last = count - 1;
            if (last < 0) return;
            double ts = TickSize;
            float panelRight = ChartPanel.X + ChartPanel.W;
            float sOp = StackOpacity / 100f;

            lock (sync)
            {
                int maxBar = Math.Min(Math.Min(last, to), ladders.Count - 1);
                for (int i = 0; i <= maxBar; i++)
                {
                    Ladder lad = ladders[i];
                    if (lad == null || lad.TickAB.Count == 0) continue;

                    // zones of this bar (cached once the bar is closed); the forming bar has nothing to extend yet
                    if (i >= last)
                        continue;
                    List<Zone> zones = GetZones(i, lad, true);

                    foreach (var z in zones)
                    {
                        double zLoP = ImbRowLowPrice(z.Lo), zHiP = ImbRowHighPrice(z.Hi);

                        // First touch = the first bar that trades back into the zone AFTER price has left it
                        // (a bar completely above or below the zone). Bars still overlapping right after the
                        // zone was made do not end it. Closed bars are checked once, the forming bar every time.
                        if (z.EndBar < 0)
                        {
                            bool left = z.Left;
                            for (int j = z.Checked; j <= last; j++)
                            {
                                bool overlap = BarsArray[0].GetLow(j) <= zHiP && BarsArray[0].GetHigh(j) >= zLoP;
                                if (left && overlap)
                                {
                                    z.EndBar = j;   // came back: permanent (a bar's range only grows)
                                    break;
                                }
                                if (!overlap)
                                    left = true;
                                if (j < last)
                                {
                                    z.Checked = j + 1;      // closed bar: remember the result
                                    z.Left = left;
                                }
                            }
                        }

                        if (z.EndBar >= 0 && z.EndBar < from)
                            continue;   // touched before the visible area

                        float x0 = ProfileRight(cc, z.Bar, d, vpFrac);
                        float x1 = z.EndBar >= 0 ? WickX(cc, z.EndBar, d, cw) : panelRight;
                        x0 = Math.Max(x0, ChartPanel.X);
                        if (x1 <= x0) continue;

                        float yTop = cs.GetYByValue(zHiP + ts / 2.0);
                        float yBot = cs.GetYByValue(zLoP - ts / 2.0);
                        SharpDX.Color4 zc = z.Buy ? cZoneBuy : cZoneSell;
                        dxRow.Color = new SharpDX.Color4(zc.Red, zc.Green, zc.Blue, zc.Alpha * sOp);
                        RenderTarget.FillRectangle(new SharpDX.RectangleF(x0, (float)Math.Round((double)yTop), x1 - x0, Math.Max(1f, yBot - yTop)), dxRow);
                    }
                }
            }
        }

        // price of the lowest / highest tick of an imbalance row
        private double ImbRowLowPrice(int r) { int n = Math.Max(1, ImbalanceTicksPerRow); return (double)r * n * TickSize; }
        private double ImbRowHighPrice(int r) { int n = Math.Max(1, ImbalanceTicksPerRow); return ((double)r * n + n - 1) * TickSize; }

        // ===== Delta map (same logic as the DeltaMap indicator) =====
        private struct MapState
        {
            public double Value;    // dominance (smoothed delta)
            public bool Bull;
            public bool Active;     // bar has tick data
        }
        private readonly List<MapState> mapCache = new List<MapState>();   // closed bars (UI thread)

        // call inside lock
        private MapState ComputeMap(int i, MapState prev)
        {
            var st = new MapState();
            Ladder lad = i < ladders.Count ? ladders[i] : null;
            if (lad == null || lad.TotalAsk + lad.TotalBid <= 0)
                return st;   // no tick data: not active
            st.Active = true;
            double delta = lad.TotalAsk - lad.TotalBid;

            switch (MapSource)
            {
                case DeltaFootprintMapSource.EmaDelta:
                    if (!prev.Active) st.Value = delta;   // seed
                    else
                    {
                        double alpha = 2.0 / (MapPeriod + 1);
                        st.Value = alpha * delta + (1 - alpha) * prev.Value;
                    }
                    break;
                case DeltaFootprintMapSource.CumulativeChange:
                    {
                        double sum = delta;
                        for (int j = Math.Max(0, i - MapPeriod + 1); j < i; j++)
                        {
                            Ladder p = j < ladders.Count ? ladders[j] : null;
                            if (p != null) sum += p.TotalAsk - p.TotalBid;
                        }
                        st.Value = sum;
                    }
                    break;
                default:
                    st.Value = delta;
                    break;
            }

            // hue: sign of the dominance; exactly 0 keeps the previous hue
            if (st.Value > 0) st.Bull = true;
            else if (st.Value < 0) st.Bull = false;
            else st.Bull = prev.Active ? prev.Bull : delta >= 0;
            return st;
        }

        // 0 = weak shade, 1 = strong shade: |dominance| vs the average |dominance| of the previous Lookback bars
        private double MapIntensity(int i, double value, MapState lastMap)
        {
            double sum = 0;
            int n = 0;
            for (int j = Math.Max(0, i - MapLookback); j < i; j++)
            {
                MapState p = j < mapCache.Count ? mapCache[j] : lastMap;
                if (!p.Active) continue;
                sum += Math.Abs(p.Value);
                n++;
            }
            if (n < 2) return 0.5;
            double avg = sum / n;
            if (avg <= 0) return value != 0 ? 1.0 : 0.0;
            return Math.Min(1.0, Math.Abs(value) / (avg * MapFullAtMultiple));
        }

        private static int FloorDiv(int a, int n)
        {
            return a >= 0 ? a / n : -((-a + n - 1) / n);
        }

        private static double LevelVolume(Ladder lad, int k)
        {
            Level lv;
            return lad.Levels.TryGetValue(k, out lv) ? lv.Ask + lv.Bid : 0;
        }

        private void DrawHLine(Stroke stroke, float x0, float x1, float y)
        {
            if (stroke == null || stroke.BrushDX == null)
                return;
            // keep odd widths on the pixel center so the line is sharp
            float yy = ((int)Math.Round((double)stroke.Width) % 2 == 1) ? (float)Math.Floor((double)y) + 0.5f : y;
            RenderTarget.DrawLine(new SharpDX.Vector2(x0, yy), new SharpDX.Vector2(x1, yy), stroke.BrushDX, stroke.Width, stroke.StrokeStyle);
        }

        public override void OnRenderTargetChanged()
        {
            DisposeDx();
            if (RenderTarget == null)
                return;

            dxRow = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(1f, 1f, 1f, 1f));
            dxCandleUp = (CandleUpColor ?? Brushes.LimeGreen).ToDxBrush(RenderTarget);
            dxCandleDown = (CandleDownColor ?? Brushes.BlueViolet).ToDxBrush(RenderTarget);
            dxVaFill = (ValueAreaColor ?? Brushes.SlateGray).ToDxBrush(RenderTarget);
            dxText = (TextColor ?? Brushes.White).ToDxBrush(RenderTarget);
            dxTextBuy = (BuyTextColor ?? Brushes.LightBlue).ToDxBrush(RenderTarget);
            dxLevelBorder = (LevelBorderColor ?? Brushes.Black).ToDxBrush(RenderTarget);
            dxVpInside = (VolumeProfileVaColor ?? Brushes.SlateGray).ToDxBrush(RenderTarget);
            dxVpOutside = (VolumeProfileOutsideColor ?? Brushes.DimGray).ToDxBrush(RenderTarget);
            dxVpPoc = (VolumeProfilePocColor ?? Brushes.White).ToDxBrush(RenderTarget);
            dxTotalBuy = (PositiveColor ?? Brushes.DodgerBlue).ToDxBrush(RenderTarget);
            dxTotalSell = (NegativeColor ?? Brushes.Firebrick).ToDxBrush(RenderTarget);

            dxTotalDeltaFormat = MakeCenteredFormat(TotalDeltaTextSize, out totalDeltaH);
            dxTotalVolFormat = MakeCenteredFormat(TotalVolumeTextSize, out totalVolH);
            dxTextSell = (SellTextColor ?? Brushes.Red).ToDxBrush(RenderTarget);

            dxTextFormat = new SimpleFont("Arial", TextSize) { Bold = TextBold }.ToDirectWriteTextFormat();
            dxTextFormat.TextAlignment = SharpDX.DirectWrite.TextAlignment.Leading;
            dxTextFormat.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            dxTextFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
            using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, "0", dxTextFormat, 1000, 1000))
            {
                charW = tl.Metrics.Width;
                textH = tl.Metrics.Height;
            }
            cPos = ToColor4(PositiveColor, Colors.LimeGreen);
            cNeg = ToColor4(NegativeColor, Colors.BlueViolet);
            cNeutral = ToColor4(NeutralColor, Colors.Gray);
            cZoneBuy = ToColor4(BuyZoneColor, Colors.DodgerBlue);
            cZoneSell = ToColor4(SellZoneColor, Colors.Firebrick);
            cMapBullWeak = ToColor4(MapBullWeak, Colors.SteelBlue);
            cMapBullStrong = ToColor4(MapBullStrong, Colors.DodgerBlue);
            cMapBearWeak = ToColor4(MapBearWeak, Colors.Maroon);
            cMapBearStrong = ToColor4(MapBearStrong, Colors.OrangeRed);
            dxCandleMap = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(1f, 1f, 1f, 1f));
            dxZoneText = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(1f, 1f, 1f, 1f));
            dxZoneFormat = new SimpleFont("Arial", ZoneLabelSize) { Bold = TextBold }.ToDirectWriteTextFormat();
            dxZoneFormat.TextAlignment = SharpDX.DirectWrite.TextAlignment.Leading;
            dxZoneFormat.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            dxZoneFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
            using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, "0", dxZoneFormat, 1000, 1000))
                zoneLabelH = tl.Metrics.Height;
            dxZoneFormatRight = new SimpleFont("Arial", ZoneLabelSize) { Bold = TextBold }.ToDirectWriteTextFormat();
            dxZoneFormatRight.TextAlignment = SharpDX.DirectWrite.TextAlignment.Trailing;
            dxZoneFormatRight.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            dxZoneFormatRight.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
        }

        private SharpDX.DirectWrite.TextFormat MakeCenteredFormat(int size, out float height)
        {
            var f = new SimpleFont("Arial", size) { Bold = TextBold }.ToDirectWriteTextFormat();
            f.TextAlignment = SharpDX.DirectWrite.TextAlignment.Center;
            f.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            f.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
            using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, "0", f, 1000, 1000))
                height = tl.Metrics.Height;
            return f;
        }

        private static SharpDX.Color4 ToColor4(Brush b, Color fallback)
        {
            var sc = b as SolidColorBrush;
            Color c = sc != null ? sc.Color : fallback;
            return new SharpDX.Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        }

        private static SharpDX.Color4 Lerp(SharpDX.Color4 a, SharpDX.Color4 b, float k)
        {
            return new SharpDX.Color4(
                a.Red + (b.Red - a.Red) * k,
                a.Green + (b.Green - a.Green) * k,
                a.Blue + (b.Blue - a.Blue) * k,
                a.Alpha + (b.Alpha - a.Alpha) * k);
        }

        private void DisposeDx()
        {
            if (dxRow != null) { dxRow.Dispose(); dxRow = null; }
            if (dxCandleMap != null) { dxCandleMap.Dispose(); dxCandleMap = null; }
            if (dxZoneText != null) { dxZoneText.Dispose(); dxZoneText = null; }
            if (dxZoneFormat != null) { dxZoneFormat.Dispose(); dxZoneFormat = null; }
            if (dxZoneFormatRight != null) { dxZoneFormatRight.Dispose(); dxZoneFormatRight = null; }
            if (dxCandleUp != null) { dxCandleUp.Dispose(); dxCandleUp = null; }
            if (dxCandleDown != null) { dxCandleDown.Dispose(); dxCandleDown = null; }
            if (dxVaFill != null) { dxVaFill.Dispose(); dxVaFill = null; }
            if (dxText != null) { dxText.Dispose(); dxText = null; }
            if (dxTextBuy != null) { dxTextBuy.Dispose(); dxTextBuy = null; }
            if (dxLevelBorder != null) { dxLevelBorder.Dispose(); dxLevelBorder = null; }
            if (dxVpInside != null) { dxVpInside.Dispose(); dxVpInside = null; }
            if (dxVpOutside != null) { dxVpOutside.Dispose(); dxVpOutside = null; }
            if (dxVpPoc != null) { dxVpPoc.Dispose(); dxVpPoc = null; }
            if (dxTotalBuy != null) { dxTotalBuy.Dispose(); dxTotalBuy = null; }
            if (dxTotalSell != null) { dxTotalSell.Dispose(); dxTotalSell = null; }
            if (dxTotalDeltaFormat != null) { dxTotalDeltaFormat.Dispose(); dxTotalDeltaFormat = null; }
            if (dxTotalVolFormat != null) { dxTotalVolFormat.Dispose(); dxTotalVolFormat = null; }
            if (dxTextSell != null) { dxTextSell.Dispose(); dxTextSell = null; }
            if (dxTextFormat != null) { dxTextFormat.Dispose(); dxTextFormat = null; }
        }

        private static Brush MakeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        #region Properties

        // ===== Parameters =====
        [Range(0, 365)]
        [Display(Name = "Days To Calculate", Order = 0, GroupName = "Parameters",
            Description = "Only the last N trading sessions are calculated and drawn. 0 = all loaded days.")]
        public int DaysToCalculate { get; set; }

        [Display(Name = "Show Quick Bar", Order = 2, GroupName = "Parameters",
            Description = "Toggle buttons at the bottom right of the chart window (VP = volume profile on / off).")]
        public bool ShowQuickBar { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Ticks Per Row", Order = 1, GroupName = "Parameters",
            Description = "Price ticks grouped in one row. 1 = one row per tick, 2 = every row is 2 ticks high, and so on. Delta and value area use the grouped rows.")]
        public int TicksPerRow { get; set; }

        // ===== Profile =====
        [XmlIgnore]
        [Display(Name = "Positive Delta Color", Order = 1, GroupName = "Profile")]
        public Brush PositiveColor { get; set; }

        [Browsable(false)]
        public string PositiveColorSerialize
        {
            get { return Serialize.BrushToString(PositiveColor); }
            set { PositiveColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Negative Delta Color", Order = 2, GroupName = "Profile")]
        public Brush NegativeColor { get; set; }

        [Browsable(false)]
        public string NegativeColorSerialize
        {
            get { return Serialize.BrushToString(NegativeColor); }
            set { NegativeColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Neutral Color", Order = 3, GroupName = "Profile", Description = "Color of a row where buyers and sellers are balanced.")]
        public Brush NeutralColor { get; set; }

        [Browsable(false)]
        public string NeutralColorSerialize
        {
            get { return Serialize.BrushToString(NeutralColor); }
            set { NeutralColor = Serialize.StringToBrush(value); }
        }

        [Range(0, 99)]
        [Display(Name = "Neutral Below (%)", Order = 12, GroupName = "Profile",
            Description = "Rows with |delta| below this % of the biggest |delta| are drawn in pure neutral color (or at Min Opacity when Use Neutral Color is off). Must be lower than Full Color At.")]
        public int NeutralBelow { get; set; }

        [Range(1, 100)]
        [Display(Name = "Full Color At (%)", Order = 4, GroupName = "Profile",
            Description = "|delta| (as % of the biggest |delta| of the bar, or of the visible area) at which a row reaches the full buy / sell color. Lower = more colorful, higher = more neutral.")]
        public int FullColorAt { get; set; }

        [Display(Name = "Color By Visible Area", Order = 6, GroupName = "Profile",
            Description = "On: color intensity is compared with the biggest |delta| of all visible bars. Off: compared with the biggest |delta| of the same bar. Row length is always per bar.")]
        public bool ColorByVisibleArea { get; set; }

        [Display(Name = "Use Neutral Color", Order = 9, GroupName = "Profile",
            Description = "On: small deltas blend toward the neutral color. Off: only the buy / sell colors are used, and the delta size is shown by the opacity.")]
        public bool UseNeutralColor { get; set; }

        [Range(0, 100)]
        [Display(Name = "Min Opacity (%)", Order = 10, GroupName = "Profile",
            Description = "Used when 'Use Neutral Color' is off: opacity of the smallest deltas. The biggest delta is drawn at full opacity.")]
        public int MinOpacity { get; set; }

        [Display(Name = "Show Level Borders", Order = 7, GroupName = "Profile", Description = "1 px border around every delta bar.")]
        public bool ShowLevelBorders { get; set; }

        [XmlIgnore]
        [Display(Name = "Level Border Color", Order = 8, GroupName = "Profile")]
        public Brush LevelBorderColor { get; set; }

        [Browsable(false)]
        public string LevelBorderColorSerialize
        {
            get { return Serialize.BrushToString(LevelBorderColor); }
            set { LevelBorderColor = Serialize.StringToBrush(value); }
        }

        [Range(5, 100)]
        [Display(Name = "Profile Opacity (%)", Order = 5, GroupName = "Profile")]
        public int ProfileOpacity { get; set; }

        // ===== Candle =====
        [Display(Name = "Hide Chart Candles", Order = 0, GroupName = "Candle",
            Description = "Makes the chart's own candles transparent while the indicator is on the chart (restored when it is removed).")]
        public bool HideChartCandles { get; set; }

        [Range(1, 50)]
        [Display(Name = "Candle Width (px)", Order = 1, GroupName = "Candle", Description = "Never more than 40% of the bar slot.")]
        public int CandleWidth { get; set; }

        [XmlIgnore]
        [Display(Name = "Candle Up Color", Order = 2, GroupName = "Candle")]
        public Brush CandleUpColor { get; set; }

        [Browsable(false)]
        public string CandleUpColorSerialize
        {
            get { return Serialize.BrushToString(CandleUpColor); }
            set { CandleUpColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Candle Down Color", Order = 3, GroupName = "Candle")]
        public Brush CandleDownColor { get; set; }

        [Browsable(false)]
        public string CandleDownColorSerialize
        {
            get { return Serialize.BrushToString(CandleDownColor); }
            set { CandleDownColor = Serialize.StringToBrush(value); }
        }

        [Range(0, 50)]
        [Display(Name = "Gap Between Bars (px)", Order = 4, GroupName = "Candle",
            Description = "Empty space between the end of a profile and the next candle.")]
        public int SlotGap { get; set; }

        // ===== Value Area =====
        [Range(10, 100)]
        [Display(Name = "Value Area (%)", Order = 0, GroupName = "Value Area",
            Description = "Share of the bar volume inside the value area. Always calculated from 1-tick volume (not delta, not grouped rows), so lines, highlight, POC and volume profile colors all match.")]
        public int ValueAreaPercent { get; set; }

        [Display(Name = "Show Value Area", Order = 1, GroupName = "Value Area", Description = "Draws the VAH and VAL lines of every bar.")]
        public bool ShowValueArea { get; set; }

        [Display(Name = "Extend Over Volume Profile", Order = 7, GroupName = "Value Area",
            Description = "VAH / VAL lines and the value area highlight continue over the volume profile, to the end of the bar slot.")]
        public bool ExtendVaOverVp { get; set; }

        [Display(Name = "VAH Line", Order = 2, GroupName = "Value Area")]
        public Stroke ValueAreaHighStroke { get; set; }

        [Display(Name = "VAL Line", Order = 3, GroupName = "Value Area")]
        public Stroke ValueAreaLowStroke { get; set; }

        [Display(Name = "Highlight Value Area", Order = 4, GroupName = "Value Area", Description = "Colors the background of the value area of every bar.")]
        public bool HighlightValueArea { get; set; }

        [XmlIgnore]
        [Display(Name = "Highlight Color", Order = 5, GroupName = "Value Area")]
        public Brush ValueAreaColor { get; set; }

        [Browsable(false)]
        public string ValueAreaColorSerialize
        {
            get { return Serialize.BrushToString(ValueAreaColor); }
            set { ValueAreaColor = Serialize.StringToBrush(value); }
        }

        [Range(0, 100)]
        [Display(Name = "Highlight Opacity (%)", Order = 6, GroupName = "Value Area")]
        public int ValueAreaOpacity { get; set; }

        // ===== Volume Profile =====
        [Display(Name = "Show Volume Profile", Order = 0, GroupName = "Volume Profile",
            Description = "Volume profile on the right of every bar: [candle + delta profile][volume profile].")]
        public bool ShowVolumeProfile { get; set; }

        [Range(1, 1000)]
        [Display(Name = "VP Ticks Per Row", Order = 1, GroupName = "Volume Profile",
            Description = "Price ticks grouped in one volume profile row (independent of the delta profile).")]
        public int VolumeProfileTicksPerRow { get; set; }

        [Range(10, 300)]
        [Display(Name = "VP Width (%)", Order = 2, GroupName = "Volume Profile",
            Description = "Width of the volume profile as % of the candle + delta profile width. 75 = three quarters.")]
        public int VolumeProfileWidth { get; set; }

        [XmlIgnore]
        [Display(Name = "VP Value Area Color", Order = 3, GroupName = "Volume Profile")]
        public Brush VolumeProfileVaColor { get; set; }

        [Browsable(false)]
        public string VolumeProfileVaColorSerialize
        {
            get { return Serialize.BrushToString(VolumeProfileVaColor); }
            set { VolumeProfileVaColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "VP Outside VA Color", Order = 4, GroupName = "Volume Profile")]
        public Brush VolumeProfileOutsideColor { get; set; }

        [Browsable(false)]
        public string VolumeProfileOutsideColorSerialize
        {
            get { return Serialize.BrushToString(VolumeProfileOutsideColor); }
            set { VolumeProfileOutsideColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "VP POC Color", Order = 5, GroupName = "Volume Profile")]
        public Brush VolumeProfilePocColor { get; set; }

        [Browsable(false)]
        public string VolumeProfilePocColorSerialize
        {
            get { return Serialize.BrushToString(VolumeProfilePocColor); }
            set { VolumeProfilePocColor = Serialize.StringToBrush(value); }
        }

        // ===== Delta Map Candles =====
        [Display(Name = "Use Delta Map Colors", Order = 0, GroupName = "Delta Map Candles",
            Description = "On: the candle is colored by buyer / seller dominance (like the DeltaMap indicator). Off: candle up / down colors.")]
        public bool UseDeltaMapCandles { get; set; }

        [Display(Name = "Source", Order = 1, GroupName = "Delta Map Candles",
            Description = "BarDelta = raw delta per bar. EmaDelta = EMA of the bar delta. CumulativeChange = sum of the last N bar deltas.")]
        public DeltaFootprintMapSource MapSource { get; set; }

        [Range(1, 500)]
        [Display(Name = "Period", Order = 2, GroupName = "Delta Map Candles",
            Description = "Smoothing bars (EmaDelta / CumulativeChange). Higher = longer color runs, lower = faster flips.")]
        public int MapPeriod { get; set; }

        [Range(2, 1000)]
        [Display(Name = "Lookback (Intensity)", Order = 3, GroupName = "Delta Map Candles",
            Description = "Previous bars used to judge how strong the current dominance is.")]
        public int MapLookback { get; set; }

        [Range(0.1, 20)]
        [Display(Name = "Brightest At (x avg)", Order = 4, GroupName = "Delta Map Candles",
            Description = "A candle reaches the strong shade when |dominance| >= this multiple of the average |dominance|. Lower = more bright candles.")]
        public double MapFullAtMultiple { get; set; }

        [XmlIgnore]
        [Display(Name = "Bull Weak", Order = 5, GroupName = "Delta Map Candles")]
        public Brush MapBullWeak { get; set; }

        [Browsable(false)]
        public string MapBullWeakSerialize
        {
            get { return Serialize.BrushToString(MapBullWeak); }
            set { MapBullWeak = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Bull Strong", Order = 6, GroupName = "Delta Map Candles")]
        public Brush MapBullStrong { get; set; }

        [Browsable(false)]
        public string MapBullStrongSerialize
        {
            get { return Serialize.BrushToString(MapBullStrong); }
            set { MapBullStrong = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Bear Weak", Order = 7, GroupName = "Delta Map Candles")]
        public Brush MapBearWeak { get; set; }

        [Browsable(false)]
        public string MapBearWeakSerialize
        {
            get { return Serialize.BrushToString(MapBearWeak); }
            set { MapBearWeak = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Bear Strong", Order = 8, GroupName = "Delta Map Candles")]
        public Brush MapBearStrong { get; set; }

        [Browsable(false)]
        public string MapBearStrongSerialize
        {
            get { return Serialize.BrushToString(MapBearStrong); }
            set { MapBearStrong = Serialize.StringToBrush(value); }
        }

        // ===== Stacked Imbalance =====
        [Display(Name = "Show Stacked Imbalance", Order = 0, GroupName = "Stacked Imbalance",
            Description = "Faded buy / sell zone where diagonal imbalances are stacked. Calculated on bid x ask rows of Imbalance Ticks Per Row (default 1 tick).")]
        public bool ShowStackedImbalance { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Imbalance Ticks Per Row", Order = 12, GroupName = "Stacked Imbalance",
            Description = "Ticks grouped in one row for the imbalance calculation (independent of the delta and volume profiles). 1 = single ticks. Stack Rows and Max Gap Rows count these rows.")]
        public int ImbalanceTicksPerRow { get; set; }

        [Range(1.1, 100)]
        [Display(Name = "Imbalance Ratio (x)", Order = 1, GroupName = "Stacked Imbalance",
            Description = "Buy imbalance: ask at a price >= ratio x bid one tick below. Sell imbalance: bid at a price >= ratio x ask one tick above. E.g. 3 or 4.")]
        public double ImbalanceRatio { get; set; }

        [Range(2, 100)]
        [Display(Name = "Stack Rows", Order = 2, GroupName = "Stacked Imbalance",
            Description = "Minimum stack length in ticks, from the first to the last imbalance (gap rows included).")]
        public int StackRows { get; set; }

        [Range(0, 10)]
        [Display(Name = "Max Gap Rows", Order = 3, GroupName = "Stacked Imbalance",
            Description = "Non-imbalance ticks allowed between two imbalances of the same stack. 1 = imbalance, no imbalance, imbalance counts as 3 rows. 0 = strictly consecutive.")]
        public int MaxGapRows { get; set; }

        [Range(1, 100)]
        [Display(Name = "Zone Opacity (%)", Order = 4, GroupName = "Stacked Imbalance")]
        public int StackOpacity { get; set; }

        [Display(Name = "Extend Until Touch", Order = 5, GroupName = "Stacked Imbalance",
            Description = "The zone continues to the right until price comes back into it after having left it (a bar completely above or below the zone). Ends at the candle of the bar that comes back. Untested zones extend to the right edge of the chart.")]
        public bool ExtendUntilTouch { get; set; }

        [Range(0, double.MaxValue)]
        [Display(Name = "Min Imbalance Volume", Order = 6, GroupName = "Stacked Imbalance",
            Description = "The dominant side must have at least this volume. E.g. 10: a 9 vs 2 does not count. 0 = off.")]
        public double MinImbalanceVolume { get; set; }

        [XmlIgnore]
        [Display(Name = "Buy Zone Color", Order = 7, GroupName = "Stacked Imbalance")]
        public Brush BuyZoneColor { get; set; }

        [Browsable(false)]
        public string BuyZoneColorSerialize
        {
            get { return Serialize.BrushToString(BuyZoneColor); }
            set { BuyZoneColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Sell Zone Color", Order = 8, GroupName = "Stacked Imbalance")]
        public Brush SellZoneColor { get; set; }

        [Browsable(false)]
        public string SellZoneColorSerialize
        {
            get { return Serialize.BrushToString(SellZoneColor); }
            set { SellZoneColor = Serialize.StringToBrush(value); }
        }

        [Display(Name = "Show Imbalance Digits", Order = 9, GroupName = "Stacked Imbalance",
            Description = "'dominant x opposite' (e.g. 10 x 3) on every imbalanced tick: at the start of the zone and, for untested zones, next to the last bar. Shown only when zoomed in enough.")]
        public bool ShowZoneLabels { get; set; }

        [Range(6, 40)]
        [Display(Name = "Digits Text Size", Order = 10, GroupName = "Stacked Imbalance")]
        public int ZoneLabelSize { get; set; }

        // ===== POC =====
        [Display(Name = "Show POC", Order = 0, GroupName = "POC",
            Description = "Border around the row with the highest volume of every bar (volume, not delta).")]
        public bool ShowPoc { get; set; }

        [Display(Name = "POC Border", Order = 1, GroupName = "POC")]
        public Stroke PocStroke { get; set; }

        // ===== Values =====
        [Display(Name = "Show Values", Order = 0, GroupName = "Values",
            Description = "Number in every row. Shown only when the row is big enough (zoom in).")]
        public bool ShowValues { get; set; }

        [Display(Name = "Value Type", Order = 1, GroupName = "Values",
            Description = "Delta = ask - bid. Volume = ask + bid. BidAsk = bid x ask.")]
        public DeltaFootprintValueType RowValueType { get; set; }

        [XmlIgnore]
        [Display(Name = "Buy Text Color", Order = 2, GroupName = "Values", Description = "Text of rows with positive delta.")]
        public Brush BuyTextColor { get; set; }

        [Browsable(false)]
        public string BuyTextColorSerialize
        {
            get { return Serialize.BrushToString(BuyTextColor); }
            set { BuyTextColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Sell Text Color", Order = 3, GroupName = "Values", Description = "Text of rows with negative delta.")]
        public Brush SellTextColor { get; set; }

        [Browsable(false)]
        public string SellTextColorSerialize
        {
            get { return Serialize.BrushToString(SellTextColor); }
            set { SellTextColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Neutral Text Color", Order = 4, GroupName = "Values", Description = "Text of rows with delta = 0.")]
        public Brush TextColor { get; set; }

        [Browsable(false)]
        public string TextColorSerialize
        {
            get { return Serialize.BrushToString(TextColor); }
            set { TextColor = Serialize.StringToBrush(value); }
        }

        [Range(6, 40)]
        [Display(Name = "Text Size", Order = 5, GroupName = "Values")]
        public int TextSize { get; set; }

        [Display(Name = "Show Total Delta", Order = 7, GroupName = "Values",
            Description = "Total delta of the bar above its high, in the positive / negative delta color.")]
        public bool ShowTotalDelta { get; set; }

        [Display(Name = "Show Total Volume", Order = 8, GroupName = "Values",
            Description = "Total volume of the bar below its low, in the neutral text color.")]
        public bool ShowTotalVolume { get; set; }

        [Range(6, 40)]
        [Display(Name = "Total Delta Text Size", Order = 9, GroupName = "Values")]
        public int TotalDeltaTextSize { get; set; }

        [Range(6, 40)]
        [Display(Name = "Total Volume Text Size", Order = 10, GroupName = "Values")]
        public int TotalVolumeTextSize { get; set; }

        [Range(0, 100)]
        [Display(Name = "Totals Padding (px)", Order = 11, GroupName = "Values",
            Description = "Vertical space between the bar high and the total delta, and between the bar low and the total volume.")]
        public int TotalsPadding { get; set; }

        [Display(Name = "Text Bold", Order = 6, GroupName = "Values")]
        public bool TextBold { get; set; }

        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.DeltaFootprint[] cacheDeltaFootprint;
		public giuli13.DeltaFootprint DeltaFootprint()
		{
			return DeltaFootprint(Input);
		}

		public giuli13.DeltaFootprint DeltaFootprint(ISeries<double> input)
		{
			if (cacheDeltaFootprint != null)
				for (int idx = 0; idx < cacheDeltaFootprint.Length; idx++)
					if (cacheDeltaFootprint[idx] != null &&  cacheDeltaFootprint[idx].EqualsInput(input))
						return cacheDeltaFootprint[idx];
			return CacheIndicator<giuli13.DeltaFootprint>(new giuli13.DeltaFootprint(), input, ref cacheDeltaFootprint);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.DeltaFootprint DeltaFootprint()
		{
			return indicator.DeltaFootprint(Input);
		}

		public Indicators.giuli13.DeltaFootprint DeltaFootprint(ISeries<double> input )
		{
			return indicator.DeltaFootprint(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.DeltaFootprint DeltaFootprint()
		{
			return indicator.DeltaFootprint(Input);
		}

		public Indicators.giuli13.DeltaFootprint DeltaFootprint(ISeries<double> input )
		{
			return indicator.DeltaFootprint(input);
		}
	}
}

#endregion
