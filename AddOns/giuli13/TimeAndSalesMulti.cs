#region Using declarations
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using System.Xml.Serialization;
#endregion

// Time & Sales Multi: a regular Time & Sales tape (one row per print, newest on top).
//   Columns (selectable): Time, Price, Size
//   Colors by print position, like the NT Time & Sales:
//     above ask = blue background, at ask = blue text, at bid = red text, below bid = red background,
//     between = faded blue / faded red text depending on the side (tick rule)
//   Column widths: drag the right edge of a column header (double-click the edge = auto width)
//   Built so more columns (tapes) can be added later: the engine keeps every print with its
//   position and side, and each tape view applies its own filter (All / Buys only / Sells only).
// Tapes: several tape columns in the same window. Each tape has its own instrument, settings (gear),
//        and filter row: B = only buys, S = only sells, D = default (all). "+" adds a tape on the right,
//        "x" closes the tape. Drag the divider between two tapes to resize them.
// Market pulse: bar across the bottom = buy vs sell volume of the current clock block (default 30 s) + delta.
// Speed bar: under the pulse, one color only: neutral at normal speed -> bright blue / red when the tape is fast.
// Mouse: wheel = scroll back / forward (the tape pauses), Shift + wheel = faster,
//        click the "PAUSED" strip (or End / Esc) = back to live,
//        double-click (or the gear button) = settings.
//
// All type names start with "Tsm" so they never clash with other add-ons in the same namespace.

namespace NinjaTrader.NinjaScript.AddOns.giuli13
{
    // =========================================================================
    //  ENUMS / SETTINGS
    // =========================================================================
    public enum TsmPrintPosition
    {
        BelowBid = -2,
        AtBid = -1,
        Between = 0,
        AtAsk = 1,
        AboveAsk = 2,
        Unknown = 9             // no valid bid / ask for that print (shown with the "between" colors)
    }

    // filter of one tape column (only "All" is used for now)
    // speed bar look
    public enum TsmSpeedStyle
    {
        ColorOnly = 0,      // full-width bar, only the color changes
        Progress = 1        // the bar fills from the left with the speed (same colors)
    }

    public enum TsmSideFilter
    {
        All = 0,
        BuysOnly = 1,
        SellsOnly = 2
    }

    [AttributeUsage(AttributeTargets.Property)]
    public class TsmColorHexAttribute : Attribute { }

    public class TsmSettings
    {
        public TsmSettings()
        {
            MinutesToLoad = 10;
            MaxPrints = 5000;

            ShowTime = true;
            ShowPrice = true;
            ShowSize = true;
            ShowMilliseconds = false;
            TimeColorBySide = false;
            TimeWidth = 0;
            PriceWidth = 0;
            SizeWidth = 0;

            ShowAboveAsk = true;
            ShowAtAsk = true;
            ShowBetween = true;
            ShowAtBid = true;
            ShowBelowBid = true;
            FilterMinSize = 1;

            HighlightBig = true;
            BigSize = 30;
            BigBuyBack = "#FF6BACED";
            BigSellBack = "#FFFF6A4A";
            BigText = "#FF000000";
            BigBold = true;

            ShowPulse = true;
            PulseSeconds = 30;
            PulseHeight = 18;
            PulseBuyColor = "#FF1B88F4";
            PulseSellColor = "#FFB82B2B";
            PulseTextColor = "#FFFFFFFF";

            ShowSpeed = true;
            SpeedSeconds = 10;
            SpeedPeriod = 50;
            SpeedFullAtSd = 1.0;
            SpeedGradientFullAt = 20;
            SpeedUnmarkedOpacity = 50;
            SpeedHeight = 22;
            SpeedNeutralColor = "#FFFFFFFF";
            SpeedBuyColor = "#FF1B88F4";
            SpeedSellColor = "#FFFF3755";
            ShowSpeedValue = false;
            SpeedTextColor = "#FFFFFFFF";
            SpeedStyle = TsmSpeedStyle.ColorOnly;
            SpeedShowPeak = true;
            SpeedShowThreshold = true;
            SpeedThresholdColor = "#FF2EA043";

            TimeTextColor = "#FF9A9A9A";
            AboveAskText = "#FF000000";
            AboveAskBack = "#FF1B88F4";
            AtAskText = "#FF1B88F4";
            AtAskBack = "#00000000";
            BetweenBuyText = "#991B88F4";
            BetweenSellText = "#99A52A2A";
            BetweenBack = "#00000000";
            AtBidText = "#FFA52A2A";
            AtBidBack = "#00000000";
            BelowBidText = "#FF000000";
            BelowBidBack = "#FFB82B2B";

            BackgroundColor = "#FF141414";
            HeaderBackColor = "#FF16181D";
            HeaderBorderColor = "#FF000000";
            HeaderBorderWidth = 2;
            HeaderTextColor = "#FFB0B0B0";
            FontFamilyName = "Arial";
            FontSize = 11;
            FontBold = false;
            RowPadding = 1;
            AlwaysOnTop = false;
        }

        // ===== Data (changing Minutes To Load reloads the data) =====
        [Range(1, 1440)]
        [Display(Name = "Minutes To Load", Order = 0, GroupName = "Data",
            Description = "Minutes of tick history loaded (you can scroll back through them). Tapes on the same instrument share one feed: the largest value among them is used.")]
        public int MinutesToLoad { get; set; }

        [Range(500, 200000)]
        [Display(Name = "Max Prints Kept", Order = 1, GroupName = "Data",
            Description = "How far back you can scroll. Oldest prints are dropped beyond this number. Shared feed: the largest value among the tapes is used.")]
        public int MaxPrints { get; set; }

        // ===== Columns =====
        [Display(Name = "Show Time", Order = 0, GroupName = "Columns")]
        public bool ShowTime { get; set; }

        [Display(Name = "Show Price", Order = 1, GroupName = "Columns")]
        public bool ShowPrice { get; set; }

        [Display(Name = "Show Size", Order = 2, GroupName = "Columns", Description = "Number of contracts.")]
        public bool ShowSize { get; set; }

        [Display(Name = "Show Milliseconds", Order = 3, GroupName = "Columns", Description = "Time as HH:mm:ss.fff instead of HH:mm:ss.")]
        public bool ShowMilliseconds { get; set; }

