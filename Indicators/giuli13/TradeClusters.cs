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
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
using NinjaTrader.NinjaScript.Indicators.giuli13;
#endregion

// Trade Clusters - an aggregating trade detector drawn over the price (made for 1-second bid / ask charts).
// Every trade is classified with the bid / ask attached to it, then drawn according to the Aggregation mode:
//   ConsistentBidAsk = like the NinjaTrader Trade Detector: buys and sells together while bid and ask do not
//                      change, colored by the side with more volume (mixed bubbles split buy / sell)
//   RawPrints        = like Time & Sales: one bubble per print, nothing merged
// Min Bubble Size hides bubbles below that volume in both modes.
//   Bubble Y     = VWAP (or first / last price) of the bubble
//   Bubble X     = time of the bubble, spread inside its 1-second bar by milliseconds
//   Bubble size  = volume compared to a reference: visible area, last N minutes, or a fixed size
//   Bubble color = side + grade (3 shades per side, or 1 single color per side), relative to the same reference or exact sizes
// Bid / Ask lines (plots): the bid and ask at the close of each bar. History comes from the bid / ask stamped on
// every historical trade (no separate Bid / Ask series needed), realtime from the live quote stream.
// Apply it to a 1-second LAST series (it can be made transparent): its history always loads.

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public enum TradeClustersMode
    {
        ConsistentBidAsk = 0,   // like the NinjaTrader Trade Detector: all trades while bid and ask do not change
        RawPrints = 1           // like Time & Sales: one bubble per print
    }

    public enum TradeClustersSizeRef
    {
        VisibleArea = 0,    // reference = bubbles visible on screen
        Lookback = 1,       // reference = bubbles of the last N minutes (up to the right edge of the chart)
        FixedSize = 2       // reference = a size you type
    }

    public enum TradeClustersScale
    {
        Linear = 0,         // diameter proportional to volume
        Area = 1            // area proportional to volume
    }

    public enum TradeClustersGradeCount
    {
        One = 1,        // one color per side
        Three = 3       // small / medium / big shades per side
    }

    public enum TradeClustersGradeMode
    {
        RelativePercent = 0,    // grade thresholds in % of the reference size
        ExactSize = 1           // grade thresholds in contracts
    }

    public enum TradeClustersTimePos
    {
        Start = 0,
        VolumeWeighted = 1,
        End = 2
    }

    public enum TradeClustersPricePos
    {
        Vwap = 0,
        First = 1,
        Last = 2
    }

    public class TradeClusters : Indicator
    {
        private class Cluster
        {
            public DateTime Start;      // first print
            public DateTime End;        // last print
            public double SumMsVol;     // sum of (ms from Start * volume): volume weighted time
            public double SumPV;        // sum of price * volume: VWAP
            public double Volume;
            public double First, Last;
            public int Side;            // 1 = buy, -1 = sell
            public int Trades;          // trades merged
            public double BuyVol, SellVol;
            public double Bid, Ask;     // ConsistentBidAsk: the quote this bubble belongs to
        }

        // copy of a visible cluster, taken under the lock
        private struct Snap
        {
            public DateTime T;
            public double Price, Size;
            public int Side;
            public double SellFrac;     // share of sell volume in a mixed bubble, -1 = one side only
        }

        private struct Vis
        {
            public float X, Y, R;
            public int Ci;
            public double Size;
            public double SellFrac;
            public DateTime T;          // tooltip
            public double Price;        // tooltip
        }

        private readonly object sync = new object();
        private List<Cluster> clusters;
        private int openMixed = -1;                  // ConsistentBidAsk: open bubble (both sides)
        private double lastPrice;
        private int lastSide = 1;
        private double histBid, histAsk;     // last bid / ask seen on the historical ticks
        private double liveBid, liveAsk;     // last bid / ask from the realtime quote stream
        private DateTime calcStart = DateTime.MinValue;
        private double tickSize = 0.25;
        private TimeSpan barSpan = TimeSpan.Zero;

        // render (UI thread only)
        private readonly List<Snap> snaps = new List<Snap>();
        private readonly List<double> refSizes = new List<double>();
        private readonly List<Vis> vis = new List<Vis>();
        private readonly SharpDX.Direct2D1.Brush[] dxFill = new SharpDX.Direct2D1.Brush[8];   // 0-3 buy, 4-7 sell (grades 1-3 use slots 0-2 / 4-6)
        private readonly bool[] darkLabel = new bool[8];
        private SharpDX.Direct2D1.Brush dxBorder, dxTextDark, dxTextLight;
        private SharpDX.DirectWrite.TextFormat textFormat;
        private SharpDX.DirectWrite.TextFormat warnFormat;
        private SharpDX.DirectWrite.TextFormat tipFormat;

        // tooltip: mouse position in render pixels (-1 = mouse not on the chart)
        private float hoverX = -1, hoverY = -1;
        private bool mouseHooked;
        private string seriesWarning;        // null = the indicator is on a 1-second Last series

        private const string WarnBidAskText = "TradeClusters: this is a Bid / Ask series. NinjaTrader no longer provides history for Bid / Ask series, so bubbles and lines only show where data was recorded. Make a 1-second Last series the chart's main series, set its colors to transparent, and apply TradeClusters to it (it draws its own Bid / Ask lines).";
        private const string WarnPeriodText = "TradeClusters: made for a 1-second Last series. Make a 1-second Last series the chart's main series, set its colors to transparent, and apply TradeClusters to it. (Turn off 'Series Warning' in 7. Data to keep this series.)";

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "TradeClusters";
                Description = "Trade Clusters: aggregating trade detector. Consecutive trades of the same side are merged into one bubble (by trade count, time window or price), sized and colored against a reference you choose.";
                Calculate = Calculate.OnEachTick;
                IsOverlay = true;
                // the Bid / Ask lines drive the auto scale ("F" on the price axis): the transparent Last series
                // underneath may give the scale nothing to fit, and the scale would jump to 0
                IsAutoScale = true;
                DisplayInDataBox = false;
                PaintPriceMarkers = false;
                DrawOnPricePanel = true;
                IsSuspendedWhileInactive = false;
                BarsRequiredToPlot = 0;

                // 1. Aggregation
                Aggregation = TradeClustersMode.ConsistentBidAsk;
                MinBubbleSize = 3;

                // 2. Bubble size
                SizeReference = TradeClustersSizeRef.VisibleArea;
                LookbackMinutes = 15;
                FixedSize = 100;
                ReferencePercentile = 100;
                SizeCurve = 1.5;
                MinDiameter = 3;
                MaxDiameter = 70;
                Scale = TradeClustersScale.Linear;

                // 3. Grades
                GradeCount = TradeClustersGradeCount.Three;
                GradeMode = TradeClustersGradeMode.RelativePercent;
                Grade2At = 25;
                Grade3At = 60;

                // 4. Position
                TimePosition = TradeClustersTimePos.VolumeWeighted;
                PricePosition = TradeClustersPricePos.Last;
                SpreadInsideBar = true;

                // 5. Colors (three grades: small -> big; single: one color per side)
                Buy2 = MakeBrush("#FF326598");
                Buy3 = MakeBrush("#FF4388CB");
                Buy4 = MakeBrush("#FF54AAFF");
                Sell2 = MakeBrush("#FF963527");
                Sell3 = MakeBrush("#FFCB4734");
                Sell4 = MakeBrush("#FFFF5941");
                BuyOne = MakeBrush("#FF1B88F4");
                SellOne = MakeBrush("#FFF02102");
                BubbleOpacity = 70;
                ShowSideSplit = true;
                BorderWidth = 1;
                BorderColor = MakeBrush("#FF000000");
                BorderOpacity = 35;

                // 6. Labels
                ShowSizeLabel = true;
                LabelMinDiameter = 4;
                LabelFontSize = 15;

                // 7. Data
                DaysToCalculate = 1;

                // 8. Tooltip
                ShowTooltip = true;
                TipTime = true;
                TipPrice = true;
                TipSize = true;
                TipFontSize = 13;

                // 9. Time Separators
                ShowSeparators = true;
                SeparatorSeconds = 60;
                SeparatorStroke = new Stroke(Brushes.Gray, DashStyleHelper.Dash, 2);
                ShowSeriesWarning = true;

                // Bid / Ask lines (change color, width, style or hide them in the Plots section)
                AddPlot(new Stroke(MakeBrush("#FF97D5FF"), 2), PlotStyle.Line, "Bid");
                AddPlot(new Stroke(MakeBrush("#FFFF9E90"), 2), PlotStyle.Line, "Ask");
            }
            else if (State == State.Configure)
            {
                // trades only: a plain AddDataSeries(Tick, 1) would copy the primary's market data type (Bid / Ask on your chart)
                AddDataSeries(new BarsPeriod { BarsPeriodType = BarsPeriodType.Tick, Value = 1, MarketDataType = MarketDataType.Last });
            }
            else if (State == State.DataLoaded)
            {
                lock (sync)
                {
                    clusters = new List<Cluster>();
                    openMixed = -1;
                }
                lastPrice = 0;
                lastSide = 1;
                histBid = histAsk = liveBid = liveAsk = 0;

                if (Instrument != null && Instrument.MasterInstrument.TickSize > 0)
                    tickSize = Instrument.MasterInstrument.TickSize;

                // the series the indicator is applied to: a Bid / Ask series is always flagged (no history),
                // another Last series only while 'Series Warning' is on
                seriesWarning = null;
                if (BarsPeriod.MarketDataType != MarketDataType.Last)
                    seriesWarning = WarnBidAskText;
                else if (ShowSeriesWarning && !(BarsPeriod.BarsPeriodType == BarsPeriodType.Second && BarsPeriod.Value == 1))
                    seriesWarning = WarnPeriodText;

                barSpan = BarsPeriod.BarsPeriodType == BarsPeriodType.Second ? TimeSpan.FromSeconds(BarsPeriod.Value)
                        : BarsPeriod.BarsPeriodType == BarsPeriodType.Minute ? TimeSpan.FromMinutes(BarsPeriod.Value)
                        : TimeSpan.Zero;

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
            else if (State == State.Historical)
            {
                if (ChartControl != null && !mouseHooked)
                {
                    mouseHooked = true;
                    ChartControl.Dispatcher.InvokeAsync(() =>
                    {
                        ChartControl.MouseMove += OnChartMouseMove;
                        ChartControl.MouseLeave += OnChartMouseLeave;
                    });
                }
            }
            else if (State == State.Terminated)
            {
                if (ChartControl != null && mouseHooked)
                {
                    mouseHooked = false;
                    ChartControl.Dispatcher.InvokeAsync(() =>
                    {
                        ChartControl.MouseMove -= OnChartMouseMove;
                        ChartControl.MouseLeave -= OnChartMouseLeave;
                    });
                }
                if (tipFormat != null)
                {
                    tipFormat.Dispose();
                    tipFormat = null;
                }
                DisposeDx();
                if (textFormat != null)
                {
                    textFormat.Dispose();
                    textFormat = null;
                }
                if (warnFormat != null)
                {
                    warnFormat.Dispose();
                    warnFormat = null;
                }
            }
        }

        public override string DisplayName
        {
            get
            {
                string mode = Aggregation == TradeClustersMode.ConsistentBidAsk ? "bid/ask"
                            : "prints";
                return "Trade Clusters (" + mode + ")";
            }
        }

        // =====================================================================
        //  DATA
        // =====================================================================
        protected override void OnBarUpdate()
        {
            if (BarsInProgress == 0)
            {
                // a new / updated primary bar starts from the last known quote;
                // historical ticks stamped exactly at this bar's close are processed after it and refine it
                if (State == State.Realtime)
                    SetBidAsk(liveBid, liveAsk);
                else
                    SetBidAsk(histBid, histAsk);
                return;
            }

            // historical trades from the 1-tick series; realtime trades come from OnMarketData
            if (BarsInProgress != 1 || State == State.Realtime || CurrentBars[1] < 0)
                return;

            DateTime t = Times[1][0];
            double ask = BarsArray[1].GetAsk(CurrentBars[1]);
            double bid = BarsArray[1].GetBid(CurrentBars[1]);

            // bid / ask line: every tick moves the quote; it is written on the current primary bar only
            // when the tick belongs to it (primary bars are stamped with their close time)
            if (ask > 0 && bid > 0 && ask > bid)
            {
                histAsk = ask;
                histBid = bid;
                liveAsk = ask;      // seed for the realtime switch
                liveBid = bid;
                if (CurrentBars[0] >= 0 && t <= Times[0][0])
                    SetBidAsk(bid, ask);
            }

            if (t <= calcStart)
                return;

            double vol = Volumes[1][0];
            if (vol <= 0)
                return;

            double price = Closes[1][0];
            int side = ClassifySide(price, ask, bid);
            AddTrade(t, price, vol, side, bid, ask);
        }

        // call from OnBarUpdate only: writes the bid / ask of the current primary bar
        private void SetBidAsk(double bid, double ask)
        {
            if (CurrentBars[0] < 0 || bid <= 0 || ask <= 0)
                return;
            Values[0][0] = bid;
            Values[1][0] = ask;
        }

        // realtime: quotes for the bid / ask lines, trades classified with the bid / ask attached to each trade
        protected override void OnMarketData(MarketDataEventArgs e)
        {
            if (State != State.Realtime || BarsInProgress != 0)
                return;

            if (e.MarketDataType == MarketDataType.Bid)
            {
                liveBid = e.Price;
                return;
            }
            if (e.MarketDataType == MarketDataType.Ask)
            {
                liveAsk = e.Price;
                return;
            }
            if (e.MarketDataType != MarketDataType.Last)
                return;
            if (e.Time <= calcStart || e.Volume <= 0)
                return;

            int side = ClassifySide(e.Price, e.Ask, e.Bid);
            AddTrade(e.Time, e.Price, e.Volume, side, e.Bid, e.Ask);
        }

        private void AddTrade(DateTime t, double price, double vol, int side, double bid, double ask)
        {
            lastPrice = price;
            lastSide = side;

            lock (sync)
            {
                if (clusters == null)
                    return;

                if (Aggregation == TradeClustersMode.ConsistentBidAsk)
                {
                    AddConsistentBidAsk(t, price, vol, side, bid, ask);
                    return;
                }

                // RawPrints: one bubble per print (added in time order, so the list stays sorted by Start)
                clusters.Add(new Cluster
                {
                    Start = t,
                    End = t,
                    SumMsVol = 0,
                    SumPV = price * vol,
                    Volume = vol,
                    First = price,
                    Last = price,
                    Side = side,
                    Trades = 1
                });
            }
        }

        // call inside lock. Like the NinjaTrader Trade Detector (Consistent bid/ask): buys AND sells accumulate
        // in one bubble as long as the bid and the ask stay the same; a quote change starts a new bubble.
        // The bubble takes the side with more volume.
        private void AddConsistentBidAsk(DateTime t, double price, double vol, int side, double bid, double ask)
        {
            Cluster m = openMixed >= 0 && openMixed < clusters.Count ? clusters[openMixed] : null;
            bool validQuote = bid > 0 && ask > 0 && ask > bid;

            bool join = m != null && validQuote && t >= m.Start
                && Math.Abs(bid - m.Bid) < tickSize / 2
                && Math.Abs(ask - m.Ask) < tickSize / 2;

            if (join)
            {
                m.SumMsVol += (t - m.Start).TotalMilliseconds * vol;
                m.SumPV += price * vol;
                m.Volume += vol;
                m.Last = price;
                m.End = t;
                m.Trades++;
            }
            else
            {
                m = new Cluster
                {
                    Start = t,
                    End = t,
                    SumMsVol = 0,
                    SumPV = price * vol,
                    Volume = vol,
                    First = price,
                    Last = price,
                    Trades = 1,
                    Bid = bid,
                    Ask = ask
                };
                clusters.Add(m);
                openMixed = clusters.Count - 1;
            }

            if (side > 0) m.BuyVol += vol;
            else m.SellVol += vol;
            m.Side = m.BuyVol >= m.SellVol ? 1 : -1;
        }

        // aggressor side: at / above ask = buy, at / below bid = sell, otherwise tick rule (same as DeltaMap)
        private int ClassifySide(double price, double ask, double bid)
        {
            int tickRule = lastPrice == 0 ? lastSide
                : price > lastPrice ? 1
                : price < lastPrice ? -1
                : lastSide;

            if (ask > 0 && bid > 0 && ask > bid)
            {
                if (price >= ask) return 1;
                if (price <= bid) return -1;
            }
            return tickRule;
        }

        // call inside lock: first cluster with Start > t
        private int FirstAfter(DateTime t)
        {
            int lo = 0, hi = clusters.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (clusters[mid].Start > t) hi = mid;
                else lo = mid + 1;
            }
            return lo;
        }

        private DateTime TimeOf(Cluster c)
        {
            switch (TimePosition)
            {
                case TradeClustersTimePos.Start: return c.Start;
                case TradeClustersTimePos.End: return c.End;
                default: return c.Volume > 0 ? c.Start.AddMilliseconds(c.SumMsVol / c.Volume) : c.Start;
            }
        }

        private double PriceOf(Cluster c)
        {
            switch (PricePosition)
            {
                case TradeClustersPricePos.First: return c.First;
                case TradeClustersPricePos.Last: return c.Last;
                default: return c.Volume > 0 ? c.SumPV / c.Volume : c.Last;
            }
        }

        // =====================================================================
        //  RENDER
        // =====================================================================
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            // bid / ask lines first, bubbles on top, warning above everything
            base.OnRender(chartControl, chartScale);
            if (ShowSeparators && RenderTarget != null && ChartPanel != null && ChartBars != null)
                DrawSeparators(chartControl);
            vis.Clear();
            RenderBubbles(chartControl, chartScale);

            if (seriesWarning != null && RenderTarget != null && ChartPanel != null)
                DrawWarning(seriesWarning, 100f);

            if (ShowTooltip && hoverX >= 0 && RenderTarget != null && ChartPanel != null)
                DrawTooltip();
        }

        // =====================================================================
        //  TOOLTIP
        // =====================================================================
        private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!ShowTooltip || ChartControl == null || ChartPanel == null)
                return;
            System.Windows.Point p = e.GetPosition(ChartPanel as System.Windows.IInputElement);
            hoverX = (float)ChartingExtensions.ConvertToHorizontalPixels(p.X, ChartControl.PresentationSource);
            hoverY = (float)ChartingExtensions.ConvertToVerticalPixels(p.Y, ChartControl.PresentationSource);
            ForceRefresh();
        }

        private void OnChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            hoverX = hoverY = -1;
            if (ShowTooltip)
                ForceRefresh();
        }

        // Same look as Tape Bubbles: dark box, thin frame, square corners, 14 px right of the mouse.
        // Rows: time (dim), price, size (in the side color).
        private void DrawTooltip()
        {
            // the bubble under the mouse: the last one drawn is on top
            int hit = -1;
            for (int i = vis.Count - 1; i >= 0; i--)
            {
                Vis v = vis[i];
                float dx = hoverX - v.X, dy = hoverY - v.Y;
                float rr = Math.Max(v.R + 2, 5);
                if (dx * dx + dy * dy <= rr * rr)
                {
                    hit = i;
                    break;
                }
            }
            if (hit < 0)
                return;

            Vis h = vis[hit];
            var rows = new List<string>();
            var rowKind = new List<int>();     // 0 = time, 1 = price, 2 = size

            if (TipTime) { rows.Add(h.T.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)); rowKind.Add(0); }
            if (TipPrice) { rows.Add("Price: " + (Instrument != null ? Instrument.MasterInstrument.FormatPrice(h.Price) : h.Price.ToString(CultureInfo.InvariantCulture))); rowKind.Add(1); }
            if (TipSize)
            {
                string size = "Size: " + FormatSize(h.Size);
                if (h.SellFrac > 0 && h.SellFrac < 1)
                    size += "  (B " + FormatSize(h.Size * (1 - h.SellFrac)) + " / S " + FormatSize(h.Size * h.SellFrac) + ")";
                rows.Add(size);
                rowKind.Add(2);
            }
            if (rows.Count == 0)
                return;

            if (tipFormat == null)
            {
                tipFormat = new SharpDX.DirectWrite.TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", (float)TipFontSize);
                tipFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
            }

            var layouts = new List<SharpDX.DirectWrite.TextLayout>();
            try
            {
                float tw = 0, th = 0;
                foreach (string r in rows)
                {
                    var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, r, tipFormat, 2000f, 200f);
                    layouts.Add(tl);
                    tw = Math.Max(tw, tl.Metrics.Width);
                    th += tl.Metrics.Height;
                }

                float pad = Math.Max(4f, (float)TipFontSize * 0.55f);   // padding grows with the font
                float bw = tw + pad * 2, bh = th + pad * 2;
                float panelL = ChartPanel.X, panelR = ChartPanel.X + ChartPanel.W;
                float panelT = ChartPanel.Y, panelB = ChartPanel.Y + ChartPanel.H;

                float bx = hoverX + 14f;
                if (bx + bw > panelR - 2) bx = hoverX - 14f - bw;
                bx = Math.Max(panelL + 2, Math.Min(bx, panelR - bw - 2));
                float by = Math.Max(panelT + 2, Math.Min(hoverY - bh / 2, panelB - bh - 2));

                bool buy = h.Ci < 4;
                Brush sideBrush = GradeCount == TradeClustersGradeCount.One ? (buy ? BuyOne : SellOne) : (buy ? Buy4 : Sell4);
                Color sideColor = ToColor(sideBrush, buy ? Color.FromRgb(0x54, 0xAA, 0xFF) : Color.FromRgb(0xFF, 0x59, 0x41));

                using (var bg = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(0x19 / 255f, 0x1B / 255f, 0x22 / 255f, 1f)))
                using (var frame = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(0xB0 / 255f, 0xB0 / 255f, 0xB0 / 255f, 0.25f)))
                using (var text = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(0xB0 / 255f, 0xB0 / 255f, 0xB0 / 255f, 1f)))
                using (var dim = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(0xB0 / 255f, 0xB0 / 255f, 0xB0 / 255f, 0.6f)))
                using (var side = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(sideColor.R / 255f, sideColor.G / 255f, sideColor.B / 255f, 1f)))
                {
                    var box = new SharpDX.RectangleF(bx + 0.5f, by + 0.5f, bw, bh);
                    RenderTarget.FillRectangle(box, bg);
                    RenderTarget.DrawRectangle(box, frame, 1f);

                    float ty = by + pad;
                    for (int i = 0; i < layouts.Count; i++)
                    {
                        SharpDX.Direct2D1.Brush b = rowKind[i] == 0 ? dim : rowKind[i] == 2 ? side : text;
                        RenderTarget.DrawTextLayout(new SharpDX.Vector2(bx + pad, ty), layouts[i], b);
                        ty += layouts[i].Metrics.Height;
                    }
                }
            }
            finally
            {
                foreach (var tl in layouts)
                    tl.Dispose();
            }
        }

        private static Color ToColor(Brush b, Color fallback)
        {
            var sc = b as SolidColorBrush;
            return sc != null ? sc.Color : fallback;
        }

        // Warning box centered horizontally, 'top' px from the top of the chart (same look as ImportantLevels)
        private void DrawWarning(string text, float top)
        {
            if (warnFormat == null)
            {
                warnFormat = new SharpDX.DirectWrite.TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", 12f);
                warnFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.Wrap;
            }

            float maxW = Math.Min(Math.Max(50f, ChartPanel.W - 20f), 700f);
            using (var layout = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, text, warnFormat, maxW, 500f))
            using (var bg = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(0f, 0f, 0f, 0.75f)))
            using (var fg = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(1f, 0.2f, 0.361f, 1f)))
            {
                float w = layout.Metrics.Width;
                float h = layout.Metrics.Height;
                float x = ChartPanel.X + (ChartPanel.W - w) / 2f;
                float y = ChartPanel.Y + top;

                RenderTarget.FillRectangle(new SharpDX.RectangleF(x - 8f, y - 4f, w + 16f, h + 8f), bg);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(x, y), layout, fg);
            }
        }

        private void RenderBubbles(ChartControl chartControl, ChartScale chartScale)
        {
            if (clusters == null || ChartBars == null || RenderTarget == null)
                return;

            Bars bars = ChartBars.Bars;
            int fromIdx = ChartBars.FromIndex, toIdx = ChartBars.ToIndex;
            if (bars == null || bars.Count == 0 || toIdx < 0 || toIdx < fromIdx)
                return;

            if (dxFill[0] == null)
                CreateDx();

            // visible time range: (close of the bar before the first visible one, close of the last visible one]
            DateTime tFrom = fromIdx > 0 ? bars.GetTime(fromIdx - 1) : DateTime.MinValue;
            DateTime tTo = toIdx >= bars.Count - 1 ? DateTime.MaxValue : bars.GetTime(toIdx);

            snaps.Clear();
            refSizes.Clear();

            lock (sync)
            {
                int n = clusters.Count;
                if (n == 0)
                    return;

                for (int i = FirstAfter(tFrom); i < n; i++)
                {
                    Cluster c = clusters[i];
                    if (c.Start > tTo) break;
                    if (c.Volume < MinBubbleSize) continue;
                    snaps.Add(new Snap
                    {
                        T = TimeOf(c),
                        Price = PriceOf(c),
                        Size = c.Volume,
                        Side = c.Side,
                        SellFrac = c.BuyVol > 0 && c.SellVol > 0 ? c.SellVol / (c.BuyVol + c.SellVol) : -1
                    });
                    if (SizeReference == TradeClustersSizeRef.VisibleArea)
                        refSizes.Add(c.Volume);
                }

                if (SizeReference == TradeClustersSizeRef.Lookback)
                {
                    DateTime end = tTo == DateTime.MaxValue ? clusters[n - 1].End : tTo;
                    DateTime start = end.AddMinutes(-LookbackMinutes);
                    for (int i = FirstAfter(start); i < n; i++)
                    {
                        Cluster c = clusters[i];
                        if (c.Start > end) break;
                        if (c.Volume >= MinBubbleSize) refSizes.Add(c.Volume);
                    }
                }
            }

            if (snaps.Count == 0)
                return;

            double reference = SizeReference == TradeClustersSizeRef.FixedSize ? FixedSize : Percentile(refSizes, ReferencePercentile);
            if (reference <= 0) reference = 1;

            double minD = Math.Max(2, MinDiameter);
            double maxD = Math.Max(minD, MaxDiameter);

            vis.Clear();
            foreach (Snap s in snaps)
            {
                double k = Math.Min(1.0, s.Size / reference);
                // curve > 1: medium sizes stay closer to the small ones, only the biggest reach the max
                if (SizeCurve != 1.0) k = Math.Pow(k, SizeCurve);
                if (Scale == TradeClustersScale.Area) k = Math.Sqrt(k);
                double d = minD + (maxD - minD) * k;

                int grade = GradeOf(s.Size, reference);
                vis.Add(new Vis
                {
                    X = XOf(chartControl, bars, s.T),
                    Y = chartScale.GetYByValue(s.Price),
                    R = (float)(d / 2),
                    Ci = (s.Side > 0 ? 0 : 4) + grade - 1,
                    SellFrac = s.SellFrac,
                    Size = s.Size,
                    T = s.T,
                    Price = s.Price
                });
            }

            // biggest first: small bubbles stay visible on top of big ones
            vis.Sort((a, b) => b.Size.CompareTo(a.Size));

            if (ShowSizeLabel && textFormat == null)
            {
                textFormat = new SharpDX.DirectWrite.TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Arial",
                    SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, (float)LabelFontSize)
                {
                    TextAlignment = SharpDX.DirectWrite.TextAlignment.Center,
                    ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center,
                    WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap
                };
            }

            SharpDX.Direct2D1.AntialiasMode oldMode = RenderTarget.AntialiasMode;
            RenderTarget.AntialiasMode = SharpDX.Direct2D1.AntialiasMode.PerPrimitive;

            foreach (Vis v in vis)
            {
                var ellipse = new SharpDX.Direct2D1.Ellipse(new SharpDX.Vector2(v.X, v.Y), v.R, v.R);
                if (ShowSideSplit && v.SellFrac > 0 && v.SellFrac < 1)
                {
                    // mixed bubble: buys at the bottom, sells at the top, split height = share of volume
                    int g = v.Ci % 4;
                    float top = v.Y - v.R, bottom = v.Y + v.R;
                    float splitY = top + (float)v.SellFrac * v.R * 2;

                    RenderTarget.PushAxisAlignedClip(new SharpDX.RectangleF(v.X - v.R - 1, top - 1, v.R * 2 + 2, splitY - top + 1),
                        SharpDX.Direct2D1.AntialiasMode.Aliased);
                    RenderTarget.FillEllipse(ellipse, dxFill[4 + g]);
                    RenderTarget.PopAxisAlignedClip();

                    RenderTarget.PushAxisAlignedClip(new SharpDX.RectangleF(v.X - v.R - 1, splitY, v.R * 2 + 2, bottom - splitY + 1),
                        SharpDX.Direct2D1.AntialiasMode.Aliased);
                    RenderTarget.FillEllipse(ellipse, dxFill[g]);
                    RenderTarget.PopAxisAlignedClip();
                }
                else
                    RenderTarget.FillEllipse(ellipse, dxFill[v.Ci]);
                // no border on small bubbles: on a few-pixel dot the border would cover the whole color
                if (BorderWidth > 0 && dxBorder != null && v.R * 2 >= 8f)
                    RenderTarget.DrawEllipse(ellipse, dxBorder, (float)BorderWidth);

                // no number on bubbles at the minimum size (Min Bubble Size 3 -> numbers from 4 up)
                if (ShowSizeLabel && textFormat != null && v.R * 2 >= LabelMinDiameter && v.Size > MinBubbleSize)
                {
                    // the number is written only when its whole text box (real width and height of the
                    // chosen font) fits inside the circle: half-diagonal of the box <= radius
                    string txt = FormatSize(v.Size);
                    float tw, th;
                    using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, txt, textFormat, 2000f, 2000f))
                    {
                        tw = tl.Metrics.Width;
                        th = tl.Metrics.Height;
                    }
                    if (tw * tw + th * th <= 4f * v.R * v.R)
                        RenderTarget.DrawText(txt, textFormat,
                            new SharpDX.RectangleF(v.X - v.R, v.Y - v.R, v.R * 2, v.R * 2),
                            darkLabel[v.Ci] ? dxTextDark : dxTextLight);
                }
            }

            RenderTarget.AntialiasMode = oldMode;
        }

        // X of a time: inside its bar, spread by milliseconds (1-second bar = from previous close to this close)
        private float XOf(ChartControl cc, Bars bars, DateTime t)
        {
            if (!cc.Properties.EquidistantBarSpacing)
                return cc.GetXByTime(t);

            int idx = bars.GetBar(t);
            if (idx < 0) idx = 0;
            if (idx > bars.Count - 1) idx = bars.Count - 1;
            float xc = cc.GetXByBarIndex(ChartBars, idx);
            if (!SpreadInsideBar)
                return xc;

            DateTime end = bars.GetTime(idx);
            DateTime begin = idx > 0 ? bars.GetTime(idx - 1) : end - (barSpan > TimeSpan.Zero ? barSpan : TimeSpan.FromSeconds(1));
            // gaps (no bar for a while): the bar only covers its own period
            if (barSpan > TimeSpan.Zero && end - begin > barSpan)
                begin = end - barSpan;

            double len = (end - begin).TotalMilliseconds;
            double f = len > 0 ? (t - begin).TotalMilliseconds / len : 1;
            if (f < 0) f = 0;
            if (f > 1) f = 1;

            float w = (float)cc.Properties.BarDistance;
            return xc - w / 2f + (float)f * w;
        }

        private int GradeOf(double size, double reference)
        {
            double v = GradeMode == TradeClustersGradeMode.RelativePercent ? size / reference * 100.0 : size;
            if (GradeCount == TradeClustersGradeCount.One)
                return 1;
            int g = 1;
            if (v >= Grade2At) g = 2;
            if (v >= Grade3At) g = 3;
            return g;
        }

        // pct = 100 -> max
        private static double Percentile(List<double> values, double pct)
        {
            if (values.Count == 0)
                return 1;
            values.Sort();
            int idx = (int)Math.Ceiling(pct / 100.0 * values.Count) - 1;
            if (idx < 0) idx = 0;
            if (idx > values.Count - 1) idx = values.Count - 1;
            return values[idx];
        }

        private static string FormatSize(double v)
        {
            if (v >= 10000)
                return (v / 1000).ToString("0.#", CultureInfo.InvariantCulture) + "K";
            return v.ToString(v == Math.Floor(v) ? "0" : "0.##", CultureInfo.InvariantCulture);
        }

        // =====================================================================
        //  SHARPDX RESOURCES
        // =====================================================================
        public override void OnRenderTargetChanged()
        {
            DisposeDx();
            if (RenderTarget != null)
            {
                CreateDx();
                // NinjaTrader Strokes build their own DirectX brush / dash style from the render target
                try { if (SeparatorStroke != null) SeparatorStroke.RenderTarget = RenderTarget; }
                catch { }
            }
        }

        // Vertical line every N seconds on round clock times (60 = every full minute), behind the bubbles.
        // Bars are stamped with their close time: a bar belongs to the block of (close time - 1 tick),
        // and the line is drawn at the left edge of the first bar of a new block.
        private void DrawSeparators(ChartControl cc)
        {
            Stroke st = SeparatorStroke;
            if (st == null || st.BrushDX == null)
                return;

            Bars bars = ChartBars.Bars;
            int fromIdx = Math.Max(1, ChartBars.FromIndex), toIdx = ChartBars.ToIndex;
            if (bars == null || toIdx < fromIdx || toIdx > bars.Count - 1)
                return;

            long sepTicks = Math.Max(1, SeparatorSeconds) * TimeSpan.TicksPerSecond;
            float top = ChartPanel.Y, bottom = ChartPanel.Y + ChartPanel.H;
            float halfBar = (float)cc.Properties.BarDistance / 2f;
            bool equidistant = cc.Properties.EquidistantBarSpacing;

            long prevKey = (bars.GetTime(fromIdx - 1).Ticks - 1) / sepTicks;
            for (int i = fromIdx; i <= toIdx; i++)
            {
                long key = (bars.GetTime(i).Ticks - 1) / sepTicks;
                if (key != prevKey)
                {
                    float x = equidistant
                        ? cc.GetXByBarIndex(ChartBars, i) - halfBar
                        : cc.GetXByTime(new DateTime(key * sepTicks));
                    RenderTarget.DrawLine(new SharpDX.Vector2(x, top), new SharpDX.Vector2(x, bottom), st.BrushDX, st.Width, st.StrokeStyle);
                }
                prevKey = key;
            }
        }

        private void CreateDx()
        {
            // slots 0-3 buy, 4-7 sell; grade 1-3 -> slot 0-2 (slot 3 / 7 not used)
            Brush[] src = GradeCount == TradeClustersGradeCount.One
                ? new Brush[] { BuyOne, BuyOne, BuyOne, BuyOne, SellOne, SellOne, SellOne, SellOne }
                : new Brush[] { Buy2, Buy3, Buy4, Buy4, Sell2, Sell3, Sell4, Sell4 };
            float op = (float)Math.Max(0.05, Math.Min(1, BubbleOpacity / 100.0));
            for (int i = 0; i < 8; i++)
            {
                dxFill[i] = src[i].ToDxBrush(RenderTarget);
                dxFill[i].Opacity = op;

                var sc = src[i] as SolidColorBrush;
                Color c = sc != null ? sc.Color : Colors.Gray;
                double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
                darkLabel[i] = lum > 0.6;
            }

            dxBorder = BorderColor.ToDxBrush(RenderTarget);
            dxBorder.Opacity = (float)Math.Max(0, Math.Min(1, BorderOpacity / 100.0));
            dxTextDark = Brushes.Black.ToDxBrush(RenderTarget);
            dxTextLight = Brushes.White.ToDxBrush(RenderTarget);
        }

        private void DisposeDx()
        {
            for (int i = 0; i < 8; i++)
            {
                if (dxFill[i] != null) dxFill[i].Dispose();
                dxFill[i] = null;
            }
            if (dxBorder != null) dxBorder.Dispose();
            if (dxTextDark != null) dxTextDark.Dispose();
            if (dxTextLight != null) dxTextLight.Dispose();
            dxBorder = dxTextDark = dxTextLight = null;
        }

        private static Brush MakeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        #region Properties

        // ===== Outputs =====
        [Browsable(false)]
        [XmlIgnore]
        public Series<double> BidLine { get { return Values[0]; } }

        [Browsable(false)]
        [XmlIgnore]
        public Series<double> AskLine { get { return Values[1]; } }

        // ===== 1. Aggregation =====
        [Display(Name = "Aggregation", Order = 0, GroupName = "1. Aggregation",
            Description = "ConsistentBidAsk (like the NinjaTrader Trade Detector) = buys and sells together as long as bid and ask do not change, colored by the side with more volume. RawPrints (like Time & Sales) = one bubble per print, nothing merged.")]
        public TradeClustersMode Aggregation { get; set; }

        [Range(0, double.MaxValue)]
        [Display(Name = "Min Bubble Size", Order = 1, GroupName = "1. Aggregation",
            Description = "Bubbles with less volume are hidden (and ignored for the size reference). RawPrints: the size of the single print.")]
        public double MinBubbleSize { get; set; }

        // ===== 2. Bubble Size =====
        [Display(Name = "Size Reference", Order = 0, GroupName = "2. Bubble Size",
            Description = "VisibleArea = compared to the bubbles on screen. Lookback = compared to the last N minutes up to the right edge of the chart. FixedSize = compared to the size below.")]
        public TradeClustersSizeRef SizeReference { get; set; }

        [Range(1, 1440)]
        [Display(Name = "Lookback (minutes)", Order = 1, GroupName = "2. Bubble Size")]
        public int LookbackMinutes { get; set; }

        [Range(1, double.MaxValue)]
        [Display(Name = "Fixed Size", Order = 2, GroupName = "2. Bubble Size",
            Description = "FixedSize: bubbles of this volume or more get the max diameter.")]
        public double FixedSize { get; set; }

        [Range(50, 100)]
        [Display(Name = "Reference Percentile", Order = 3, GroupName = "2. Bubble Size",
            Description = "VisibleArea / Lookback: 100 = the biggest bubble is the reference. 98 = one outlier does not shrink all the others.")]
        public double ReferencePercentile { get; set; }

        [Range(2, 200)]
        [Display(Name = "Min Diameter (px)", Order = 4, GroupName = "2. Bubble Size")]
        public double MinDiameter { get; set; }

        [Range(4, 400)]
        [Display(Name = "Max Diameter (px)", Order = 5, GroupName = "2. Bubble Size")]
        public double MaxDiameter { get; set; }

        [Display(Name = "Size Scale", Order = 6, GroupName = "2. Bubble Size",
            Description = "Linear = diameter grows with volume. Area = bubble area grows with volume.")]
        public TradeClustersScale Scale { get; set; }

        [Range(0.5, 5)]
        [Display(Name = "Size Curve", Order = 7, GroupName = "2. Bubble Size",
            Description = "1 = straight proportion. Higher = medium bubbles closer to the small ones, only the biggest trades get big (2 = a trade at half the reference gets a quarter of the size range). Lower than 1 = medium bubbles closer to the big ones.")]
        public double SizeCurve { get; set; }

        // ===== 3. Grades =====
        [Display(Name = "Grade Count", Order = 0, GroupName = "3. Grades",
            Description = "Three = small / medium / big shades per side (colors Buy 1-3, Sell 1-3). One = a single color per side (Buy Single / Sell Single).")]
        public TradeClustersGradeCount GradeCount { get; set; }

        [Display(Name = "Grade Mode", Order = 1, GroupName = "3. Grades",
            Description = "RelativePercent = thresholds in % of the size reference. ExactSize = thresholds in contracts.")]
        public TradeClustersGradeMode GradeMode { get; set; }

        [Range(0, double.MaxValue)]
        [Display(Name = "Medium From", Order = 2, GroupName = "3. Grades",
            Description = "Three grades: bubbles from this size use the medium color (Buy 2 / Sell 2).")]
        public double Grade2At { get; set; }

        [Range(0, double.MaxValue)]
        [Display(Name = "Big From", Order = 3, GroupName = "3. Grades",
            Description = "Three grades: bubbles from this size use the big color (Buy 3 / Sell 3).")]
        public double Grade3At { get; set; }

        // ===== 4. Position =====
        [Display(Name = "Time Position", Order = 0, GroupName = "4. Position",
            Description = "Where a multi-trade bubble sits in time: first trade, volume weighted, or last trade.")]
        public TradeClustersTimePos TimePosition { get; set; }

        [Display(Name = "Price Position", Order = 1, GroupName = "4. Position",
            Description = "Vwap = volume weighted price (can fall between ticks when a bubble spans several prices). First / Last = exact traded price, always on a tick.")]
        public TradeClustersPricePos PricePosition { get; set; }

        [Display(Name = "Spread Inside Bar", Order = 2, GroupName = "4. Position",
            Description = "On = bubbles spread across their bar by milliseconds. Off = all on the bar center. (Ignored with equidistant bar spacing off: time axis is used.)")]
        public bool SpreadInsideBar { get; set; }

        // ===== 5. Colors =====
        [XmlIgnore]
        [Display(Name = "Buy 1 (small)", Order = 1, GroupName = "5. Colors")]
        public Brush Buy2 { get; set; }
        [Browsable(false)]
        public string Buy2Serialize { get { return Serialize.BrushToString(Buy2); } set { Buy2 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Buy 2 (medium)", Order = 2, GroupName = "5. Colors")]
        public Brush Buy3 { get; set; }
        [Browsable(false)]
        public string Buy3Serialize { get { return Serialize.BrushToString(Buy3); } set { Buy3 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Buy 3 (big)", Order = 3, GroupName = "5. Colors")]
        public Brush Buy4 { get; set; }
        [Browsable(false)]
        public string Buy4Serialize { get { return Serialize.BrushToString(Buy4); } set { Buy4 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Sell 1 (small)", Order = 5, GroupName = "5. Colors")]
        public Brush Sell2 { get; set; }
        [Browsable(false)]
        public string Sell2Serialize { get { return Serialize.BrushToString(Sell2); } set { Sell2 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Sell 2 (medium)", Order = 6, GroupName = "5. Colors")]
        public Brush Sell3 { get; set; }
        [Browsable(false)]
        public string Sell3Serialize { get { return Serialize.BrushToString(Sell3); } set { Sell3 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Sell 3 (big)", Order = 7, GroupName = "5. Colors")]
        public Brush Sell4 { get; set; }
        [Browsable(false)]
        public string Sell4Serialize { get { return Serialize.BrushToString(Sell4); } set { Sell4 = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Buy Single", Order = 0, GroupName = "5. Colors", Description = "Grade Count = One: color of all buy bubbles.")]
        public Brush BuyOne { get; set; }
        [Browsable(false)]
        public string BuyOneSerialize { get { return Serialize.BrushToString(BuyOne); } set { BuyOne = Serialize.StringToBrush(value); } }

        [XmlIgnore]
        [Display(Name = "Sell Single", Order = 4, GroupName = "5. Colors", Description = "Grade Count = One: color of all sell bubbles.")]
        public Brush SellOne { get; set; }
        [Browsable(false)]
        public string SellOneSerialize { get { return Serialize.BrushToString(SellOne); } set { SellOne = Serialize.StringToBrush(value); } }

        [Range(5, 100)]
        [Display(Name = "Bubble Opacity (%)", Order = 8, GroupName = "5. Colors")]
        public int BubbleOpacity { get; set; }

        [Display(Name = "Show Buy / Sell Split", Order = 12, GroupName = "5. Colors",
            Description = "ConsistentBidAsk: a bubble with both buys and sells is split horizontally, buys at the bottom and sells at the top, each part as tall as its share of the volume. Off = the whole bubble in the color of the bigger side.")]
        public bool ShowSideSplit { get; set; }

        [Range(0, 5)]
        [Display(Name = "Border Width", Order = 9, GroupName = "5. Colors", Description = "0 = no border.")]
        public double BorderWidth { get; set; }

        [XmlIgnore]
        [Display(Name = "Border Color", Order = 10, GroupName = "5. Colors")]
        public Brush BorderColor { get; set; }
        [Browsable(false)]
        public string BorderColorSerialize { get { return Serialize.BrushToString(BorderColor); } set { BorderColor = Serialize.StringToBrush(value); } }

        [Range(0, 100)]
        [Display(Name = "Border Opacity (%)", Order = 11, GroupName = "5. Colors")]
        public int BorderOpacity { get; set; }

        // ===== 6. Labels =====
        [Display(Name = "Show Size In Bubble", Order = 0, GroupName = "6. Labels")]
        public bool ShowSizeLabel { get; set; }

        [Range(4, 400)]
        [Display(Name = "Label Min Diameter (px)", Order = 1, GroupName = "6. Labels",
            Description = "Extra limit: only bubbles at least this wide show their size. The number is always shown only when it fits completely inside the bubble with the chosen font size.")]
        public double LabelMinDiameter { get; set; }

        [Range(6, 30)]
        [Display(Name = "Label Font Size", Order = 2, GroupName = "6. Labels")]
        public double LabelFontSize { get; set; }

        // ===== 8. Tooltip =====
        [Display(Name = "Show Tooltip", Order = 0, GroupName = "8. Tooltip",
            Description = "Hovering a bubble shows its details.")]
        public bool ShowTooltip { get; set; }

        [Display(Name = "Show Time", Order = 1, GroupName = "8. Tooltip")]
        public bool TipTime { get; set; }

        [Display(Name = "Show Price", Order = 2, GroupName = "8. Tooltip")]
        public bool TipPrice { get; set; }

        [Display(Name = "Show Size", Order = 3, GroupName = "8. Tooltip",
            Description = "Written in the side color. Mixed bubbles also show the buy / sell split.")]
        public bool TipSize { get; set; }

        [Range(8, 30)]
        [Display(Name = "Font Size", Order = 4, GroupName = "8. Tooltip",
            Description = "Text size of the tooltip. The box and its padding grow with it.")]
        public double TipFontSize { get; set; }

        // ===== 9. Time Separators =====
        [Display(Name = "Show Separators", Order = 0, GroupName = "9. Time Separators",
            Description = "Vertical line every N seconds, on round clock times.")]
        public bool ShowSeparators { get; set; }

        [Range(1, 86400)]
        [Display(Name = "Interval (seconds)", Order = 1, GroupName = "9. Time Separators",
            Description = "60 = a line at every full minute, 30 = every half minute, 300 = every 5 minutes.")]
        public int SeparatorSeconds { get; set; }

        [Display(Name = "Line", Order = 2, GroupName = "9. Time Separators")]
        public Stroke SeparatorStroke { get; set; }

        // ===== 7. Data =====
        [Range(0, 365)]
        [Display(Name = "Days To Calculate", Order = 0, GroupName = "7. Data",
            Description = "Only the last N sessions are calculated. 0 = all loaded days (heavy with 1-tick data).")]
        public int DaysToCalculate { get; set; }

        [Display(Name = "Series Warning", Order = 1, GroupName = "7. Data",
            Description = "Shows a warning when the indicator is not on a 1-second Last series. Turn it off to use another Last series on purpose (e.g. 5 seconds). On a Bid / Ask series the warning always shows (no history).")]
        public bool ShowSeriesWarning { get; set; }

        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.TradeClusters[] cacheTradeClusters;
		public giuli13.TradeClusters TradeClusters()
		{
			return TradeClusters(Input);
		}

		public giuli13.TradeClusters TradeClusters(ISeries<double> input)
		{
			if (cacheTradeClusters != null)
				for (int idx = 0; idx < cacheTradeClusters.Length; idx++)
					if (cacheTradeClusters[idx] != null &&  cacheTradeClusters[idx].EqualsInput(input))
						return cacheTradeClusters[idx];
			return CacheIndicator<giuli13.TradeClusters>(new giuli13.TradeClusters(), input, ref cacheTradeClusters);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.TradeClusters TradeClusters()
		{
			return indicator.TradeClusters(Input);
		}

		public Indicators.giuli13.TradeClusters TradeClusters(ISeries<double> input )
		{
			return indicator.TradeClusters(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.TradeClusters TradeClusters()
		{
			return indicator.TradeClusters(Input);
		}

		public Indicators.giuli13.TradeClusters TradeClusters(ISeries<double> input )
		{
			return indicator.TradeClusters(input);
		}
	}
}

#endregion
