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
#endregion

// Bar Statistics - bottom panel 
// Works on any chart type: trades come from a 1-tick data series (no Tick Replay needed).
// Each column covers a fixed time period ("Column Period": 30 sec, 1 min, 5 min...), independent
// of the chart bars. Columns are placed on the chart by time, so a 30 sec column on a 1 min chart
// is half a bar wide, and a 5 min column on a 1 min chart spans 5 bars.
// Rows: Delta, Volume, Ask (contracts executed at the ask = aggressive buys),
//       Bid (contracts executed at the bid = aggressive sells).
// The bigger the value (compared with the other visible columns of the same row), the stronger the color.
// Numbers are all or nothing: shown in every cell when the widest visible number fits the columns
// (full, or compact 12.3K), otherwise only the colors are shown.

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public enum BarStatisticsPeriod
    {
        Sec15 = 15,
        Sec30 = 30,
        Min1 = 60,
        Min2 = 120,
        Min3 = 180,
        Min5 = 300,
        Min10 = 600,
        Min15 = 900,
        Min30 = 1800,
        Min60 = 3600
    }

    public class BarStatistics : Indicator
    {
        private class Column
        {
            public DateTime Start;  // column covers [Start, Start + period)
            public double Ask;      // contracts executed at the ask (aggressive buys)
            public double Bid;      // contracts executed at the bid (aggressive sells)
        }

        private enum Row { Delta, Volume, Ask, Bid }

        private struct VisCol
        {
            public float X0, X1;
            public Column C;
        }

        // ---- data (instrument thread writes, UI thread reads -> lock) ----
        private readonly object sync = new object();
        private List<Column> columns;
        private List<DateTime> barOpen;     // first trade time of each chart bar (used to place columns inside bars)
        private List<Column> barCols;       // one column per chart bar ("Align To Chart Bars")
        private long periodTicks;

        private double lastPrice;
        private int lastSide = 1;
        private DateTime calcStart = DateTime.MinValue;

        // ---- rendering (UI thread) ----
        private readonly List<VisCol> vis = new List<VisCol>();
        private readonly List<Row> rows = new List<Row>();
        private SharpDX.Direct2D1.SolidColorBrush dxCell;
        private SharpDX.Direct2D1.Brush dxText, dxLabelBack, dxBorder;
        private SharpDX.DirectWrite.TextFormat dxCellFormat, dxLabelFormat;
        private SharpDX.Color4 cBuy, cSell, cVolume;
        private float digitW, textH;
        private int lastTextMode;       // 0 = no text, 1 = full numbers, 2 = compact (12.3K); for the on / off hysteresis

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "BarStatistics";
                Description = "Bar Statistics: footprint-style table in a bottom panel, works on any chart." +
                    "\r\n- Each column covers 'Column Period' (30 sec, 1 min, 5 min...), independent of the chart bars." +
                    "\r\n- Delta = ask - bid. Volume = all contracts. Ask = contracts executed at the ask (aggressive buys). Bid = contracts executed at the bid (aggressive sells)." +
                    "\r\n- The color gets stronger as the value grows, compared with the other visible columns of the same row." +
                    "\r\n- Numbers are all or nothing: shown in every cell when the widest visible number fits, otherwise none. Zoom in or use a longer Column Period to see them.";
                Calculate = Calculate.OnEachTick;
                IsOverlay = false;
                DrawOnPricePanel = false;
                DisplayInDataBox = false;
                PaintPriceMarkers = false;
                IsSuspendedWhileInactive = false;
                BarsRequiredToPlot = 0;
                ScaleJustification = ScaleJustification.Right;

                // Parameters
                ColumnPeriod = BarStatisticsPeriod.Min1;
                AlignToChartBars = false;
                DaysToCalculate = 1;

                // Rows (top to bottom: Ask, Bid, Delta, Volume)
                ShowAsk = true;
                ShowBid = true;
                ShowDelta = true;
                ShowVolume = true;
                ShowLegend = true;
                LegendUseChartBackground = true;
                LegendBackColor = Brushes.Black;

                // Colors
                BuyColor = MakeBrush("#FF0053A6");
                SellColor = MakeBrush("#FF75100B");
                VolumeColor = MakeBrush("#FF5B6473");
                MinOpacity = 15;
                BorderColor = Brushes.Black;
                TextColor = Brushes.White;
                TextSize = 11;
                TextBold = false;
                ShortName = "Bar Statistics";
            }
            else if (State == State.Configure)
            {
                AddDataSeries(BarsPeriodType.Tick, 1);
            }
            else if (State == State.DataLoaded)
            {
                columns = new List<Column>();
                barOpen = new List<DateTime>();
                barCols = new List<Column>();
                periodTicks = TimeSpan.FromSeconds((int)ColumnPeriod).Ticks;
                lastPrice = 0;
                lastSide = 1;

                // Only the last N trading sessions (chart trading hours) are calculated.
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
            else if (State == State.Terminated)
            {
                DisposeDx();
            }
        }

        public override string DisplayName
        {
            get { return (string.IsNullOrWhiteSpace(ShortName) ? "Bar Statistics" : ShortName) + " (" + (AlignToChartBars ? "bars" : PeriodLabel(ColumnPeriod)) + ")"; }
        }

        private static string PeriodLabel(BarStatisticsPeriod p)
        {
            int s = (int)p;
            return s < 60 ? s + " sec" : (s / 60) + " min";
        }

        // =====================================================================
        //  CALCULATION
        // =====================================================================
        protected override void OnBarUpdate()
        {
            if (BarsInProgress == 1)
                ProcessTick();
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

            // column start: time aligned to multiples of the period (from midnight)
            DateTime start = new DateTime(t.Ticks - t.Ticks % periodTicks, t.Kind);

            // chart bar of this trade (bars are stamped with their close time)
            int idx = (CurrentBars[0] < 0 || t > Times[0][0]) ? CurrentBars[0] + 1 : CurrentBars[0];

            lock (sync)
            {
                Column c = columns.Count > 0 ? columns[columns.Count - 1] : null;
                if (c == null || start > c.Start)
                {
                    c = new Column { Start = start };
                    columns.Add(c);
                }
                if (side > 0) c.Ask += vol; else c.Bid += vol;

                if (idx >= 0)
                {
                    while (barOpen.Count <= idx)
                        barOpen.Add(DateTime.MinValue);
                    if (barOpen[idx] == DateTime.MinValue)
                        barOpen[idx] = t;

                    if (AlignToChartBars)
                    {
                        while (barCols.Count <= idx)
                            barCols.Add(null);
                        Column bc = barCols[idx];
                        if (bc == null)
                            barCols[idx] = bc = new Column { Start = t };
                        if (side > 0) bc.Ask += vol; else bc.Bid += vol;
                    }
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
        //  TIME -> X  (works on any bar type)
        // =====================================================================

        // call inside lock
        private DateTime BarOpenTime(int i)
        {
            DateTime close = BarsArray[0].GetTime(i);
            DateTime prev = i > 0 ? BarsArray[0].GetTime(i - 1) : DateTime.MinValue;
            BarsPeriod bp = BarsArray[0].BarsPeriod;

            DateTime open;
            if (bp.BarsPeriodType == BarsPeriodType.Minute)
                open = close.AddMinutes(-bp.Value);
            else if (bp.BarsPeriodType == BarsPeriodType.Second)
                open = close.AddSeconds(-bp.Value);
            else if (i < barOpen.Count && barOpen[i] != DateTime.MinValue)
                open = barOpen[i];          // tick / range / volume / renko...: first trade of the bar
            else
                open = i > 0 ? prev : close;

            if (i > 0 && open < prev) open = prev;
            if (open > close) open = close;
            return open;
        }

        // first bar whose close time >= t, or Count if none
        private int FirstBarAtOrAfter(DateTime t, int count)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (BarsArray[0].GetTime(mid) < t) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // call inside lock
        private float XOf(ChartControl cc, DateTime t, float half, int count)
        {
            int i = FirstBarAtOrAfter(t, count);
            if (i >= count)
                return cc.GetXByBarIndex(ChartBars, count - 1) + half;

            float xc = cc.GetXByBarIndex(ChartBars, i);
            DateTime close = BarsArray[0].GetTime(i);
            DateTime open = BarOpenTime(i);
            double span = (close - open).Ticks;
            double frac = span <= 0
                ? (t >= close ? 1.0 : 0.0)
                : Math.Max(0.0, Math.Min(1.0, (t - open).Ticks / span));
            return xc - half + (float)(frac * 2.0 * half);
        }

        // call inside lock: first column that ends after t
        private int FirstColumnEndingAfter(DateTime t)
        {
            long minStart = t.Ticks - periodTicks;
            int lo = 0, hi = columns.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (columns[mid].Start.Ticks <= minStart) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // =====================================================================
        //  RENDERING
        // =====================================================================
        public override void OnCalculateMinMax()
        {
            MinValue = 0;
            MaxValue = 1;
        }

        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            if (ChartBars == null || columns == null || RenderTarget == null)
                return;
            if (dxCell == null)
                OnRenderTargetChanged();
            if (dxCell == null)
                return;

            // rows top to bottom (from the bottom: Volume, Delta, Bid, Ask)
            rows.Clear();
            if (ShowAsk) rows.Add(Row.Ask);
            if (ShowBid) rows.Add(Row.Bid);
            if (ShowDelta) rows.Add(Row.Delta);
            if (ShowVolume) rows.Add(Row.Volume);
            if (rows.Count == 0 || ChartPanel.H <= 0)
                return;

            var oldAA = RenderTarget.AntialiasMode;
            RenderTarget.AntialiasMode = SharpDX.Direct2D1.AntialiasMode.Aliased;

            float half = (float)chartControl.Properties.BarDistance / 2f;
            float top = ChartPanel.Y;
            float bottom = ChartPanel.Y + ChartPanel.H;
            float rowH = (float)ChartPanel.H / rows.Count;   // the table fills the whole panel
            float minOp = MinOpacity / 100f;

            double maxDelta = 0, maxVol = 0, maxAskBid = 0;
            vis.Clear();

            lock (sync)
            {
                int count = BarsArray[0].Count;
                int from = Math.Max(0, ChartBars.FromIndex);
                int to = Math.Min(ChartBars.ToIndex, count - 1);

                if (AlignToChartBars)
                {
                    // one column per chart bar: exactly the slot of the candle
                    for (int i = from; i <= to && i < barCols.Count; i++)
                    {
                        Column c = barCols[i];
                        if (c == null) continue;
                        float xc = chartControl.GetXByBarIndex(ChartBars, i);
                        vis.Add(new VisCol { X0 = xc - half, X1 = xc + half, C = c });

                        maxDelta = Math.Max(maxDelta, Math.Abs(c.Ask - c.Bid));
                        maxVol = Math.Max(maxVol, c.Ask + c.Bid);
                        maxAskBid = Math.Max(maxAskBid, Math.Max(c.Ask, c.Bid));
                    }
                }
                else if (columns.Count > 0 && count > 0 && to >= from)
                {
                    DateTime tFrom = BarOpenTime(from);
                    DateTime tTo = BarsArray[0].GetTime(to);

                    for (int k = FirstColumnEndingAfter(tFrom); k < columns.Count; k++)
                    {
                        Column c = columns[k];
                        if (c.Start > tTo) break;

                        float x0 = XOf(chartControl, c.Start, half, count);
                        float x1 = XOf(chartControl, c.Start.AddTicks(periodTicks), half, count);
                        if (x1 - x0 < 1f) x1 = x0 + 1f;
                        vis.Add(new VisCol { X0 = x0, X1 = x1, C = c });

                        maxDelta = Math.Max(maxDelta, Math.Abs(c.Ask - c.Bid));
                        maxVol = Math.Max(maxVol, c.Ask + c.Bid);
                        maxAskBid = Math.Max(maxAskBid, Math.Max(c.Ask, c.Bid));
                    }
                }
            }

            // ---- text: all or nothing ----
            // One decision for the whole panel: the widest visible number must fit the typical column width
            // (median, so a single narrow column, e.g. the one still forming, does not hide everything).
            // Full numbers if they fit, otherwise compact (12.3K) if that fits, otherwise no text at all.
            int textMode = 0;
            if (vis.Count > 0 && dxCellFormat != null)
            {
                var widths = new List<float>(vis.Count);
                foreach (var vc in vis) widths.Add(vc.X1 - vc.X0);
                widths.Sort();
                float cellW = widths[widths.Count / 2];

                // hysteresis: to turn text ON it must fit with a margin, to turn it OFF it must really stop fitting
                float marginW = lastTextMode != 0 ? 0f : 3f;
                float marginH = lastTextMode != 0 ? 0f : 1.5f;

                if (textH + marginH <= rowH + 2f)
                {
                    string wideFull = "", wideCompact = "";
                    foreach (var vc in vis)
                        foreach (Row row in rows)
                        {
                            double v = CellValue(row, vc.C);
                            if (v == 0) continue;
                            string f = FormatValue(v, false), c2 = FormatValue(v, true);
                            if (f.Length > wideFull.Length) wideFull = f;
                            if (c2.Length > wideCompact.Length) wideCompact = c2;
                        }

                    if (wideFull.Length > 0)
                    {
                        if (MeasureText(wideFull) + 2f + marginW <= cellW)
                            textMode = 1;
                        else if (MeasureText(wideCompact) + 2f + marginW <= cellW)
                            textMode = 2;
                    }
                }
            }
            lastTextMode = textMode;

            // ---- cells ----
            for (int r = 0; r < rows.Count; r++)
            {
                float y0 = top + r * rowH;
                float y1 = (r == rows.Count - 1) ? bottom : top + (r + 1) * rowH;
                Row row = rows[r];

                for (int k = 0; k < vis.Count; k++)
                {
                    Column c = vis[k].C;
                    double v, max;
                    SharpDX.Color4 col;
                    switch (row)
                    {
                        case Row.Delta: v = c.Ask - c.Bid; max = maxDelta; col = v >= 0 ? cBuy : cSell; break;
                        case Row.Volume: v = c.Ask + c.Bid; max = maxVol; col = cVolume; break;
                        case Row.Ask: v = c.Ask; max = maxAskBid; col = cBuy; break;
                        default: v = c.Bid; max = maxAskBid; col = cSell; break;
                    }

                    float x0 = vis[k].X0;
                    var rect = new SharpDX.RectangleF(x0, y0, vis[k].X1 - x0, y1 - y0);

                    if (v != 0 && max > 0)
                    {
                        float op = minOp + (1f - minOp) * (float)Math.Min(1.0, Math.Abs(v) / max);
                        dxCell.Color = new SharpDX.Color4(col.Red, col.Green, col.Blue, col.Alpha * op);
                        RenderTarget.FillRectangle(rect, dxCell);
                    }

                    // border: skipped on very narrow cells, otherwise it would hide the color
                    if (rect.Width >= 4f && rect.Height >= 4f)
                        RenderTarget.DrawRectangle(new SharpDX.RectangleF(
                            (float)Math.Floor(rect.X) + 0.5f, (float)Math.Floor(rect.Y) + 0.5f,
                            (float)Math.Round(rect.Width), (float)Math.Round(rect.Height)), dxBorder, 1f);

                    // same text mode for every cell; clipped to the cell so a narrower cell never spills over
                    if (textMode != 0 && v != 0)
                    {
                        RenderTarget.PushAxisAlignedClip(rect, SharpDX.Direct2D1.AntialiasMode.Aliased);
                        RenderTarget.DrawText(FormatValue(v, textMode == 2), dxCellFormat, rect, dxText);
                        RenderTarget.PopAxisAlignedClip();
                    }
                }

                // row separator across the whole panel (keeps rows readable when cells are too narrow for borders)
                if (r > 0)
                {
                    float ys = (float)Math.Floor(y0) + 0.5f;
                    RenderTarget.DrawLine(new SharpDX.Vector2(ChartPanel.X, ys), new SharpDX.Vector2(ChartPanel.X + ChartPanel.W, ys), dxBorder, 1f);
                }
            }

            // ---- legend (row names, right edge of the panel) ----
            if (ShowLegend)
            {
                float labelW = 0;
                for (int r = 0; r < rows.Count; r++)
                    using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, RowName(rows[r]), dxLabelFormat, 500, rowH))
                        labelW = Math.Max(labelW, tl.Metrics.Width);
                labelW += 8f;
                float lx = ChartPanel.X + ChartPanel.W - labelW;

                for (int r = 0; r < rows.Count; r++)
                {
                    float y0 = top + r * rowH;
                    float y1 = (r == rows.Count - 1) ? bottom : top + (r + 1) * rowH;
                    var rect = new SharpDX.RectangleF(lx, y0, labelW, y1 - y0);
                    dxLabelBack.Opacity = 0.85f;
                    RenderTarget.FillRectangle(rect, dxLabelBack);
                    RenderTarget.DrawText(RowName(rows[r]), dxLabelFormat,
                        new SharpDX.RectangleF(rect.X + 4f, rect.Y, rect.Width - 4f, rect.Height), dxText);
                    if (r > 0)
                    {
                        float ys = (float)Math.Floor(y0) + 0.5f;
                        RenderTarget.DrawLine(new SharpDX.Vector2(lx, ys), new SharpDX.Vector2(lx + labelW, ys), dxBorder, 1f);
                    }
                }
                float xs = (float)Math.Floor(lx) + 0.5f;
                RenderTarget.DrawLine(new SharpDX.Vector2(xs, top), new SharpDX.Vector2(xs, bottom), dxBorder, 1f);
                dxLabelBack.Opacity = 1f;
            }

            RenderTarget.AntialiasMode = oldAA;
        }

        private static double CellValue(Row row, Column c)
        {
            switch (row)
            {
                case Row.Delta: return c.Ask - c.Bid;
                case Row.Volume: return c.Ask + c.Bid;
                case Row.Ask: return c.Ask;
                default: return c.Bid;
            }
        }

        private float MeasureText(string s)
        {
            using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, s, dxCellFormat, 5000, 1000))
                return tl.Metrics.Width;
        }

        private static string FormatValue(double v, bool compact)
        {
            if (compact && Math.Abs(v) >= 1000)
                return (v / 1000.0).ToString(Math.Abs(v) >= 100000 ? "0" : "0.#", CultureInfo.InvariantCulture) + "K";
            return v.ToString("0", CultureInfo.InvariantCulture);
        }

        private static string RowName(Row r)
        {
            switch (r)
            {
                case Row.Delta: return "Delta";
                case Row.Volume: return "Volume";
                case Row.Ask: return "Ask";
                default: return "Bid";
            }
        }

        public override void OnRenderTargetChanged()
        {
            DisposeDx();
            if (RenderTarget == null)
                return;

            dxCell = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color4(1f, 1f, 1f, 1f));
            dxText = (TextColor ?? Brushes.White).ToDxBrush(RenderTarget);
            dxBorder = (BorderColor ?? Brushes.Black).ToDxBrush(RenderTarget);
            Brush bg = LegendUseChartBackground
                ? (ChartControl != null ? ChartControl.Properties.ChartBackground : null)
                : LegendBackColor;
            dxLabelBack = (bg ?? Brushes.Black).ToDxBrush(RenderTarget);

            cBuy = ToColor4(BuyColor, Color.FromRgb(0x00, 0x53, 0xA6));
            cSell = ToColor4(SellColor, Color.FromRgb(0x75, 0x10, 0x0B));
            cVolume = ToColor4(VolumeColor, Color.FromRgb(0x5B, 0x64, 0x73));

            SimpleFont f = new SimpleFont("Arial", TextSize) { Bold = TextBold };

            dxCellFormat = f.ToDirectWriteTextFormat();
            dxCellFormat.TextAlignment = SharpDX.DirectWrite.TextAlignment.Center;
            dxCellFormat.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            dxCellFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;

            dxLabelFormat = f.ToDirectWriteTextFormat();
            dxLabelFormat.TextAlignment = SharpDX.DirectWrite.TextAlignment.Leading;
            dxLabelFormat.ParagraphAlignment = SharpDX.DirectWrite.ParagraphAlignment.Center;
            dxLabelFormat.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;

            using (var tl = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, "0", dxCellFormat, 1000, 1000))
            {
                // with center alignment the metrics width is still the text width
                digitW = tl.Metrics.Width;
                textH = tl.Metrics.Height;
            }
        }

        private static SharpDX.Color4 ToColor4(Brush b, Color fallback)
        {
            var sc = b as SolidColorBrush;
            Color c = sc != null ? sc.Color : fallback;
            return new SharpDX.Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        }

        private void DisposeDx()
        {
            if (dxCell != null) { dxCell.Dispose(); dxCell = null; }
            if (dxText != null) { dxText.Dispose(); dxText = null; }
            if (dxBorder != null) { dxBorder.Dispose(); dxBorder = null; }
            if (dxLabelBack != null) { dxLabelBack.Dispose(); dxLabelBack = null; }
            if (dxCellFormat != null) { dxCellFormat.Dispose(); dxCellFormat = null; }
            if (dxLabelFormat != null) { dxLabelFormat.Dispose(); dxLabelFormat = null; }
        }

        private static Brush MakeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        #region Properties

        // ===== Parameters =====
        [NinjaScriptProperty]
        [Display(Name = "Column Period", Order = 0, GroupName = "Parameters",
            Description = "Time covered by each column (Sec = seconds, Min = minutes), independent of the chart bars.")]
        public BarStatisticsPeriod ColumnPeriod { get; set; }

        [Display(Name = "Align To Chart Bars", Order = 2, GroupName = "Parameters",
            Description = "On: one column per chart bar, as wide as its candle (range, tick, renko... charts). Column Period is ignored. Off: columns of a fixed time (Column Period).")]
        public bool AlignToChartBars { get; set; }

        [Range(0, 365)]
        [Display(Name = "Days To Calculate", Order = 1, GroupName = "Parameters",
            Description = "Only the last N trading sessions are calculated and drawn. 0 = all loaded days.")]
        public int DaysToCalculate { get; set; }

        // ===== Rows =====
        // listed in the same order as on the chart (top to bottom); rows share the panel height equally
        [Display(Name = "Show Ask", Order = 0, GroupName = "Rows", Description = "Contracts executed at the ask (aggressive buys).")]
        public bool ShowAsk { get; set; }

        [Display(Name = "Show Bid", Order = 1, GroupName = "Rows", Description = "Contracts executed at the bid (aggressive sells).")]
        public bool ShowBid { get; set; }

        [Display(Name = "Show Delta", Order = 2, GroupName = "Rows", Description = "Ask - Bid contracts.")]
        public bool ShowDelta { get; set; }

        [Display(Name = "Show Volume", Order = 3, GroupName = "Rows", Description = "All contracts traded.")]
        public bool ShowVolume { get; set; }

        // ===== Legend =====
        [Display(Name = "Show Legend", Order = 0, GroupName = "Legend", Description = "Row names on the right edge of the panel.")]
        public bool ShowLegend { get; set; }

        [Display(Name = "Legend Uses Chart Background", Order = 1, GroupName = "Legend",
            Description = "On: the legend background is the chart background color. Off: it uses 'Legend Background'.")]
        public bool LegendUseChartBackground { get; set; }

        [XmlIgnore]
        [Display(Name = "Legend Background", Order = 2, GroupName = "Legend",
            Description = "Legend background color, used when 'Legend Uses Chart Background' is off.")]
        public Brush LegendBackColor { get; set; }

        [Browsable(false)]
        public string LegendBackColorSerialize
        {
            get { return Serialize.BrushToString(LegendBackColor); }
            set { LegendBackColor = Serialize.StringToBrush(value); }
        }

        // ===== Colors =====
        [XmlIgnore]
        [Display(Name = "Buy Color", Order = 0, GroupName = "Colors", Description = "Positive delta and Ask row.")]
        public Brush BuyColor { get; set; }

        [Browsable(false)]
        public string BuyColorSerialize
        {
            get { return Serialize.BrushToString(BuyColor); }
            set { BuyColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Sell Color", Order = 1, GroupName = "Colors", Description = "Negative delta and Bid row.")]
        public Brush SellColor { get; set; }

        [Browsable(false)]
        public string SellColorSerialize
        {
            get { return Serialize.BrushToString(SellColor); }
            set { SellColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Volume Color", Order = 2, GroupName = "Colors", Description = "Volume row.")]
        public Brush VolumeColor { get; set; }

        [Browsable(false)]
        public string VolumeColorSerialize
        {
            get { return Serialize.BrushToString(VolumeColor); }
            set { VolumeColor = Serialize.StringToBrush(value); }
        }

        [Range(0, 100)]
        [Display(Name = "Min Opacity (%)", Order = 3, GroupName = "Colors",
            Description = "Opacity of the smallest values. The biggest visible value of each row is drawn at 100%.")]
        public int MinOpacity { get; set; }

        [XmlIgnore]
        [Display(Name = "Border Color", Order = 4, GroupName = "Colors", Description = "Cell borders and row separators.")]
        public Brush BorderColor { get; set; }

        [Browsable(false)]
        public string BorderColorSerialize
        {
            get { return Serialize.BrushToString(BorderColor); }
            set { BorderColor = Serialize.StringToBrush(value); }
        }

        // ===== Text =====
        [XmlIgnore]
        [Display(Name = "Text Color", Order = 0, GroupName = "Text", Description = "Color of the numbers and of the legend.")]
        public Brush TextColor { get; set; }

        [Browsable(false)]
        public string TextColorSerialize
        {
            get { return Serialize.BrushToString(TextColor); }
            set { TextColor = Serialize.StringToBrush(value); }
        }

        [Range(6, 40)]
        [Display(Name = "Text Size", Order = 1, GroupName = "Text")]
        public int TextSize { get; set; }

        [Display(Name = "Text Bold", Order = 2, GroupName = "Text")]
        public bool TextBold { get; set; }

        [Display(Name = "Short Name", Order = 3, GroupName = "Text")]
        public string ShortName { get; set; }

        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.BarStatistics[] cacheBarStatistics;
		public giuli13.BarStatistics BarStatistics(BarStatisticsPeriod columnPeriod)
		{
			return BarStatistics(Input, columnPeriod);
		}

		public giuli13.BarStatistics BarStatistics(ISeries<double> input, BarStatisticsPeriod columnPeriod)
		{
			if (cacheBarStatistics != null)
				for (int idx = 0; idx < cacheBarStatistics.Length; idx++)
					if (cacheBarStatistics[idx] != null && cacheBarStatistics[idx].ColumnPeriod == columnPeriod && cacheBarStatistics[idx].EqualsInput(input))
						return cacheBarStatistics[idx];
			return CacheIndicator<giuli13.BarStatistics>(new giuli13.BarStatistics(){ ColumnPeriod = columnPeriod }, input, ref cacheBarStatistics);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.BarStatistics BarStatistics(BarStatisticsPeriod columnPeriod)
		{
			return indicator.BarStatistics(Input, columnPeriod);
		}

		public Indicators.giuli13.BarStatistics BarStatistics(ISeries<double> input , BarStatisticsPeriod columnPeriod)
		{
			return indicator.BarStatistics(input, columnPeriod);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.BarStatistics BarStatistics(BarStatisticsPeriod columnPeriod)
		{
			return indicator.BarStatistics(Input, columnPeriod);
		}

		public Indicators.giuli13.BarStatistics BarStatistics(ISeries<double> input , BarStatisticsPeriod columnPeriod)
		{
			return indicator.BarStatistics(input, columnPeriod);
		}
	}
}

#endregion