        [Display(Name = "Time Color By Side", Order = 4, GroupName = "Columns",
            Description = "On = time text in the same color as price and size (blue / red). Off = all times in the Time Text color.")]
        public bool TimeColorBySide { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Time Width (px)", Order = 5, GroupName = "Columns",
            Description = "0 = auto. You can also drag the right edge of the column header (double-click the edge = auto).")]
        public double TimeWidth { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Price Width (px)", Order = 6, GroupName = "Columns", Description = "0 = auto. Or drag the header edge.")]
        public double PriceWidth { get; set; }

        [Range(0, 1000)]
        [Display(Name = "Size Width (px)", Order = 7, GroupName = "Columns", Description = "0 = auto. Or drag the header edge.")]
        public double SizeWidth { get; set; }

        // ===== Prints (filters, applied instantly, no reload) =====
        [Display(Name = "Show Above Ask", Order = 0, GroupName = "Prints")]
        public bool ShowAboveAsk { get; set; }

        [Display(Name = "Show At Ask", Order = 1, GroupName = "Prints")]
        public bool ShowAtAsk { get; set; }

        [Display(Name = "Show Between", Order = 2, GroupName = "Prints", Description = "Prints between bid and ask (and prints without bid / ask data).")]
        public bool ShowBetween { get; set; }

        [Display(Name = "Show At Bid", Order = 3, GroupName = "Prints")]
        public bool ShowAtBid { get; set; }

        [Display(Name = "Show Below Bid", Order = 4, GroupName = "Prints")]
        public bool ShowBelowBid { get; set; }

        [Range(0, double.MaxValue)]
        [Display(Name = "Filter Min Size", Order = 5, GroupName = "Prints", Description = "Prints smaller than this are not shown.")]
        public double FilterMinSize { get; set; }

        // ===== Big prints =====
        [Display(Name = "Highlight Big Prints", Order = 0, GroupName = "Big Prints",
            Description = "Prints at or above Big Size get their own background (buy or sell), over the normal colors.")]
        public bool HighlightBig { get; set; }

        [Range(1, double.MaxValue)]
        [Display(Name = "Big Size", Order = 1, GroupName = "Big Prints", Description = "Prints with size >= this value are highlighted.")]
        public double BigSize { get; set; }

        [TsmColorHex]
        [Display(Name = "Big Buy - Background", Order = 2, GroupName = "Big Prints", Description = "Big prints on the buy side (at / above ask, or between with uptick).")]
        public string BigBuyBack { get; set; }

        [TsmColorHex]
        [Display(Name = "Big Sell - Background", Order = 3, GroupName = "Big Prints", Description = "Big prints on the sell side (at / below bid, or between with downtick).")]
        public string BigSellBack { get; set; }

        [TsmColorHex]
        [Display(Name = "Big - Text", Order = 4, GroupName = "Big Prints", Description = "Price and size text of big prints (time follows Time Color By Side).")]
        public string BigText { get; set; }

        [Display(Name = "Big - Bold", Order = 5, GroupName = "Big Prints",
            Description = "Big print rows always in bold, whatever the Panel Bold setting.")]
        public bool BigBold { get; set; }

        // ===== Market pulse (bottom bar of the window: the leftmost tape's settings are used) =====
        [Display(Name = "Show Market Pulse", Order = 0, GroupName = "Market Pulse",
            Description = "Bar across the bottom of the window: buy vs sell volume of the current time block, and the net delta. The window uses the settings and the instrument of its leftmost tape.")]
        public bool ShowPulse { get; set; }

        [Range(1, 3600)]
        [Display(Name = "Block (seconds)", Order = 1, GroupName = "Market Pulse",
            Description = "Blocks sit on round clock times: 30 = blocks start at :00 and :30, 60 = every minute (like a 1 min candle). The bar resets at each new block.")]
        public int PulseSeconds { get; set; }

        [Range(8, 60)]
        [Display(Name = "Height (px)", Order = 2, GroupName = "Market Pulse")]
        public double PulseHeight { get; set; }

        [TsmColorHex]
        [Display(Name = "Buy Color", Order = 3, GroupName = "Market Pulse")]
        public string PulseBuyColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Sell Color", Order = 4, GroupName = "Market Pulse")]
        public string PulseSellColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Text Color", Order = 5, GroupName = "Market Pulse")]
        public string PulseTextColor { get; set; }

        // ===== Speed (bar under the market pulse: the leftmost tape's settings are used) =====
        [Display(Name = "Show Speed Bar", Order = 0, GroupName = "Speed",
            Description = "Full-width bar under the market pulse, same colors as Speed of Tape. Fast tape (above the std dev filter) = full blue / red. Otherwise neutral -> blue / red by the buy / sell imbalance of the window.")]
        public bool ShowSpeed { get; set; }

        [Range(1, 300)]
        [Display(Name = "Speed Window (seconds)", Order = 1, GroupName = "Speed",
            Description = "Speed = volume traded in the last N seconds (rolling). The normal speed is sampled every N seconds, on round clock times.")]
        public int SpeedSeconds { get; set; }

        [Range(5, 1000)]
        [Display(Name = "Std Dev Period", Order = 2, GroupName = "Speed",
            Description = "Number of past samples used for the normal speed (mean and std dev). Only numbers are kept, not prints.")]
        public int SpeedPeriod { get; set; }

        [Range(0, 10)]
        [Display(Name = "Std Dev Per Filter", Order = 3, GroupName = "Speed",
            Description = "Like Speed of Tape: speed >= mean + N x std dev = highlighted (full blue / red). 0 = always highlighted.")]
        public double SpeedFullAtSd { get; set; }

        [Range(1, 100)]
        [Display(Name = "Gradient Full Color At (%)", Order = 3, GroupName = "Speed",
            Description = "Like Speed of Tape: when not highlighted, the bar blends from the neutral color (buyers = sellers) to blue / red. Imbalance = |buy - sell| / (buy + sell). Lower = more colorful.")]
        public int SpeedGradientFullAt { get; set; }

        [Range(0, 100)]
        [Display(Name = "Unmarked Opacity (%)", Order = 3, GroupName = "Speed",
            Description = "Like Speed of Tape: opacity of the bar when the speed is not highlighted (over the tape background).")]
        public int SpeedUnmarkedOpacity { get; set; }

        [Range(4, 60)]
        [Display(Name = "Height (px)", Order = 4, GroupName = "Speed")]
        public double SpeedHeight { get; set; }

        [TsmColorHex]
        [Display(Name = "Neutral Color", Order = 5, GroupName = "Speed")]
        public string SpeedNeutralColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Buy Color", Order = 6, GroupName = "Speed")]
        public string SpeedBuyColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Sell Color", Order = 7, GroupName = "Speed")]
        public string SpeedSellColor { get; set; }

        [Display(Name = "Show Value", Order = 8, GroupName = "Speed", Description = "Writes the current speed in the middle of the bar.")]
        public bool ShowSpeedValue { get; set; }

        [TsmColorHex]
        [Display(Name = "Value Text Color", Order = 8, GroupName = "Speed")]
        public string SpeedTextColor { get; set; }

        [Display(Name = "Style", Order = 9, GroupName = "Speed",
            Description = "ColorOnly = full bar, only the color changes. Progress = the bar fills from the left (empty part = tape background), scaled like Speed of Tape: full width = the highest of speed, peak and SD+2, plus 10%.")]
        public TsmSpeedStyle SpeedStyle { get; set; }

        [Display(Name = "Show Peak (Progress)", Order = 10, GroupName = "Speed",
            Description = "Thin mark at the highest speed reached in the current block (like the wick of the Speed of Tape bars).")]
        public bool SpeedShowPeak { get; set; }

        [Display(Name = "Show SD Lines (Progress)", Order = 11, GroupName = "Speed",
            Description = "Dashed SD+1 and SD+2 lines with labels, like Speed of Tape.")]
        public bool SpeedShowThreshold { get; set; }

        [TsmColorHex]
        [Display(Name = "SD Line Color", Order = 12, GroupName = "Speed")]
        public string SpeedThresholdColor { get; set; }

        // ===== Colors =====
        [TsmColorHex]
        [Display(Name = "Time Text", Order = -1, GroupName = "Colors", Description = "Color of all times when Time Color By Side is off.")]
        public string TimeTextColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Above Ask - Text", Order = 0, GroupName = "Colors")]
        public string AboveAskText { get; set; }

        [TsmColorHex]
        [Display(Name = "Above Ask - Background", Order = 1, GroupName = "Colors")]
        public string AboveAskBack { get; set; }

        [TsmColorHex]
        [Display(Name = "At Ask - Text", Order = 2, GroupName = "Colors")]
        public string AtAskText { get; set; }

        [TsmColorHex]
        [Display(Name = "At Ask - Background", Order = 3, GroupName = "Colors", Description = "#00000000 = no background.")]
        public string AtAskBack { get; set; }

        [TsmColorHex]
        [Display(Name = "Between (buy side) - Text", Order = 4, GroupName = "Colors",
            Description = "Between prints whose side (tick rule) is a buy. Also used for buy prints without bid / ask data.")]
        public string BetweenBuyText { get; set; }

        [TsmColorHex]
        [Display(Name = "Between (sell side) - Text", Order = 4, GroupName = "Colors",
            Description = "Between prints whose side (tick rule) is a sell. Also used for sell prints without bid / ask data.")]
        public string BetweenSellText { get; set; }

        [TsmColorHex]
        [Display(Name = "Between - Background", Order = 5, GroupName = "Colors", Description = "#00000000 = no background.")]
        public string BetweenBack { get; set; }

        [TsmColorHex]
        [Display(Name = "At Bid - Text", Order = 6, GroupName = "Colors")]
        public string AtBidText { get; set; }

        [TsmColorHex]
        [Display(Name = "At Bid - Background", Order = 7, GroupName = "Colors", Description = "#00000000 = no background.")]
        public string AtBidBack { get; set; }

        [TsmColorHex]
        [Display(Name = "Below Bid - Text", Order = 8, GroupName = "Colors")]
        public string BelowBidText { get; set; }

        [TsmColorHex]
        [Display(Name = "Below Bid - Background", Order = 9, GroupName = "Colors")]
        public string BelowBidBack { get; set; }

        // ===== Panel =====
        [TsmColorHex]
        [Display(Name = "Background Color", Order = 0, GroupName = "Panel")]
        public string BackgroundColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Header + Buttons (TEMP)", Order = 1, GroupName = "Panel",
            Description = "TEMPORARY: one color for the column header background and the D / + / x buttons, to find the right color.")]
        public string HeaderBackColor { get; set; }

        [TsmColorHex]
        [Display(Name = "Header + Buttons Border (TEMP)", Order = 1, GroupName = "Panel",
            Description = "TEMPORARY: one color for the header borders (top, bottom, column separators) and the borders of the D / + / x buttons.")]
        public string HeaderBorderColor { get; set; }

        [Range(0, 5)]
        [Display(Name = "Header + Buttons Border Width (TEMP)", Order = 1, GroupName = "Panel",
            Description = "TEMPORARY: width of the header borders and of the B / S / D / + / x button borders. 0 = no border.")]
        public double HeaderBorderWidth { get; set; }

        [TsmColorHex]
        [Display(Name = "Header Text", Order = 2, GroupName = "Panel")]
        public string HeaderTextColor { get; set; }

        [Display(Name = "Font", Order = 3, GroupName = "Panel")]
        public string FontFamilyName { get; set; }

        [Range(6, 40)]
        [Display(Name = "Font Size", Order = 4, GroupName = "Panel")]
        public double FontSize { get; set; }

        [Display(Name = "Bold", Order = 5, GroupName = "Panel")]
        public bool FontBold { get; set; }

        [Range(0, 10)]
        [Display(Name = "Row Padding (px)", Order = 6, GroupName = "Panel", Description = "Extra space above and below the text of each row.")]
        public double RowPadding { get; set; }

        [Display(Name = "Always On Top", Order = 7, GroupName = "Panel")]
        public bool AlwaysOnTop { get; set; }

        // ---- helpers ----
        public string ToXml()
        {
            var ser = new XmlSerializer(typeof(TsmSettings));
            using (var sw = new StringWriter(CultureInfo.InvariantCulture))
            {
                ser.Serialize(sw, this);
                return sw.ToString();
            }
        }

        public static TsmSettings FromXml(string xml)
        {
            try
            {
                var ser = new XmlSerializer(typeof(TsmSettings));
                using (var sr = new StringReader(xml))
                    return (TsmSettings)ser.Deserialize(sr);
            }
            catch
            {
                return new TsmSettings();
            }
        }

        public TsmSettings Clone()
        {
            return FromXml(ToXml());
        }

        public bool NeedsReload(TsmSettings other)
        {
            return other == null || MinutesToLoad != other.MinutesToLoad;
        }

        public bool Shows(TsmPrintPosition pos)
        {
            switch (pos)
            {
                case TsmPrintPosition.AboveAsk: return ShowAboveAsk;
                case TsmPrintPosition.AtAsk: return ShowAtAsk;
                case TsmPrintPosition.AtBid: return ShowAtBid;
                case TsmPrintPosition.BelowBid: return ShowBelowBid;
                default: return ShowBetween;    // Between and Unknown
            }
        }

        // ---- templates: Documents\NinjaTrader 8\templates\TimeSalesMulti\<name>.xml ----
        public const string DefaultTemplate = "Default";

        public static string TemplateDir
        {
            get { return Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "templates", "TimeSalesMulti"); }
        }

        private static string TemplatePath(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return Path.Combine(TemplateDir, name.Trim() + ".xml");
        }

        public static List<string> ListTemplates()
        {
            try
            {
                if (!Directory.Exists(TemplateDir))
                    return new List<string>();
                return Directory.GetFiles(TemplateDir, "*.xml")
                    .Select(Path.GetFileNameWithoutExtension)
                    .OrderBy(n => n == DefaultTemplate ? "" : n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        public static bool TemplateExists(string name)
        {
            return File.Exists(TemplatePath(name));
        }

        public void SaveTemplate(string name)
        {
            Directory.CreateDirectory(TemplateDir);
            File.WriteAllText(TemplatePath(name), ToXml());
        }

        public static TsmSettings LoadTemplate(string name)
        {
            try
            {
                string path = TemplatePath(name);
                if (!File.Exists(path))
                    return null;
                var ser = new XmlSerializer(typeof(TsmSettings));
                using (var sr = new StringReader(File.ReadAllText(path)))
                    return (TsmSettings)ser.Deserialize(sr);
            }
            catch
            {
                return null;
            }
        }

        public static void DeleteTemplate(string name)
        {
            try { File.Delete(TemplatePath(name)); }
            catch { }
        }
    }

    // =========================================================================
    //  ENGINE: every print, one entry each (thread safe through Sync)
    // =========================================================================
    public class TsmEngine
    {
        public class Print
        {
            public long Seq;
            public DateTime Time;
            public double Price;
            public double Size;
            public int Side;                // 1 = buy, -1 = sell (tick rule for between / unknown)
            public TsmPrintPosition Pos;
        }

        public readonly object Sync = new object();

        public List<Print> Prints = new List<Print>();
        public int LastBarIndex = -1;
        public bool HistoryLoaded;
        public volatile int Version;
        public volatile int ResetCount;        // changes on every reload: paused views go back to live
        public int MaxPrints = 5000;

        private long nextSeq;
        private double lastPrice;
        private int lastSide = 1;

        // call inside lock
        public void Reset(int maxPrints)
        {
            MaxPrints = Math.Max(500, maxPrints);
            Prints = new List<Print>();
            LastBarIndex = -1;
            HistoryLoaded = false;
            nextSeq = 0;
            lastPrice = 0;
            lastSide = 1;
            ResetCount++;
            Version++;
        }

        // call inside lock
        public void Process(DateTime t, double price, double volume, double ask, double bid)
        {
            TsmPrintPosition pos = PositionOf(price, ask, bid);
            int side = pos == TsmPrintPosition.Between || pos == TsmPrintPosition.Unknown
                ? TickRule(price)
                : ((int)pos > 0 ? 1 : -1);
            lastPrice = price;
            lastSide = side;
            if (volume <= 0)
                return;

            Prints.Add(new Print
            {
                Seq = nextSeq++,
                Time = t,
                Price = price,
                Size = volume,
                Side = side,
                Pos = pos
            });

            // trim in blocks, not on every print
            if (Prints.Count > MaxPrints + MaxPrints / 10)
                Prints.RemoveRange(0, Prints.Count - MaxPrints);

            Version++;
        }

        private static TsmPrintPosition PositionOf(double price, double ask, double bid)
        {
            if (!(ask > 0 && bid > 0 && ask > bid))
                return TsmPrintPosition.Unknown;
            const double eps = 1e-9;
            if (price > ask + eps) return TsmPrintPosition.AboveAsk;
            if (price >= ask - eps) return TsmPrintPosition.AtAsk;
            if (price < bid - eps) return TsmPrintPosition.BelowBid;
            if (price <= bid + eps) return TsmPrintPosition.AtBid;
            return TsmPrintPosition.Between;
        }

        private int TickRule(double price)
        {
            return lastPrice == 0 ? lastSide
                : price > lastPrice ? 1
                : price < lastPrice ? -1
                : lastSide;
        }

        // call inside lock: last index with Seq <= seq (-1 if none)
        public int IndexAtOrBefore(long seq)
        {
            int lo = 0, hi = Prints.Count - 1, ans = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Prints[mid].Seq <= seq) { ans = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return ans;
        }
    }

    // =========================================================================
    //  VIEW: one tape column (UI thread)
    // =========================================================================
    public class TsmTapeView : FrameworkElement
    {
        private enum Col { Time, Price, Size }

        public TsmSettings Settings;
        public TsmEngine Engine;
        public TsmSideFilter Filter = TsmSideFilter.All;   // per column: ready for buys-only / sells-only tapes
        public string Status;                              // shown in the middle when not null
        public Func<double, string> PriceFormatter;
        public event EventHandler SettingsRequested;

        private long anchorSeq = -1;                       // -1 = live, otherwise the newest print shown (paused)
        private int lastVersion = -1;
        private int lastReset = -1;
        private bool dirty = true;
        private Rect pausedRect = Rect.Empty;

        // column layout of the last render + header drag state
        private List<Col> layoutCols = new List<Col>();
        private double[] layoutXs = new double[0], layoutWidths = new double[0], layoutAuto = new double[0];
        private double layoutHeaderH;
        private int dragCol = -1;
        private double dragStartX, dragStartW;
        private const double EdgeGrip = 4, MinColWidth = 20;

        // index: 0 above ask, 1 at ask, 2 between buy, 3 at bid, 4 below bid, 5 between sell
        private readonly Brush[] fore = new Brush[6];
        private readonly Brush[] back = new Brush[6];
        private Brush timeBrush, bigBuyBrush, bigSellBrush, bigTextBrush;
        private Brush bgBrush, headerBgBrush, headerTextBrush, pausedBrush, pausedBgBrush;
        private Pen headerLinePen;
        private Typeface typeface, bigTypeface;
        private double fontSize;

        public TsmTapeView(TsmSettings settings, TsmEngine engine)
        {
            Settings = settings;
            Engine = engine;
            ClipToBounds = true;
            Focusable = true;
            BuildResources();

            MouseMove += (s, e) =>
            {
                Point p = e.GetPosition(this);
                if (dragCol >= 0)
                {
                    SetColWidth(layoutCols[dragCol], Math.Max(MinColWidth, Math.Round(dragStartW + p.X - dragStartX)));
                    InvalidateVisual();
                    return;
                }
                Cursor = HeaderEdgeAt(p) >= 0 ? Cursors.SizeWE : null;
            };
            MouseLeftButtonUp += (s, e) =>
            {
                if (dragCol >= 0)
                {
                    dragCol = -1;
                    ReleaseMouseCapture();
                    e.Handled = true;
                }
            };
            LostMouseCapture += (s, e) => dragCol = -1;
            MouseLeftButtonDown += (s, e) =>
            {
                Focus();

                // header edge: drag = resize the column, double-click = back to auto width
                int edge = HeaderEdgeAt(e.GetPosition(this));
                if (edge >= 0)
                {
                    e.Handled = true;
                    if (e.ClickCount > 1)
                    {
                        SetColWidth(layoutCols[edge], 0);
                        InvalidateVisual();
                        return;
                    }
                    dragCol = edge;
                    dragStartX = e.GetPosition(this).X;
                    dragStartW = layoutWidths[edge];
                    CaptureMouse();
                    return;
                }

                if (e.ClickCount > 1)
                {
                    if (SettingsRequested != null)
                    {
                        e.Handled = true;
                        SettingsRequested(this, EventArgs.Empty);
                    }
                    return;
                }
                if (anchorSeq >= 0 && !pausedRect.IsEmpty && pausedRect.Contains(e.GetPosition(this)))
                {
                    e.Handled = true;
                    GoLive();
                }
            };
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.End || e.Key == Key.Escape)
                {
                    e.Handled = true;
                    GoLive();
                }
            };
            MouseWheel += (s, e) =>
            {
                e.Handled = true;
                int amount = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 20 : 3;
                Scroll(e.Delta < 0 ? amount : -amount);   // wheel down = older
            };
        }

        public bool IsPaused { get { return anchorSeq >= 0; } }

        // index of the column whose right edge is under the mouse (header only), -1 if none
        private int HeaderEdgeAt(Point p)
        {
            if (p.Y < 0 || p.Y > layoutHeaderH)
                return -1;
            for (int c = layoutCols.Count - 1; c >= 0; c--)
                if (Math.Abs(p.X - (layoutXs[c] + layoutWidths[c])) <= EdgeGrip)
                    return c;
            return -1;
        }

        private double GetColWidth(Col c)
        {
            return c == Col.Time ? Settings.TimeWidth : c == Col.Price ? Settings.PriceWidth : Settings.SizeWidth;
        }

        private void SetColWidth(Col c, double w)
        {
            if (c == Col.Time) Settings.TimeWidth = w;
            else if (c == Col.Price) Settings.PriceWidth = w;
            else Settings.SizeWidth = w;
        }

        public void GoLive()
        {
            anchorSeq = -1;
            InvalidateVisual();
        }

        public void Tick()
        {
            int rc = Engine.ResetCount;
            if (rc != lastReset)
            {
                lastReset = rc;
                anchorSeq = -1;     // the feed was reloaded: old positions mean nothing
                dirty = true;
            }
            int v = Engine.Version;
            if (v != lastVersion || dirty)
            {
                lastVersion = v;
                dirty = false;
                InvalidateVisual();
            }
        }

        public void BuildResources()
        {
            var s = Settings;
            FontFamily family;
            try { family = new FontFamily(string.IsNullOrWhiteSpace(s.FontFamilyName) ? "Arial" : s.FontFamilyName); }
            catch { family = new FontFamily("Arial"); }
            typeface = new Typeface(family, FontStyles.Normal, s.FontBold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            bigTypeface = s.BigBold ? new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal) : typeface;
            fontSize = Math.Max(6, s.FontSize);

            fore[0] = Solid(Hex(s.AboveAskText, Colors.Black));
            back[0] = SolidOrNull(Hex(s.AboveAskBack, Color.FromRgb(0x1B, 0x88, 0xF4)));
            fore[1] = Solid(Hex(s.AtAskText, Color.FromRgb(0x1B, 0x88, 0xF4)));
            back[1] = SolidOrNull(Hex(s.AtAskBack, Colors.Transparent));
            fore[2] = Solid(Hex(s.BetweenBuyText, Color.FromArgb(0x99, 0x1B, 0x88, 0xF4)));
            back[2] = SolidOrNull(Hex(s.BetweenBack, Colors.Transparent));
            fore[5] = Solid(Hex(s.BetweenSellText, Color.FromArgb(0x99, 0xA5, 0x2A, 0x2A)));
            back[5] = back[2];
            fore[3] = Solid(Hex(s.AtBidText, Color.FromRgb(0xA5, 0x2A, 0x2A)));
            back[3] = SolidOrNull(Hex(s.AtBidBack, Colors.Transparent));
            fore[4] = Solid(Hex(s.BelowBidText, Colors.Black));
            back[4] = SolidOrNull(Hex(s.BelowBidBack, Color.FromRgb(0xB8, 0x2B, 0x2B)));

            timeBrush = Solid(Hex(s.TimeTextColor, Color.FromRgb(0x9A, 0x9A, 0x9A)));
            bigBuyBrush = SolidOrNull(Hex(s.BigBuyBack, Color.FromRgb(0x6B, 0xAC, 0xED)));
            bigSellBrush = SolidOrNull(Hex(s.BigSellBack, Color.FromRgb(0xFF, 0x6A, 0x4A)));
            bigTextBrush = Solid(Hex(s.BigText, Colors.Black));
            bgBrush = Solid(Hex(s.BackgroundColor, Color.FromRgb(0x14, 0x14, 0x14)));
            headerBgBrush = Solid(Hex(s.HeaderBackColor, Color.FromRgb(0x16, 0x18, 0x1D)));
            Color ht = Hex(s.HeaderTextColor, Colors.LightGray);
            headerTextBrush = Solid(ht);
            headerLinePen = s.HeaderBorderWidth > 0
                ? new Pen(Solid(Hex(s.HeaderBorderColor, Colors.Black)), s.HeaderBorderWidth)
                : null;
            if (headerLinePen != null)
                headerLinePen.Freeze();
            pausedBrush = Solid(Color.FromRgb(0xFF, 0xB3, 0x00));
            pausedBgBrush = Solid(Color.FromArgb(0x40, 0xFF, 0xB3, 0x00));

            dirty = true;
            InvalidateVisual();
        }

        private static int PosIndex(TsmEngine.Print p)
        {
            switch (p.Pos)
            {
                case TsmPrintPosition.AboveAsk: return 0;
                case TsmPrintPosition.AtAsk: return 1;
                case TsmPrintPosition.AtBid: return 3;
                case TsmPrintPosition.BelowBid: return 4;
                default: return p.Side > 0 ? 2 : 5;     // between / unknown: by side (tick rule)
            }
        }

        private bool Qualifies(TsmEngine.Print p)
        {
            if (p.Size <= 0 || p.Size < Settings.FilterMinSize || !Settings.Shows(p.Pos))
                return false;
            if (Filter == TsmSideFilter.BuysOnly) return p.Side > 0;
            if (Filter == TsmSideFilter.SellsOnly) return p.Side < 0;
            return true;
        }

        // call inside lock: index of the newest print to draw
        private int StartIndex(TsmEngine eng)
        {
            int n = eng.Prints.Count;
            if (anchorSeq < 0 || n == 0)
                return n - 1;
            int idx = eng.IndexAtOrBefore(anchorSeq);
            return idx < 0 ? 0 : idx;
        }

        // steps > 0 = older, < 0 = newer (counted in visible rows)
        private void Scroll(int steps)
        {
            var eng = Engine;
            lock (eng.Sync)
            {
                var list = eng.Prints;
                int n = list.Count;
                if (n == 0) return;

                int i = StartIndex(eng);
                while (i > 0 && !Qualifies(list[i])) i--;

                if (steps > 0)
                {
                    int moved = 0, j = i;
                    for (int k = i - 1; k >= 0 && moved < steps; k--)
                        if (Qualifies(list[k])) { j = k; moved++; }
                    if (moved > 0)
                        anchorSeq = list[j].Seq;
                }
                else
                {
                    int need = -steps, moved = 0, j = i;
                    for (int k = i + 1; k < n && moved < need; k++)
                        if (Qualifies(list[k])) { j = k; moved++; }

                    bool newerExists = false;
                    for (int k = j + 1; k < n; k++)
                        if (Qualifies(list[k])) { newerExists = true; break; }

                    anchorSeq = newerExists ? list[j].Seq : -1;
                }
            }
            InvalidateVisual();
        }

        private string FormatPrice(double p)
        {
            return PriceFormatter != null ? PriceFormatter(p) : p.ToString(CultureInfo.InvariantCulture);
        }

        protected override void OnRender(DrawingContext dc)
        {
            pausedRect = Rect.Empty;

            double W = ActualWidth, H = ActualHeight;
            if (W <= 0 || H <= 0 || typeface == null) return;
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var s = Settings;

            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, W, H));

            const double cellPad = 4;
            double lineH = Text("0", headerTextBrush, dpi).Height;
            double rowH = Math.Ceiling(lineH + 2 * Math.Max(0, s.RowPadding));
            double headerH = Math.Ceiling(lineH + 6);
            string timeFmt = s.ShowMilliseconds ? "HH:mm:ss.fff" : "HH:mm:ss";

            // ---- columns ----
            var cols = new List<Col>();
            if (s.ShowTime) cols.Add(Col.Time);
            if (s.ShowPrice) cols.Add(Col.Price);
            if (s.ShowSize) cols.Add(Col.Size);
            if (cols.Count == 0) cols.Add(Col.Price);

            double samplePrice = 0;
            lock (Engine.Sync)
                if (Engine.Prints.Count > 0)
                    samplePrice = Engine.Prints[Engine.Prints.Count - 1].Price;

            var widths = new double[cols.Count];
            var autoWidths = new double[cols.Count];
            for (int c = 0; c < cols.Count; c++)
            {
                double w;
                switch (cols[c])
                {
                    case Col.Time:
                        w = Math.Max(Text("Time", headerTextBrush, dpi).Width,
                                     Text(s.ShowMilliseconds ? "00:00:00.000" : "00:00:00", headerTextBrush, dpi).Width);
                        break;
                    case Col.Price:
                        w = Math.Max(Text("Price", headerTextBrush, dpi).Width,
                                     Text(FormatPrice(samplePrice) + "0", headerTextBrush, dpi).Width);
                        break;
                    default:
                        w = Math.Max(Text("Size", headerTextBrush, dpi).Width, Text("00000", headerTextBrush, dpi).Width);
                        break;
                }
                autoWidths[c] = w + 2 * cellPad;
                double set = GetColWidth(cols[c]);
                widths[c] = set > 0 ? set : autoWidths[c];
            }
            var xs = new double[cols.Count];
            double xAcc = 0;
            for (int c = 0; c < cols.Count; c++)
            {
                xs[c] = xAcc;
                xAcc += widths[c];
            }

            // remembered for the header drag
            layoutCols = cols;
            layoutXs = xs;
            layoutWidths = widths;
            layoutAuto = autoWidths;
            layoutHeaderH = headerH;

            // ---- header ----
            dc.DrawRectangle(headerBgBrush, null, new Rect(0, 0, W, headerH));
            for (int c = 0; c < cols.Count; c++)
            {
                string title = cols[c] == Col.Time ? "Time" : cols[c] == Col.Price ? "Price" : "Size";
                var ft = Text(title, headerTextBrush, dpi);
                dc.DrawText(ft, new Point(xs[c] + cellPad, (headerH - ft.Height) / 2));   // titles always left aligned
                if (headerLinePen != null)
                {
                    double ex = Math.Round(xs[c] + widths[c]) - headerLinePen.Thickness / 2;
                    dc.DrawLine(headerLinePen, new Point(ex, 0), new Point(ex, headerH));
                }
            }
            if (headerLinePen != null)
            {
                double hw = headerLinePen.Thickness / 2;
                dc.DrawLine(headerLinePen, new Point(0, hw), new Point(W, hw));                       // top border
                dc.DrawLine(headerLinePen, new Point(0, headerH - hw), new Point(W, headerH - hw));   // bottom border
            }

            if (Status != null)
            {
                DrawCentered(dc, Status, W, H, dpi);
                return;
            }

            double y = headerH;

            // paused strip (click = live)
            if (anchorSeq >= 0)
            {
                pausedRect = new Rect(0, y, W, rowH + 2);
                dc.DrawRectangle(pausedBgBrush, null, pausedRect);
                var ft = Text("PAUSED  ▶ live", pausedBrush, dpi);
                dc.DrawText(ft, new Point(Math.Max(cellPad, (W - ft.Width) / 2), y + (pausedRect.Height - ft.Height) / 2));
                y += pausedRect.Height;
            }

            var eng = Engine;
            lock (eng.Sync)
            {
                var list = eng.Prints;
                if (list.Count == 0)
                {
                    DrawCentered(dc, eng.HistoryLoaded ? "waiting for prints..." : "loading...", W, H, dpi);
                    return;
                }

                dc.PushClip(new RectangleGeometry(new Rect(0, y, W, Math.Max(0, H - y))));

                for (int i = StartIndex(eng); i >= 0 && y < H; i--)
                {
                    var p = list[i];
                    if (!Qualifies(p)) continue;

                    int pi = PosIndex(p);
                    bool big = s.HighlightBig && p.Size >= s.BigSize;
                    Brush rowBack = big ? (p.Side > 0 ? bigBuyBrush : bigSellBrush) : back[pi];
                    Brush rowFore = big ? bigTextBrush : fore[pi];
                    if (rowBack != null)
                        dc.DrawRectangle(rowBack, null, new Rect(0, y, W, rowH));

                    for (int c = 0; c < cols.Count; c++)
                    {
                        string txt = cols[c] == Col.Time ? p.Time.ToString(timeFmt, CultureInfo.InvariantCulture)
                            : cols[c] == Col.Price ? FormatPrice(p.Price)
                            : FormatSize(p.Size);
                        Brush fg = cols[c] == Col.Time && !s.TimeColorBySide ? timeBrush : rowFore;
                        var ft = big
                            ? new FormattedText(txt, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bigTypeface, fontSize, fg, dpi)
                            : Text(txt, fg, dpi);
                        DrawCell(dc, ft, cols[c], xs[c], widths[c], y, rowH, cellPad);
                    }
                    y += rowH;
                }

                dc.Pop();
            }
        }

        // time left aligned, price and size right aligned (like the NT Time & Sales)
        private static void DrawCell(DrawingContext dc, FormattedText ft, Col col, double x, double w, double y, double h, double pad)
        {
            double tx = col == Col.Time ? x + pad : x + w - pad - ft.Width;
            dc.DrawText(ft, new Point(tx, y + (h - ft.Height) / 2));
        }

        private void DrawCentered(DrawingContext dc, string msg, double W, double H, double dpi)
        {
            var ft = Text(msg, headerTextBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(4, (W - ft.Width) / 2), (H - ft.Height) / 2));
        }

        // ---- helpers ----
        private FormattedText Text(string str, Brush b, double dpi)
        {
            return new FormattedText(str ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize, b, dpi);
        }

        private static string FormatSize(double v)
        {
            return v.ToString(v == Math.Floor(v) ? "0" : "0.####", CultureInfo.InvariantCulture);
        }

        public static Color Hex(string hex, Color fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex))
                    return (Color)ColorConverter.ConvertFromString(hex.Trim());
            }
            catch { }
            return fallback;
        }

        private static SolidColorBrush Solid(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        // fully transparent = no background drawn
        private static SolidColorBrush SolidOrNull(Color c)
        {
            return c.A == 0 ? null : Solid(c);
        }
    }

    // =========================================================================
    //  COLOR PICKER (saturation / brightness square + hue bar + opacity + hex)
    // =========================================================================
    public class TsmColorPicker : NTWindow
    {
        private const double SvW = 240, SvH = 170, HueW = 22;

        private double hue, sat, val;
        private byte alpha;
        private bool updating;
        private string result;

        private readonly Border svBase;
        private readonly Canvas svMarker, hueMarker;
        private readonly Slider opacity;
        private readonly TextBlock opacityText;
        private readonly Border preview;
        private readonly TextBox hexBox;

        public static string Pick(Window owner, string currentHex)
        {
            var dlg = new TsmColorPicker(TsmTapeView.Hex(currentHex, Colors.White)) { Owner = owner };
            dlg.ShowDialog();
            return dlg.result;
        }

        private TsmColorPicker(Color start)
        {
            Caption = "Pick a Color";
            Width = SvW + HueW + 60;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new StackPanel { Margin = new Thickness(10) };

            var svHost = new Grid { Width = SvW, Height = SvH, Cursor = Cursors.Cross, ClipToBounds = true };
            svBase = new Border();
            var whiteLayer = new Border
            {
                Background = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), new Point(0, 0), new Point(1, 0))
            };
            var blackLayer = new Border
            {
                Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, new Point(0, 0), new Point(0, 1))
            };
            svMarker = new Canvas { IsHitTestVisible = false };
            svMarker.Children.Add(new System.Windows.Shapes.Ellipse { Width = 14, Height = 14, Stroke = Brushes.Black, StrokeThickness = 1 });
            var inner = new System.Windows.Shapes.Ellipse { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2 };
            Canvas.SetLeft(inner, 1);
            Canvas.SetTop(inner, 1);
            svMarker.Children.Add(inner);
            var svCanvas = new Canvas { IsHitTestVisible = false };
            svCanvas.Children.Add(svMarker);

            svHost.Children.Add(svBase);
            svHost.Children.Add(whiteLayer);
            svHost.Children.Add(blackLayer);
            svHost.Children.Add(svCanvas);
            AttachDrag(svHost, p =>
            {
                sat = Clamp01(p.X / SvW);
                val = 1 - Clamp01(p.Y / SvH);
                UpdateAll(false);
            });

            var hueBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            Color[] stops = { Colors.Red, Colors.Yellow, Colors.Lime, Colors.Cyan, Colors.Blue, Colors.Magenta, Colors.Red };
            for (int i = 0; i < stops.Length; i++)
                hueBrush.GradientStops.Add(new GradientStop(stops[i], i / 6.0));

            var hueHost = new Grid { Width = HueW, Height = SvH, Cursor = Cursors.Hand, Margin = new Thickness(10, 0, 0, 0) };
            hueHost.Children.Add(new Border { Background = hueBrush, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) });
            hueMarker = new Canvas { IsHitTestVisible = false };
            hueMarker.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = HueW + 6,
                Height = 5,
                Fill = Brushes.White,
                Stroke = Brushes.Black,
                StrokeThickness = 1
            });
            var hueCanvas = new Canvas { IsHitTestVisible = false };
            hueCanvas.Children.Add(hueMarker);
            hueHost.Children.Add(hueCanvas);
            AttachDrag(hueHost, p =>
            {
                hue = Clamp01(p.Y / SvH) * 360;
                if (hue >= 360) hue = 359.999;
                UpdateAll(false);
            });

            var top = new StackPanel { Orientation = Orientation.Horizontal };
            top.Children.Add(svHost);
            top.Children.Add(hueHost);
            root.Children.Add(top);

            preview = new Border
            {
                Width = SvW,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0),
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1)
            };
            root.Children.Add(preview);

            var opRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var opLabel = new TextBlock { Text = "Opacity", Width = 60, VerticalAlignment = VerticalAlignment.Center };
            opacityText = new TextBlock { Width = 40, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            opacity = new Slider { Minimum = 0, Maximum = 255, IsSnapToTickEnabled = true, TickFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            opacity.ValueChanged += (s, e) =>
            {
                if (updating) return;
                alpha = (byte)opacity.Value;
                UpdateAll(false);
            };
            DockPanel.SetDock(opLabel, Dock.Left);
            DockPanel.SetDock(opacityText, Dock.Right);
            opRow.Children.Add(opLabel);
            opRow.Children.Add(opacityText);
            opRow.Children.Add(opacity);
            root.Children.Add(opRow);

            var hexRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var hexLabel = new TextBlock { Text = "Hex", Width = 60, VerticalAlignment = VerticalAlignment.Center };
            hexBox = new TextBox { VerticalContentAlignment = VerticalAlignment.Center };
            hexBox.TextChanged += (s, e) =>
            {
                if (updating) return;
                try { SetFromColor((Color)ColorConverter.ConvertFromString(hexBox.Text.Trim()), true); }
                catch { }
            };
            DockPanel.SetDock(hexLabel, Dock.Left);
            hexRow.Children.Add(hexLabel);
            hexRow.Children.Add(hexBox);
            root.Children.Add(hexRow);

            var ok = new Button { Content = "OK", MinWidth = 70, Margin = new Thickness(4), IsDefault = true };
            var cancel = new Button { Content = "Cancel", MinWidth = 70, Margin = new Thickness(4), IsCancel = true };
            ok.Click += (s, e) => { result = ToHex(CurrentColor()); Close(); };
            cancel.Click += (s, e) => Close();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);

            Content = root;
            SetFromColor(start, false);
        }

        private static void AttachDrag(Grid host, Action<Point> pick)
        {
            host.Background = Brushes.Transparent;
            host.MouseLeftButtonDown += (s, e) =>
            {
                host.CaptureMouse();
                pick(e.GetPosition(host));
                e.Handled = true;
            };
            host.MouseMove += (s, e) =>
            {
                if (host.IsMouseCaptured)
                    pick(e.GetPosition(host));
            };
            host.MouseLeftButtonUp += (s, e) =>
            {
                if (host.IsMouseCaptured)
                    host.ReleaseMouseCapture();
            };
        }

        private void SetFromColor(Color c, bool fromHex)
        {
            double h, s, v;
            ToHsv(c, out h, out s, out v);
            if (h >= 0) hue = h;
            sat = s;
            val = v;
            alpha = c.A;
            UpdateAll(fromHex);
        }

        private Color CurrentColor()
        {
            return FromHsv(alpha, hue, sat, val);
        }

        private void UpdateAll(bool fromHex)
        {
            updating = true;
            Color c = CurrentColor();

            svBase.Background = new SolidColorBrush(FromHsv(255, hue, 1, 1));
            Canvas.SetLeft(svMarker, sat * SvW - 7);
            Canvas.SetTop(svMarker, (1 - val) * SvH - 7);
            Canvas.SetLeft(hueMarker, -3);
            Canvas.SetTop(hueMarker, hue / 360 * SvH - 2.5);

            preview.Background = new SolidColorBrush(c);
            opacity.Value = alpha;
            opacityText.Text = Math.Round(alpha / 255.0 * 100) + "%";
            if (!fromHex)
                hexBox.Text = ToHex(c);

            updating = false;
        }

        private static double Clamp01(double x)
        {
            return x < 0 ? 0 : x > 1 ? 1 : x;
        }

        private static string ToHex(Color c)
        {
            return string.Format("#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);
        }

        private static Color FromHsv(byte a, double h, double s, double v)
        {
            double c = v * s;
            double hp = (h % 360) / 60;
            double x = c * (1 - Math.Abs(hp % 2 - 1));
            double r = 0, g = 0, b = 0;
            if (hp < 1) { r = c; g = x; }
            else if (hp < 2) { r = x; g = c; }
            else if (hp < 3) { g = c; b = x; }
            else if (hp < 4) { g = x; b = c; }
            else if (hp < 5) { r = x; b = c; }
            else { r = c; b = x; }
            double m = v - c;
            return Color.FromArgb(a,
                (byte)Math.Round((r + m) * 255),
                (byte)Math.Round((g + m) * 255),
                (byte)Math.Round((b + m) * 255));
        }

        private static void ToHsv(Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double d = max - min;

            v = max;
            s = max <= 0 ? 0 : d / max;

            if (d == 0) h = -1;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0 && d != 0) h += 360;
        }
    }

    // =========================================================================
    //  SETTINGS DIALOG (built from the [Display] attributes of TsmSettings)
    // =========================================================================
    public class TsmSettingsWindow : NTWindow
    {
        private TsmSettings edit;
        private readonly Action<TsmSettings> apply;
        private readonly List<Func<string>> commits = new List<Func<string>>();
        private readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        private static readonly string[] GroupOrder = { "Data", "Columns", "Prints", "Big Prints", "Colors", "Panel", "Market Pulse", "Speed" };

        public TsmSettingsWindow(TsmSettings current, Action<TsmSettings> apply)
        {
            Caption = "Time & Sales Multi - Settings";
            Width = 470;
            Height = 680;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            edit = current.Clone();
            this.apply = apply;

            BuildEditors();

            var templateBtn = new Button { Content = "Template ▾", MinWidth = 90, Margin = new Thickness(4) };
            templateBtn.Click += (s, e) => ShowTemplateMenu(templateBtn);

            var ok = new Button { Content = "OK", MinWidth = 70, Margin = new Thickness(4), IsDefault = true };
            var cancel = new Button { Content = "Cancel", MinWidth = 70, Margin = new Thickness(4), IsCancel = true };
            var applyBtn = new Button { Content = "Apply", MinWidth = 70, Margin = new Thickness(4) };
            ok.Click += (s, e) => { if (Commit()) Close(); };
            applyBtn.Click += (s, e) => Commit();
            cancel.Click += (s, e) => Close();

            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(ok);
            right.Children.Add(cancel);
            right.Children.Add(applyBtn);

            var bar = new DockPanel { Margin = new Thickness(6) };
            DockPanel.SetDock(templateBtn, Dock.Left);
            bar.Children.Add(templateBtn);
            bar.Children.Add(right);

            var root = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(scroll);
            Content = root;
        }

        private void BuildEditors()
        {
            commits.Clear();

            var grid = new Grid { Margin = new Thickness(10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var props = typeof(TsmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => new { P = p, D = p.GetCustomAttribute<DisplayAttribute>() })
                .Where(x => x.D != null)
                .ToList();

            int row = 0;
            foreach (string group in GroupOrder)
            {
                var items = props.Where(x => x.D.GetGroupName() == group).OrderBy(x => x.D.GetOrder() ?? 0).ToList();
                if (items.Count == 0) continue;

                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var header = new TextBlock
                {
                    Text = group,
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(0, row == 0 ? 0 : 12, 0, 4)
                };
                Grid.SetRow(header, row);
                Grid.SetColumnSpan(header, 2);
                grid.Children.Add(header);
                row++;

                foreach (var it in items)
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    var label = new TextBlock
                    {
                        Text = it.D.GetName(),
                        ToolTip = it.D.GetDescription(),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 2, 6, 2)
                    };
                    Grid.SetRow(label, row);
                    grid.Children.Add(label);

                    FrameworkElement editor = MakeEditor(it.P, it.D);
                    editor.Margin = new Thickness(0, 2, 0, 2);
                    editor.ToolTip = it.D.GetDescription();
                    Grid.SetRow(editor, row);
                    Grid.SetColumn(editor, 1);
                    grid.Children.Add(editor);
                    row++;
                }
            }

            scroll.Content = grid;
        }

        private bool ReadEditors()
        {
            var errors = commits.Select(c => c()).Where(e => e != null).ToList();
            if (errors.Count > 0)
            {
                MessageBox.Show(string.Join("\n", errors), "Time & Sales Multi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        private bool Commit()
        {
            if (!ReadEditors())
                return false;
            apply(edit.Clone());
            return true;
        }

        // ---- templates ----
        private void ShowTemplateMenu(Button anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };

            var save = new MenuItem { Header = "Save as..." };
            save.Click += (s, e) => SaveTemplateAs();
            menu.Items.Add(save);

            var saveDefault = new MenuItem { Header = "Save as default", ToolTip = "New Time & Sales Multi windows start with these settings." };
            saveDefault.Click += (s, e) => SaveTemplate(TsmSettings.DefaultTemplate, true);
            menu.Items.Add(saveDefault);

            menu.Items.Add(new Separator());

            List<string> names = TsmSettings.ListTemplates();

            var load = new MenuItem { Header = "Load", IsEnabled = names.Count > 0 };
            var delete = new MenuItem { Header = "Delete", IsEnabled = names.Count > 0 };
            foreach (string n in names)
            {
                string name = n;
                var li = new MenuItem { Header = name };
                li.Click += (s, e) => LoadTemplate(name);
                load.Items.Add(li);

                var di = new MenuItem { Header = name };
                di.Click += (s, e) => DeleteTemplate(name);
                delete.Items.Add(di);
            }
            menu.Items.Add(load);
            menu.Items.Add(delete);

            menu.IsOpen = true;
        }

        private void SaveTemplateAs()
        {
            string name = AskName();
            if (string.IsNullOrWhiteSpace(name))
                return;
            SaveTemplate(name.Trim(), false);
        }

        private void SaveTemplate(string name, bool isDefault)
        {
            if (!ReadEditors())
                return;

            if (!isDefault && TsmSettings.TemplateExists(name)
                && MessageBox.Show("Template \"" + name + "\" already exists. Overwrite it?", "Time & Sales Multi",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                edit.SaveTemplate(name);
                MessageBox.Show(isDefault
                        ? "Saved as default. New Time & Sales Multi windows will start with these settings."
                        : "Template \"" + name + "\" saved.",
                    "Time & Sales Multi", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not save the template:\n" + ex.Message, "Time & Sales Multi", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void LoadTemplate(string name)
        {
            TsmSettings t = TsmSettings.LoadTemplate(name);
            if (t == null)
            {
                MessageBox.Show("Could not read template \"" + name + "\".", "Time & Sales Multi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            edit = t;
            BuildEditors();
        }

        private void DeleteTemplate(string name)
        {
            if (MessageBox.Show("Delete template \"" + name + "\"?", "Time & Sales Multi",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                TsmSettings.DeleteTemplate(name);
        }

        private string AskName()
        {
            var dlg = new NTWindow
            {
                Caption = "Save Template",
                Width = 320,
                Height = 150,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            var tb = new TextBox { Margin = new Thickness(10, 4, 10, 4) };
            var ok = new Button { Content = "Save", MinWidth = 70, Margin = new Thickness(4), IsDefault = true };
            var cancel = new Button { Content = "Cancel", MinWidth = 70, Margin = new Thickness(4), IsCancel = true };
            string result = null;
            ok.Click += (s, e) => { result = tb.Text; dlg.Close(); };
            cancel.Click += (s, e) => dlg.Close();

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(6) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "Template name:", Margin = new Thickness(10, 10, 10, 0) });
            panel.Children.Add(tb);
            panel.Children.Add(buttons);
            dlg.Content = panel;

            dlg.Loaded += (s, e) => tb.Focus();
            dlg.ShowDialog();
            return result;
        }

        private FrameworkElement MakeEditor(PropertyInfo p, DisplayAttribute d)
        {
            Type t = p.PropertyType;
            string name = d.GetName();
            var range = p.GetCustomAttribute<RangeAttribute>();

            if (t == typeof(bool))
            {
                var cb = new CheckBox { IsChecked = (bool)p.GetValue(edit), VerticalAlignment = VerticalAlignment.Center };
                commits.Add(() => { p.SetValue(edit, cb.IsChecked == true); return null; });
                return cb;
            }

            if (t.IsEnum)
            {
                var combo = new ComboBox { ItemsSource = Enum.GetValues(t), SelectedItem = p.GetValue(edit) };
                commits.Add(() => { if (combo.SelectedItem != null) p.SetValue(edit, combo.SelectedItem); return null; });
                return combo;
            }

            if (t == typeof(int) || t == typeof(double))
            {
                var tb = new TextBox { Text = Convert.ToString(p.GetValue(edit), CultureInfo.CurrentCulture) };
                commits.Add(() =>
                {
                    double v;
                    if (!double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out v)
                        && !double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        return name + ": not a number";
                    if (range != null)
                        v = Math.Max(Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture),
                            Math.Min(Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture), v));
                    if (t == typeof(int))
                        p.SetValue(edit, (int)Math.Round(v));
                    else
                        p.SetValue(edit, v);
                    tb.Text = Convert.ToString(p.GetValue(edit), CultureInfo.CurrentCulture);
                    return null;
                });
                return tb;
            }

            if (t == typeof(string) && p.GetCustomAttribute<TsmColorHexAttribute>() != null)
            {
                var panel = new DockPanel();
                var swatch = new Border
                {
                    Width = 20,
                    Height = 18,
                    Margin = new Thickness(0, 0, 6, 0),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Brushes.Gray,
                    Cursor = Cursors.Hand,
                    ToolTip = "Click to pick a color"
                };
                var tb = new TextBox { Text = (string)p.GetValue(edit) };
                Action refresh = () =>
                {
                    try { swatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(tb.Text.Trim())); }
                    catch { swatch.Background = null; }
                };
                tb.TextChanged += (s, e) => refresh();
                refresh();

                swatch.MouseLeftButtonUp += (s, e) =>
                {
                    string picked = TsmColorPicker.Pick(this, tb.Text);
                    if (picked != null)
                        tb.Text = picked;
                };

                DockPanel.SetDock(swatch, Dock.Left);
                panel.Children.Add(swatch);
                panel.Children.Add(tb);
                commits.Add(() =>
                {
                    try { ColorConverter.ConvertFromString(tb.Text.Trim()); }
                    catch { return name + ": color must be like #FF1B88F4 or a name like Red"; }
                    p.SetValue(edit, tb.Text.Trim());
                    return null;
                });
                return panel;
            }

            var text = new TextBox { Text = Convert.ToString(p.GetValue(edit), CultureInfo.CurrentCulture) };
            commits.Add(() => { p.SetValue(edit, text.Text); return null; });
            return text;
        }
    }

    // =========================================================================
    //  SQUARE BUTTON (B / S / D, + / x): a Border, so the NT skin cannot restyle it
    // =========================================================================
    public class TsmSquareButton : Border
    {
        private readonly TextBlock label;
        private readonly Color color;
        private bool selected, hover;
        private Color? flat;        // plain button (D, +, x): solid background of this color
        private Color flatBorder;

        public event EventHandler Click;

        public TsmSquareButton(string text, Color color, string tip)
        {
            this.color = color;
            Width = 22;
            Height = 22;
            Margin = new Thickness(2, 0, 2, 0);
            CornerRadius = new CornerRadius(0);
            BorderThickness = new Thickness(1);
            Cursor = Cursors.Hand;
            ToolTip = tip;
            label = new TextBlock
            {
                Text = text,
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Child = label;

            MouseEnter += (s, e) => { hover = true; Refresh(); };
            MouseLeave += (s, e) => { hover = false; Refresh(); };
            MouseLeftButtonDown += (s, e) => e.Handled = true;
            MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (Click != null) Click(this, EventArgs.Empty);
            };
            Refresh();
        }

        public bool Selected
        {
            get { return selected; }
            set { selected = value; Refresh(); }
        }

        // plain button with a solid background (no selected / faded states)
        public void SetFlat(Color c, Color border, double borderWidth)
        {
            flat = c;
            flatBorder = border;
            BorderThickness = new Thickness(Math.Max(0, borderWidth));
            Refresh();
        }

        private static Color Lighter(Color c, double k)
        {
            return Color.FromArgb(c.A,
                (byte)(c.R + (255 - c.R) * k),
                (byte)(c.G + (255 - c.G) * k),
                (byte)(c.B + (255 - c.B) * k));
        }

        // selected = full color, white text; not selected = faded color
        private void Refresh()
        {
            if (flat.HasValue)
            {
                Color c = flat.Value;
                Background = new SolidColorBrush(hover ? Lighter(c, 0.12) : c);
                // same border for every button; selected (D) = white text
                BorderBrush = new SolidColorBrush(flatBorder);
                label.Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0));
                return;
            }
            if (selected)
            {
                Background = new SolidColorBrush(color);
                BorderBrush = new SolidColorBrush(color);
                label.Foreground = Brushes.White;
            }
            else
            {
                Background = new SolidColorBrush(Color.FromArgb((byte)(hover ? 0x60 : 0x30), color.R, color.G, color.B));
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, color.R, color.G, color.B));
                label.Foreground = new SolidColorBrush(Color.FromArgb(0xC0, color.R, color.G, color.B));
            }
        }
    }

    // =========================================================================
    //  FEED: one data feed per instrument, shared by every tape of the window on that instrument
    // =========================================================================
    public class TsmFeed
    {
        public readonly Instrument Instrument;
        public readonly TsmEngine Engine = new TsmEngine();
        public int RefCount;
        public int MinutesToLoad;
        public int MaxPrints;

        private BarsRequest request;
        private MarketData marketData;
        private EventHandler<MarketDataEventArgs> mdHandler;
        private double liveAsk, liveBid;
        private volatile int generation;

        private struct LiveTick
        {
            public DateTime Time;
            public double Price, Volume, Ask, Bid;
        }
        private readonly List<LiveTick> pending = new List<LiveTick>();

        public TsmFeed(Instrument inst, int minutesToLoad, int maxPrints)
        {
            Instrument = inst;
            MinutesToLoad = Math.Max(1, minutesToLoad);
            MaxPrints = Math.Max(500, maxPrints);
        }

        // a tape joined or changed its settings: the feed only grows (largest history / largest buffer wins)
        public void Ensure(int minutesToLoad, int maxPrints)
        {
            if (maxPrints > MaxPrints)
            {
                MaxPrints = maxPrints;
                lock (Engine.Sync)
                    Engine.MaxPrints = Math.Max(500, maxPrints);
            }
            if (minutesToLoad > MinutesToLoad)
            {
                MinutesToLoad = minutesToLoad;
                Start();    // reload with the longer history
            }
        }

        public void Start()
        {
            StopRequest();
            int gen = ++generation;
            Instrument inst = Instrument;

            lock (Engine.Sync)
            {
                Engine.Reset(MaxPrints);
                pending.Clear();
                liveAsk = liveBid = 0;
            }

            // realtime first: prints arriving while history loads wait in 'pending'
            var md = new MarketData(inst);
            mdHandler = (s, e) => OnMarketData(e, gen);
            md.Update += mdHandler;
            marketData = md;

            var req = new BarsRequest(inst, DateTime.Now.AddMinutes(-MinutesToLoad), DateTime.Now)
            {
                BarsPeriod = new BarsPeriod { BarsPeriodType = BarsPeriodType.Tick, Value = 1 },
                TradingHours = inst.MasterInstrument.TradingHours
            };
            request = req;

            req.Request((r, errorCode, errorMessage) =>
            {
                if (gen != generation)
                    return;

                if (errorCode != ErrorCode.NoError)
                {
                    lock (Engine.Sync)
                        if (gen == generation)
                            FlushPending(DateTime.MinValue);
                    return;
                }

                ProcessRange(r, 0, r.Bars.Count - 1, gen);

                lock (Engine.Sync)
                {
                    if (gen != generation)
                        return;
                    DateTime lastHist = r.Bars.Count > 0 ? r.Bars.GetTime(r.Bars.Count - 1) : DateTime.MinValue;
                    FlushPending(lastHist);
                }
            });
        }

        public void Stop()
        {
            generation++;
            StopRequest();
        }

        // call inside lock
        private void FlushPending(DateTime lastHistTime)
        {
            foreach (var t in pending)
                if (t.Time > lastHistTime)
                    Engine.Process(t.Time, t.Price, t.Volume, t.Ask, t.Bid);
            pending.Clear();
            Engine.HistoryLoaded = true;
            Engine.Version++;
        }

        private void OnMarketData(MarketDataEventArgs e, int gen)
        {
            lock (Engine.Sync)
            {
                if (gen != generation)
                    return;

                if (e.MarketDataType == MarketDataType.Ask)
                    liveAsk = e.Price;
                else if (e.MarketDataType == MarketDataType.Bid)
                    liveBid = e.Price;
                else if (e.MarketDataType == MarketDataType.Last)
                {
                    double ask = liveAsk > 0 ? liveAsk : e.Ask;
                    double bid = liveBid > 0 ? liveBid : e.Bid;
                    if (!Engine.HistoryLoaded)
                        pending.Add(new LiveTick { Time = e.Time, Price = e.Price, Volume = e.Volume, Ask = ask, Bid = bid });
                    else
                        Engine.Process(e.Time, e.Price, e.Volume, ask, bid);
                }
            }
        }

        private void ProcessRange(BarsRequest r, int from, int to, int gen)
        {
            if (r == null || r.Bars == null)
                return;
            Bars b = r.Bars;
            int i = Math.Max(0, from);

            while (i <= to)
            {
                lock (Engine.Sync)
                {
                    if (gen != generation)
                        return;
                    int end = Math.Min(to, i + 5000);
                    for (; i <= end; i++)
                    {
                        if (i <= Engine.LastBarIndex)
                            continue;
                        Engine.Process(b.GetTime(i), b.GetClose(i), b.GetVolume(i), b.GetAsk(i), b.GetBid(i));
                        Engine.LastBarIndex = i;
                    }
                }
            }
        }

        private void StopRequest()
        {
            var md = marketData;
            marketData = null;
            if (md != null)
            {
                if (mdHandler != null)
                    md.Update -= mdHandler;
                var disp = md as IDisposable;
                if (disp != null)
                    disp.Dispose();
            }
            mdHandler = null;

            var req = request;
            request = null;
            if (req != null)
                req.Dispose();
        }
    }

    // the feeds of one window (UI thread only)
    public class TsmFeedHub
    {
        private readonly Dictionary<string, TsmFeed> feeds = new Dictionary<string, TsmFeed>();

        public TsmFeed Acquire(Instrument inst, TsmSettings s)
        {
            TsmFeed f;
            if (feeds.TryGetValue(inst.FullName, out f))
            {
                f.RefCount++;
                f.Ensure(s.MinutesToLoad, s.MaxPrints);
                return f;
            }
            f = new TsmFeed(inst, s.MinutesToLoad, s.MaxPrints) { RefCount = 1 };
            feeds[inst.FullName] = f;
            f.Start();
            return f;
        }

        public void Release(TsmFeed f)
        {
            if (f == null) return;
            if (--f.RefCount <= 0)
            {
                f.Stop();
                feeds.Remove(f.Instrument.FullName);
            }
        }

        public void StopAll()
        {
            foreach (var f in feeds.Values)
                f.Stop();
            feeds.Clear();
        }
    }

    // =========================================================================
    //  TAPE PANE: one tape column = instrument + settings row, filter row, tape
    //  (own instrument and settings; the data feed is shared with the tapes on the same instrument)
    // =========================================================================
    public class TsmTapePane : Grid
    {
        private static readonly Color BuyColor = Color.FromRgb(0x1B, 0x88, 0xF4);
        private static readonly Color SellColor = Color.FromRgb(0xB8, 0x2B, 0x2B);
        private static readonly Color NeutralColor = Color.FromRgb(0x9A, 0x9A, 0x9A);

        private TsmSettings settings;
        private readonly TsmFeedHub hub;
        private TsmFeed feed;
        private readonly TsmTapeView view;
        private readonly InstrumentSelector instrumentSelector;
        private readonly TsmSquareButton buyBtn, sellBtn, defBtn, addBtn, closeBtn;
        private TsmSideFilter filter;

        public Instrument Instrument { get; private set; }
        public double LayoutWidth = 220;              // star weight of this column in the window

        public event Action<TsmTapePane> AddRequested;
        public event Action<TsmTapePane> CloseRequested;
        public event Action<TsmTapePane> Changed;     // instrument or settings changed (title, topmost)

        public TsmTapePane(TsmSettings s, TsmSideFilter startFilter, TsmFeedHub hub)
        {
            settings = s ?? new TsmSettings();
            this.hub = hub;
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));

            // ---- row 0: instrument selector + settings ----
            instrumentSelector = new InstrumentSelector
            {
                LastUsedGroup = "TimeSalesMulti",
                MinWidth = 80,
                MinHeight = 0,
                Height = 24,
                Margin = new Thickness(2, 4, 2, 2),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            instrumentSelector.InstrumentChanged += OnInstrumentChanged;

            var settingsButton = new Button
            {
                Content = "⚙",
                ToolTip = "Settings of this tape",
                MinWidth = 0,
                MinHeight = 0,
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 4, 2)
            };
            settingsButton.Click += (o, e) => OpenSettings();

            var row0 = new DockPanel { LastChildFill = false };
            DockPanel.SetDock(instrumentSelector, Dock.Left);
            DockPanel.SetDock(settingsButton, Dock.Right);
            row0.Children.Add(instrumentSelector);
            row0.Children.Add(settingsButton);

            // ---- row 1: B / S / D on the left, + / x on the right ----
            buyBtn = new TsmSquareButton("B", BuyColor, "Only buys");
            sellBtn = new TsmSquareButton("S", SellColor, "Only sells");
            defBtn = new TsmSquareButton("D", NeutralColor, "Default: all prints");
            buyBtn.Click += (o, e) => Filter = TsmSideFilter.BuysOnly;
            sellBtn.Click += (o, e) => Filter = TsmSideFilter.SellsOnly;
            defBtn.Click += (o, e) => Filter = TsmSideFilter.All;

            addBtn = new TsmSquareButton("+", NeutralColor, "Add a tape to the right");
            closeBtn = new TsmSquareButton("×", NeutralColor, "Close this tape");
            addBtn.Click += (o, e) => { if (AddRequested != null) AddRequested(this); };
            closeBtn.Click += (o, e) => { if (CloseRequested != null) CloseRequested(this); };

            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(buyBtn);
            left.Children.Add(sellBtn);
            left.Children.Add(defBtn);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(addBtn);
            right.Children.Add(closeBtn);

            var row1 = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 2, 4) };
            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(right, Dock.Right);
            row1.Children.Add(left);
            row1.Children.Add(right);

            // ---- row 2: tape (empty engine until an instrument is selected) ----
            view = new TsmTapeView(settings, new TsmEngine()) { Status = "Select an instrument" };
            view.SettingsRequested += (o, e) => OpenSettings();

            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            SetRow(row0, 0);
            SetRow(row1, 1);
            SetRow(view, 2);
            Children.Add(row0);
            Children.Add(row1);
            Children.Add(view);

            Filter = startFilter;
            ApplyButtonColor();
        }

        // TEMP: D / + / x use the column header color of this tape
        private void ApplyButtonColor()
        {
            Color c = TsmTapeView.Hex(settings.HeaderBackColor, Color.FromRgb(0x16, 0x18, 0x1D));
            Color b = TsmTapeView.Hex(settings.HeaderBorderColor, Colors.Black);
            double bw = settings.HeaderBorderWidth;
            defBtn.SetFlat(c, b, bw);
            buyBtn.BorderThickness = new Thickness(Math.Max(0, bw));    // B / S: same width, own blue / red border
            sellBtn.BorderThickness = new Thickness(Math.Max(0, bw));
            addBtn.SetFlat(c, b, bw);
            closeBtn.SetFlat(c, b, bw);
        }

        public TsmSettings Settings { get { return settings; } }

        public TsmEngine FeedEngine { get { return feed != null ? feed.Engine : null; } }

        public TsmSideFilter Filter
        {
            get { return filter; }
            set
            {
                filter = value;
                view.Filter = value;
                buyBtn.Selected = value == TsmSideFilter.BuysOnly;
                sellBtn.Selected = value == TsmSideFilter.SellsOnly;
                defBtn.Selected = value == TsmSideFilter.All;
                view.GoLive();
            }
        }

        public bool CanClose
        {
            set { closeBtn.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
        }

        public void Tick()
        {
            view.Tick();
        }

        public void SetInstrument(Instrument inst)
        {
            if (inst == null) return;
            instrumentSelector.Instrument = inst;
            if (inst != Instrument)
                LoadInstrument(inst);
        }

        // releases the feed (stopped when no other tape uses it)
        public void Stop()
        {
            var old = feed;
            feed = null;
            hub.Release(old);
        }

        private void OnInstrumentChanged(object sender, EventArgs e)
        {
            Instrument inst = sender as Instrument ?? instrumentSelector.Instrument;
            if (inst != null && inst != Instrument)
                LoadInstrument(inst);
        }

        private void LoadInstrument(Instrument inst)
        {
            var old = feed;
            feed = null;
            Instrument = inst;

            if (inst != null)
            {
                // acquire before release: switching between tapes of the same instrument never restarts the feed
                feed = hub.Acquire(inst, settings);
                view.Engine = feed.Engine;
                view.PriceFormatter = MakePriceFormatter(inst);
                view.Status = null;     // the view shows "loading..." until the history is in
            }
            else
            {
                view.Engine = new TsmEngine();
                view.PriceFormatter = null;
                view.Status = "Select an instrument";
            }
            hub.Release(old);

            view.GoLive();
            RaiseChanged();
        }

        private static Func<double, string> MakePriceFormatter(Instrument inst)
        {
            double tick = inst.MasterInstrument.TickSize;
            int decimals = 0;
            if (tick > 0)
            {
                double x = tick;
                while (decimals < 8 && Math.Abs(x - Math.Round(x)) > 1e-9)
                {
                    x *= 10;
                    decimals++;
                }
            }
            string fmt = "F" + decimals;
            return p => p.ToString(fmt, CultureInfo.InvariantCulture);
        }

        // ---- settings (this tape only) ----
        private void OpenSettings()
        {
            var dlg = new TsmSettingsWindow(settings, ApplySettings) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }

        private void ApplySettings(TsmSettings ns)
        {
            settings = ns;
            view.Settings = ns;
            view.BuildResources();
            ApplyButtonColor();
            if (feed != null)
                feed.Ensure(ns.MinutesToLoad, ns.MaxPrints);
            view.InvalidateVisual();
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            if (Changed != null) Changed(this);
        }
    }

    // current time: the Playback clock when Playback is connected, otherwise the NT clock
    public static class TsmClock
    {
        public static DateTime Now
        {
            get
            {
                return Connection.PlaybackConnection != null
                    ? Connection.PlaybackConnection.Now
                    : NinjaTrader.Core.Globals.Now;
            }
        }
    }

    // =========================================================================
    //  MARKET PULSE: bar across the bottom of the window.
    //  Buy vs sell volume of the current clock block (e.g. 30 s: blocks start at :00 and :30),
    //  blue / red proportion + net delta. Uses every print of the feed (no tape filters).
    // =========================================================================
    public class TsmPulseBar : FrameworkElement
    {
        public TsmSettings Settings;
        public TsmEngine Engine;                  // feed of the leftmost tape (null = none)

        private double buyVol, sellVol;
        private long blockKey = long.MinValue;
        private DateTime blockStartTime;
        private Brush bgBrush, buyBrush, sellBrush, textBrush;
        private Pen borderPen;
        private Typeface typeface;
        private double fontSize;
        private bool needBuild = true;

        public TsmPulseBar()
        {
            ClipToBounds = true;
        }

        // window timer: recompute, repaint only when something changed
        public void Tick()
        {
            if (Settings == null || Visibility != Visibility.Visible)
                return;

            long blockTicks = Math.Max(1, Settings.PulseSeconds) * TimeSpan.TicksPerSecond;
            DateTime now = TsmClock.Now;
            long key = now.Ticks / blockTicks;
            DateTime blockStart = new DateTime(key * blockTicks);

            double b = 0, s = 0;
            var eng = Engine;
            if (eng != null)
            {
                lock (eng.Sync)
                {
                    var list = eng.Prints;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        var p = list[i];
                        if (p.Time < blockStart) break;
                        if (p.Side > 0) b += p.Size;
                        else s += p.Size;
                    }
                }
            }

            if (b != buyVol || s != sellVol || key != blockKey)
            {
                buyVol = b;
                sellVol = s;
                blockKey = key;
                blockStartTime = blockStart;
                InvalidateVisual();
            }
        }

        private void BuildResources()
        {
            if (!needBuild) return;
            needBuild = false;
            var st = Settings;

            FontFamily family;
            try { family = new FontFamily(string.IsNullOrWhiteSpace(st.FontFamilyName) ? "Arial" : st.FontFamilyName); }
            catch { family = new FontFamily("Arial"); }
            typeface = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            fontSize = Math.Max(6, st.FontSize);

            bgBrush = Frozen(TsmTapeView.Hex(st.BackgroundColor, Color.FromRgb(0x14, 0x14, 0x14)));   // same as the tape
            buyBrush = Frozen(TsmTapeView.Hex(st.PulseBuyColor, Color.FromRgb(0x1B, 0x88, 0xF4)));
            sellBrush = Frozen(TsmTapeView.Hex(st.PulseSellColor, Color.FromRgb(0xB8, 0x2B, 0x2B)));
            textBrush = Frozen(TsmTapeView.Hex(st.PulseTextColor, Colors.White));
            borderPen = st.HeaderBorderWidth > 0
                ? new Pen(Frozen(TsmTapeView.Hex(st.HeaderBorderColor, Colors.Black)), st.HeaderBorderWidth)
                : null;
            if (borderPen != null) borderPen.Freeze();
        }

        public void Refresh()
        {
            needBuild = true;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W <= 0 || H <= 0 || Settings == null) return;
            BuildResources();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, W, H));

            double total = buyVol + sellVol;
            if (total > 0)
            {
                double bw = Math.Round(W * buyVol / total);
                if (bw > 0) dc.DrawRectangle(buyBrush, null, new Rect(0, 0, bw, H));
                if (W - bw > 0) dc.DrawRectangle(sellBrush, null, new Rect(bw, 0, W - bw, H));

                int bp = (int)Math.Round(100 * buyVol / total);
                double delta = buyVol - sellVol;
                DrawText(dc, bp + "%", 4, H, dpi, false);
                DrawText(dc, (100 - bp) + "%", W - 4, H, dpi, true);
                string d = (delta > 0 ? "+" : "") + delta.ToString(delta == Math.Floor(delta) ? "0" : "0.##", CultureInfo.InvariantCulture);
                var ft = Make(d, dpi);
                dc.DrawText(ft, new Point((W - ft.Width) / 2, (H - ft.Height) / 2));
            }
            else
            {
                // new block, no prints yet: show when the block started (e.g. 15:31:10)
                var ft = Make(blockKey == long.MinValue ? "—" : blockStartTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), dpi);
                dc.DrawText(ft, new Point((W - ft.Width) / 2, (H - ft.Height) / 2));
            }

            if (borderPen != null)
            {
                double hw = borderPen.Thickness / 2;
                dc.DrawLine(borderPen, new Point(0, hw), new Point(W, hw));    // top border, like the header
            }
        }

        private void DrawText(DrawingContext dc, string t, double x, double H, double dpi, bool rightAligned)
        {
            var ft = Make(t, dpi);
            dc.DrawText(ft, new Point(rightAligned ? x - ft.Width : x, (H - ft.Height) / 2));
        }

        private FormattedText Make(string t, double dpi)
        {
            return new FormattedText(t, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize, textBrush, dpi);
        }

        private static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }

    // =========================================================================
    //  SPEED BAR: one full-width bar under the market pulse, only its color changes.
    //  Speed = volume of the last N seconds (rolling, decays live).
    //  Normal speed = mean / std dev of the speed sampled every N seconds (last "Period" samples, numbers only).
    //  Color: neutral (white) at or below the mean -> full blue / red at mean + K x std dev,
    //         blue / red = sign of the delta inside the window (same convention as Speed of Tape).
    // =========================================================================
    public class TsmSpeedBar : FrameworkElement
    {
        public TsmSettings Settings;
        public TsmEngine Engine;

        private readonly List<double> samples = new List<double>();
        private long lastSampleKey = long.MinValue;
        private TsmEngine seenEngine;
        private int seenReset = -1;
        private bool seenLoaded;
        private int seenSeconds;

        private Color current = Colors.White;
        private double currentSpeed;
        private double blockPeak, shownPeak;            // highest speed in the current block
        private double statMean, statSd;
        private bool statOk;
        private Pen borderPen;
        private Typeface typeface;
        private double fontSize;
        private bool needBuild = true;

        public TsmSpeedBar()
        {
            ClipToBounds = true;
        }

        public void Refresh()
        {
            needBuild = true;
            InvalidateVisual();
        }

        public void Tick()
        {
            var s = Settings;
            if (s == null || Visibility != Visibility.Visible)
                return;

            int winSec = Math.Max(1, s.SpeedSeconds);
            long winTicks = winSec * TimeSpan.TicksPerSecond;
            DateTime now = TsmClock.Now;
            long key = now.Ticks / winTicks;

            var eng = Engine;
            double speed = 0, buy = 0, sell = 0;

            if (eng == null)
            {
                samples.Clear();
                seenEngine = null;
            }
            else
            {
                lock (eng.Sync)
                {
                    // new feed, reload, history just arrived or window changed: rebuild the baseline from the prints we have
                    if (eng != seenEngine || eng.ResetCount != seenReset || eng.HistoryLoaded != seenLoaded || winSec != seenSeconds)
                    {
                        seenEngine = eng;
                        seenReset = eng.ResetCount;
                        seenLoaded = eng.HistoryLoaded;
                        seenSeconds = winSec;
                        RebuildSamples(eng, winTicks, key, s.SpeedPeriod);
                        lastSampleKey = key;
                        blockPeak = 0;
                    }
                    else if (key != lastSampleKey)
                    {
                        // a block just ended: sample the speed at its end
                        double b, sl;
                        AddSample(SpeedAt(eng, new DateTime(key * winTicks), winTicks, out b, out sl), s.SpeedPeriod);
                        lastSampleKey = key;
                        blockPeak = 0;
                    }
                    DateTime t = now;
                    if (eng.Prints.Count > 0 && eng.Prints[eng.Prints.Count - 1].Time > t)
                        t = eng.Prints[eng.Prints.Count - 1].Time;     // exchange time a bit ahead of the clock
                    speed = SpeedAt(eng, t, winTicks, out buy, out sell);
                }
            }
            blockPeak = Math.Max(blockPeak, speed);

            // normal speed (mean / std dev of the samples)
            bool ok = samples.Count >= 5;
            double mean = 0, sd = 0;
            if (ok)
            {
                mean = samples.Average();
                double m = mean;
                sd = Math.Sqrt(Math.Max(0, samples.Sum(x => (x - m) * (x - m)) / samples.Count));
            }

            // color, same rule as Speed of Tape:
            //   highlighted (speed >= mean + N x std dev) = full blue / red
            //   otherwise = neutral -> blue / red by the imbalance, at Unmarked Opacity
            Color neutral = TsmTapeView.Hex(s.SpeedNeutralColor, Colors.White);
            Color c = neutral;
            double total = buy + sell;
            if (total > 0)
            {
                bool bull = buy >= sell;
                Color side = bull
                    ? TsmTapeView.Hex(s.SpeedBuyColor, Color.FromRgb(0x1B, 0x88, 0xF4))
                    : TsmTapeView.Hex(s.SpeedSellColor, Color.FromRgb(0xFF, 0x37, 0x55));

                bool marked;
                if (s.SpeedFullAtSd <= 0)
                    marked = true;
                else if (!ok)
                    marked = false;
                else
                    marked = speed >= mean + s.SpeedFullAtSd * sd;

                if (marked)
                    c = side;
                else
                {
                    double k = Math.Min(1.0, Math.Abs(buy - sell) / total / (Math.Max(1, s.SpeedGradientFullAt) / 100.0));
                    c = Lerp(neutral, side, k);
                    double op = Math.Max(0, Math.Min(100, s.SpeedUnmarkedOpacity)) / 100.0;
                    if (op < 1)
                        c = Lerp(TsmTapeView.Hex(s.BackgroundColor, Color.FromRgb(0x14, 0x14, 0x14)), c, op);
                }
            }

            if (c != current || speed != currentSpeed || blockPeak != shownPeak || ok != statOk || mean != statMean || sd != statSd)
            {
                current = c;
                currentSpeed = speed;
                shownPeak = blockPeak;
                statOk = ok;
                statMean = mean;
                statSd = sd;
                InvalidateVisual();
            }
        }

        // call inside lock: volume, buys and sells in (t - window, t]
        private static double SpeedAt(TsmEngine eng, DateTime t, long winTicks, out double buy, out double sell)
        {
            buy = sell = 0;
            DateTime from = new DateTime(Math.Max(0, t.Ticks - winTicks));
            var list = eng.Prints;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var p = list[i];
                if (p.Time <= from) break;
                if (p.Time > t) continue;
                if (p.Side > 0) buy += p.Size; else sell += p.Size;
            }
            return buy + sell;
        }

        // call inside lock: speed at every block end covered by the prints in memory (two pointers, one pass)
        private void RebuildSamples(TsmEngine eng, long winTicks, long nowKey, int period)
        {
            samples.Clear();
            var list = eng.Prints;
            if (list.Count == 0) return;

            long firstKey = list[0].Time.Ticks / winTicks + 1;
            long startKey = Math.Max(firstKey, nowKey - Math.Max(5, period));
            int head = 0, tail = 0;
            double sum = 0;
            for (long k = startKey; k <= nowKey; k++)
            {
                long end = k * winTicks, begin = end - winTicks;
                while (head < list.Count && list[head].Time.Ticks <= end) { sum += list[head].Size; head++; }
                while (tail < head && list[tail].Time.Ticks <= begin) { sum -= list[tail].Size; tail++; }
                AddSample(Math.Max(0, sum), period);
            }
        }

        private void AddSample(double v, int period)
        {
            samples.Add(v);
            int max = Math.Max(5, period);
            if (samples.Count > max)
                samples.RemoveRange(0, samples.Count - max);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W <= 0 || H <= 0 || Settings == null) return;
            var s = Settings;

            if (needBuild)
            {
                needBuild = false;
                FontFamily family;
                try { family = new FontFamily(string.IsNullOrWhiteSpace(s.FontFamilyName) ? "Arial" : s.FontFamilyName); }
                catch { family = new FontFamily("Arial"); }
                typeface = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                fontSize = Math.Max(6, Math.Min(s.FontSize, H - 2));
                borderPen = s.HeaderBorderWidth > 0
                    ? new Pen(new SolidColorBrush(TsmTapeView.Hex(s.HeaderBorderColor, Colors.Black)), s.HeaderBorderWidth)
                    : null;
                if (borderPen != null) borderPen.Freeze();
            }

            if (s.SpeedStyle == TsmSpeedStyle.Progress)
            {
                // empty part = header color, filled part = speed color
                dc.DrawRectangle(new SolidColorBrush(TsmTapeView.Hex(s.BackgroundColor, Color.FromRgb(0x14, 0x14, 0x14))), null, new Rect(0, 0, W, H));
                // scale like Speed of Tape: max of speed, peak and SD+2, plus 10%
                double scale = Math.Max(1, Math.Max(statOk ? statMean + 2 * statSd : 0, Math.Max(currentSpeed, shownPeak)) * 1.1);
                double fw = Math.Round(W * Math.Min(1, currentSpeed / scale));
                if (fw > 0)
                    dc.DrawRectangle(new SolidColorBrush(current), null, new Rect(0, 0, fw, H));

                // SD+1 / SD+2 lines like Speed of Tape (dashed, SD color, small label)
                if (s.SpeedShowThreshold && statOk)
                {
                    var sdBrush = new SolidColorBrush(TsmTapeView.Hex(s.SpeedThresholdColor, Color.FromRgb(0x2E, 0xA0, 0x43)));
                    var sdPen = new Pen(sdBrush, 1) { DashStyle = DashStyles.Dash };
                    double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                    double labelSize = Math.Max(6, Math.Min(9, H - 4));
                    for (int k = 1; k <= 2; k++)
                    {
                        double v = statMean + k * statSd;
                        if (v <= 0 || v > scale) continue;
                        double lx = Math.Round(W * v / scale) + 0.5;
                        dc.DrawLine(sdPen, new Point(lx, 0), new Point(lx, H));
                        var ft = new FormattedText("SD+" + k, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                            typeface, labelSize, sdBrush, dpi);
                        if (lx + 2 + ft.Width <= W)
                            dc.DrawText(ft, new Point(lx + 2, 1));
                    }
                }
                if (s.SpeedShowPeak && shownPeak > currentSpeed)
                {
                    double px = Math.Round(W * Math.Min(1, shownPeak / scale)) - 1;
                    var pp = new Pen(new SolidColorBrush(current), 2);
                    dc.DrawLine(pp, new Point(px, 0), new Point(px, H));
                }
            }
            else
                dc.DrawRectangle(new SolidColorBrush(current), null, new Rect(0, 0, W, H));

            if (s.ShowSpeedValue && H >= 8)
            {
                var ft = new FormattedText(currentSpeed.ToString("0", CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, new SolidColorBrush(TsmTapeView.Hex(s.SpeedTextColor, Colors.White)),
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(ft, new Point((W - ft.Width) / 2, (H - ft.Height) / 2));
            }

            if (borderPen != null)
            {
                double hw = borderPen.Thickness / 2;
                dc.DrawLine(borderPen, new Point(0, hw), new Point(W, hw));
            }
        }

        private static Color Lerp(Color a, Color b, double k)
        {
            return Color.FromArgb(
                (byte)Math.Round(a.A + (b.A - a.A) * k),
                (byte)Math.Round(a.R + (b.R - a.R) * k),
                (byte)Math.Round(a.G + (b.G - a.G) * k),
                (byte)Math.Round(a.B + (b.B - a.B) * k));
        }
    }

    // =========================================================================
    //  MAIN WINDOW: tapes side by side, draggable divider between them
    // =========================================================================
    public class TimeSalesMultiWindow : Window, IWorkspacePersistence
    {
        private const double SplitterWidth = 4;

        private readonly List<TsmTapePane> panes = new List<TsmTapePane>();
        private readonly Grid host = new Grid();
        private readonly TsmPulseBar pulse = new TsmPulseBar();
        private readonly TsmSpeedBar speed = new TsmSpeedBar();
        private readonly TsmFeedHub hub = new TsmFeedHub();
        private readonly List<GridSplitter> splitters = new List<GridSplitter>();   // splitters[i] sits between panes[i] and panes[i + 1]
        private readonly DispatcherTimer timer;

        public TimeSalesMultiWindow()
        {
            Title = "Time & Sales Multi";
            Width = 220;
            Height = 800;
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));
            // tapes on top, then market pulse, then speed bar at the very bottom
            var root = new DockPanel();
            DockPanel.SetDock(speed, Dock.Bottom);
            DockPanel.SetDock(pulse, Dock.Bottom);
            root.Children.Add(speed);
            root.Children.Add(pulse);
            root.Children.Add(host);
            Content = root;

            panes.Add(CreatePane(TsmSettings.LoadTemplate(TsmSettings.DefaultTemplate) ?? new TsmSettings(), TsmSideFilter.All));
            RebuildLayout();

            timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) =>
            {
                foreach (var p in panes) p.Tick();
                pulse.Engine = panes.Count > 0 ? panes[0].FeedEngine : null;
                pulse.Tick();
                speed.Engine = pulse.Engine;
                speed.Tick();
            };
            timer.Start();

            Loaded += (o, e) =>
            {
                if (WorkspaceOptions == null)
                    WorkspaceOptions = new WorkspaceOptions("TimeSalesMulti-" + Guid.NewGuid().ToString("N"), this);
            };

            Closed += (o, e) =>
            {
                timer.Stop();
                foreach (var p in panes) p.Stop();
                hub.StopAll();
            };
        }

        private TsmTapePane CreatePane(TsmSettings s, TsmSideFilter f)
        {
            var p = new TsmTapePane(s, f, hub);
            p.AddRequested += OnAddRequested;
            p.CloseRequested += OnCloseRequested;
            p.Changed += x => UpdateWindowState();
            return p;
        }

        // + : new tape on the right of 'src', same instrument and settings, window grows by its width
        private void OnAddRequested(TsmTapePane src)
        {
            CaptureWidths();
            double w = src.ActualWidth > 0 ? src.ActualWidth : 220;
            var np = CreatePane(src.Settings.Clone(), TsmSideFilter.All);
            np.LayoutWidth = w;
            panes.Insert(panes.IndexOf(src) + 1, np);
            RebuildLayout();
            if (WindowState == WindowState.Normal)
                Width += w + SplitterWidth;
            if (src.Instrument != null)
                np.SetInstrument(src.Instrument);
        }

        // x : close the tape, window shrinks by its width
        private void OnCloseRequested(TsmTapePane p)
        {
            if (panes.Count <= 1) return;
            CaptureWidths();
            double w = p.ActualWidth;
            p.Stop();
            panes.Remove(p);
            RebuildLayout();
            if (WindowState == WindowState.Normal)
                Width = Math.Max(120, Width - w - SplitterWidth);
        }

        private void CaptureWidths()
        {
            foreach (var p in panes)
                if (p.ActualWidth > 0)
                    p.LayoutWidth = p.ActualWidth;
        }

        private void RebuildLayout()
        {
            host.Children.Clear();
            host.ColumnDefinitions.Clear();
            splitters.Clear();

            for (int i = 0; i < panes.Count; i++)
            {
                if (i > 0)
                {
                    host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var splitter = new GridSplitter
                    {
                        Width = SplitterWidth,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                        ResizeDirection = GridResizeDirection.Columns,
                        ShowsPreview = false
                    };
                    splitters.Add(splitter);
                    Grid.SetColumn(splitter, host.ColumnDefinitions.Count - 1);
                    host.Children.Add(splitter);
                }

                host.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(Math.Max(1, panes[i].LayoutWidth), GridUnitType.Star),
                    MinWidth = 60
                });
                Grid.SetColumn(panes[i], host.ColumnDefinitions.Count - 1);
                host.Children.Add(panes[i]);
                panes[i].CanClose = panes.Count > 1;
            }
            UpdateWindowState();
        }

        // title = instruments of the tapes, always on top if any tape asks for it
        private void UpdateWindowState()
        {
            // market pulse follows the leftmost tape
            if (panes.Count > 0)
            {
                var ps = panes[0].Settings;
                pulse.Settings = ps;
                pulse.Height = Math.Max(8, ps.PulseHeight);
                pulse.Visibility = ps.ShowPulse ? Visibility.Visible : Visibility.Collapsed;
                pulse.Engine = panes[0].FeedEngine;
                pulse.Refresh();

                speed.Settings = ps;
                speed.Height = Math.Max(4, ps.SpeedHeight);
                speed.Visibility = ps.ShowSpeed ? Visibility.Visible : Visibility.Collapsed;
                speed.Engine = panes[0].FeedEngine;
                speed.Refresh();
            }

            var names = panes.Where(p => p.Instrument != null).Select(p => p.Instrument.FullName).Distinct().ToList();
            Title = names.Count > 0 ? "Time & Sales Multi - " + string.Join(" | ", names) : "Time & Sales Multi";
            Topmost = panes.Any(p => p.Settings.AlwaysOnTop);

            // TEMP: divider between two tapes = border color of the tape on its left
            for (int i = 0; i < splitters.Count && i < panes.Count; i++)
                splitters[i].Background = new SolidColorBrush(
                    TsmTapeView.Hex(panes[i].Settings.HeaderBorderColor, Colors.Black));
        }

        // ---- workspace ----
        public void Restore(XDocument document, XElement element)
        {
            var tapes = element.Element("TsmTapes");
            var list = new List<Tuple<TsmTapePane, string>>();

            if (tapes != null)
            {
                foreach (var xt in tapes.Elements("TsmTape"))
                {
                    var xs = xt.Element("Settings");
                    TsmSideFilter f;
                    if (!Enum.TryParse((string)xt.Attribute("Filter") ?? "", out f)) f = TsmSideFilter.All;
                    var p = CreatePane(xs != null ? TsmSettings.FromXml(xs.Value) : new TsmSettings(), f);
                    double w;
                    if (double.TryParse((string)xt.Attribute("Width") ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out w) && w > 0)
                        p.LayoutWidth = w;
                    list.Add(Tuple.Create(p, (string)xt.Attribute("Instrument") ?? ""));
                }
            }
            else if (element.Element("TsmSettings") != null)
            {
                // older single-tape format
                var p = CreatePane(TsmSettings.FromXml(element.Element("TsmSettings").Value), TsmSideFilter.All);
                var xi = element.Element("TsmInstrument");
                list.Add(Tuple.Create(p, xi != null ? xi.Value : ""));
            }

            if (list.Count == 0)
                return;

            foreach (var p in panes) p.Stop();
            panes.Clear();
            panes.AddRange(list.Select(x => x.Item1));
            RebuildLayout();

            foreach (var x in list)
            {
                if (string.IsNullOrEmpty(x.Item2)) continue;
                Instrument inst = Instrument.GetInstrument(x.Item2);
                if (inst != null)
                    x.Item1.SetInstrument(inst);
            }
        }

        public void Save(XDocument document, XElement element)
        {
            CaptureWidths();
            var tapes = new XElement("TsmTapes");
            foreach (var p in panes)
                tapes.Add(new XElement("TsmTape",
                    new XAttribute("Filter", p.Filter.ToString()),
                    new XAttribute("Width", p.LayoutWidth.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("Instrument", p.Instrument != null ? p.Instrument.FullName : string.Empty),
                    new XElement("Settings", p.Settings.ToXml())));
            element.Add(tapes);
        }

        public WorkspaceOptions WorkspaceOptions { get; set; }
    }

    // =========================================================================
    //  ADD-ON: menu item in Control Center > New
    // =========================================================================
    public class TimeSalesMultiAddOn : AddOnBase
    {
        private NTMenuItem menuItem;
        private NTMenuItem existingMenuItem;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "TimeSalesMulti";
                Description = "Time & Sales Multi: one or more Time & Sales tapes (all / buys / sells) in one window.";
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter cc = window as ControlCenter;
            if (cc == null)
                return;

            existingMenuItem = cc.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (existingMenuItem == null)
                return;

            menuItem = new NTMenuItem
            {
                Header = "Time & Sales Multi",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };
            existingMenuItem.Items.Add(menuItem);
            menuItem.Click += OnMenuItemClick;
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (menuItem != null && window is ControlCenter)
            {
                if (existingMenuItem != null && existingMenuItem.Items.Contains(menuItem))
                    existingMenuItem.Items.Remove(menuItem);

                menuItem.Click -= OnMenuItemClick;
                menuItem = null;
            }
        }

        private void OnMenuItemClick(object sender, RoutedEventArgs e)
        {
            NinjaTrader.Core.Globals.RandomDispatcher.BeginInvoke(new Action(() => new TimeSalesMultiWindow().Show()));
        }
    }
}