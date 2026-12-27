#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

// NQtoMNQRouter - read the mini chart, execute on the micro.
//
// Put it on an NQ (or ES, YM, RTY, GC, CL) chart. Every order it places goes to the micro contract of the
// same month (MNQ, MES, MYM, M2K, MGC, MCL), or to a mix of mini + micro with "Smart contracts" on.
//
// Buttons: in the Chart Trader panel (or the chart toolbar if Chart Trader is not available):
//   [NQ -> MNQ]  route badge (red text if the route can't be used: orders then go to the chart contract)
//   [-] [Qty] [+] size in MICRO units (10 MNQ = 1 NQ). In "Size by risk" mode the label shows the computed size.
//   [Buy Mkt] [Sell Mkt]
//   [Buy Click] [Sell Click]  arm, then left-click a price on the chart: below/above market picks Limit or Stop
//                             automatically. Click the armed button again (or press Esc) to disarm.
//   [Cancel]  cancels the working orders placed by this tool.   [Flat]  flattens both contracts.
// Order labels: drag = move the order, X or Shift+click = cancel. Esc cancels a drag in progress.
//   Entry labels have [TP] [SL] buttons: they add a dashed "pending" TP/SL you can drag; it is sent when the entry fills.
//   The position line has [TP] [SL] buttons: they send a real limit / stop market (OCO) you can then drag.
// While in a position, Buy/Sell on the opposite side = exit order for the whole position (it never reverses).
// When a contract goes flat, its leftover TP/SL orders are cancelled automatically.
//
// Brackets: when an entry fills, a stop and a target (OCO) are sent for the filled quantity on the same contract.
// Orders, position and open P&L of the routed contracts are drawn on this chart.
//
// SAFETY: works only on Sim / Playback accounts unless "Allow live accounts" is ticked. Test in Sim101 first.

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public class NQtoMNQRouter : Indicator
    {
        #region Fields
        private class EntryInfo
        {
            public bool IsLong;
            public int StopTicks;
            public int TargetTicks;
        }

        private static readonly Dictionary<string, string> MicroMap = new Dictionary<string, string>
        {
            { "NQ", "MNQ" }, { "ES", "MES" }, { "YM", "MYM" }, { "RTY", "M2K" }, { "GC", "MGC" }, { "CL", "MCL" }
        };

        private const string Tag = "Rt";   // every order of this tool has a name starting with this

        private Account account;
        private Instrument miniInst;        // the chart's contract
        private Instrument microInst;       // routed contract (null = no route)
        private string routeText = "";
        private bool routeOk;
        private int ratio = 10;             // micros per mini

        private readonly object sync = new object();
        private readonly Dictionary<string, EntryInfo> entries = new Dictionary<string, EntryInfo>();   // key = order name "RtEntry<n>"
        private int entrySeq;

        private volatile int armed;         // +1 buy click, -1 sell click, 0 off
        private double lastPrice;
        private int qty;
        private bool liveBrackets;
        private bool liveShowAvg;
        private bool liveAlignToPos;
        private int liveStop, liveTarget;
        private ChartScale lastScale;

        // UI
        private NinjaTrader.Gui.Chart.Chart chartWindow;
        private readonly List<FrameworkElement> uiItems = new List<FrameworkElement>();
        private Button btnBuyClick, btnSellClick;
        private CheckBox chkBrackets, chkShowAvg, chkAlign;
        private TextBox txtStop, txtTarget;
        private TextBlock lblQty, lblRoute;
        private bool uiBuilt;

        // render
        private SharpDX.Direct2D1.Brush dxBuy, dxSell, dxPos, dxText, dxBg, dxX, dxProfit, dxLoss;
        private SharpDX.DirectWrite.TextFormat textFormat;
        private SharpDX.Direct2D1.StrokeStyle dashStyle;
        // something drawn on the chart that the mouse can act on
        private class HitItem
        {
            public int Kind;                 // 0 = working order(s), 1 = pending SL of an entry, 2 = pending TP of an entry, 3 = position
            public double Price;
            public SharpDX.RectangleF Label, CloseBox, SlBox, TpBox;
            public bool HasClose, HasSlTp;
            public List<Order> Orders;
            public EntryInfo Info;
            public double EntryPrice;
            public bool IsLong;
            public double Tick;
        }
        private readonly List<HitItem> drawnOrderLines = new List<HitItem>();

        // Chart Trader panel
        private Grid chartTraderGrid, panel;
        private RowDefinition panelRow;
        private bool onToolbar;

        // drag
        private HitItem dragItem;
        private bool dragActive;
        private float dragStartY;
        private double dragPrice;
        private int cursorState;
        #endregion

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "NQtoMNQRouter";
                Description = "Read the mini chart, execute on the micro: places orders from an NQ chart on MNQ (or a smart NQ + MNQ mix), with brackets, and draws them on the chart.";
                Calculate = Calculate.OnPriceChange;
                IsOverlay = true;
                DisplayInDataBox = false;
                DrawOnPricePanel = true;
                PaintPriceMarkers = false;
                IsSuspendedWhileInactive = false;
                IsAutoScale = false;

                AccountName = "Sim101";
                AllowLiveAccounts = false;
                RouteToMicro = true;
                UseChartTraderPanel = true;
                SmartContracts = false;
                DefaultQty = 10;
                MaxMicroQty = 50;
                SizeByRisk = false;
                RiskDollars = 300;
                UseBrackets = true;
                StopTicks = 80;    // 20 points
                TargetTicks = 160;   // 40 points

                BuyColor = Brushes.DodgerBlue;
                SellColor = Brushes.Crimson;
                PosColor = Brushes.MediumPurple;
                QtyTextColor = Brushes.Black;
                ShowAvgPrice = true;
                AlignExitsToPosition = false;
            }
            else if (State == State.DataLoaded)
            {
                qty = DefaultQty;
                liveBrackets = UseBrackets;
                liveShowAvg = ShowAvgPrice;
                liveAlignToPos = AlignExitsToPosition;
                liveStop = StopTicks;
                liveTarget = TargetTicks;
                SetupRoute();
                SetupAccount();
                // every label, button and box on the order lines is sized from this font
                textFormat = new SharpDX.DirectWrite.TextFormat(Core.Globals.DirectWriteFactory, "Segoe UI", 14f);
            }
            else if (State == State.Historical)
            {
                if (ChartControl != null && !uiBuilt)
                    ChartControl.Dispatcher.InvokeAsync(BuildUi);
            }
            else if (State == State.Terminated)
            {
                if (account != null)
                {
                    account.OrderUpdate -= OnOrderUpdate;
                    account.ExecutionUpdate -= OnExecutionUpdate;
                    account.PositionUpdate -= OnPositionUpdate;
                }
                if (ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(RemoveUi);
                DisposeDx();
                if (textFormat != null) { textFormat.Dispose(); textFormat = null; }
            }
        }

        public override string DisplayName
        {
            get { return "NQ to MNQ Router"; }
        }

        protected override void OnBarUpdate()
        {
            if (CurrentBar >= 0)
                lastPrice = Close[0];
        }

        #region Setup
        private void SetupRoute()
        {
            miniInst = Instrument;
            microInst = null;
            routeOk = false;
            string root = Instrument.MasterInstrument.Name;

            string micro;
            if (!RouteToMicro)
            {
                routeText = root + " (no route)";
                return;
            }
            if (!MicroMap.TryGetValue(root, out micro))
            {
                routeText = root + " (no micro for this contract)";
                return;
            }

            // keep the chart's contract month: "NQ 03-27" -> "MNQ 03-27"
            string name = micro + Instrument.FullName.Substring(root.Length);
            Instrument m = Instrument.GetInstrument(name);
            if (m == null)
            {
                routeText = root + " -> " + micro + " NOT FOUND (" + name + ")";
                return;
            }
            if (m.MasterInstrument.TickSize != Instrument.MasterInstrument.TickSize)
            {
                routeText = root + " -> " + micro + " TICK MISMATCH";
                return;
            }

            microInst = m;
            routeOk = true;
            ratio = Math.Max(1, (int)Math.Round(Instrument.MasterInstrument.PointValue / m.MasterInstrument.PointValue));
            routeText = root + " -> " + (SmartContracts ? root + " + " + micro : micro);
        }

        private void SetupAccount()
        {
            lock (Account.All)
                account = Account.All.FirstOrDefault(a => a.Name == AccountName);

            if (account == null)
            {
                Log("NQtoMNQRouter: account '" + AccountName + "' not found. Check the Account name property.", LogLevel.Error);
                return;
            }
            account.OrderUpdate += OnOrderUpdate;
            account.ExecutionUpdate += OnExecutionUpdate;
            account.PositionUpdate += OnPositionUpdate;
        }

        private bool AccountAllowed(out string why)
        {
            why = null;
            if (account == null) { why = "account '" + AccountName + "' not found"; return false; }
            bool sim = account.Name.StartsWith("Sim", StringComparison.OrdinalIgnoreCase)
                    || account.Name.StartsWith("Playback", StringComparison.OrdinalIgnoreCase);
            if (!sim && !AllowLiveAccounts) { why = "'" + account.Name + "' is a live account and 'Allow live accounts' is off"; return false; }
            return true;
        }
        #endregion

        #region Sizing and order placement
        // quantity in units of the traded contract when not routed, in MICROS when routed
        private int CurrentUnits()
        {
            Instrument sizeInst = routeOk ? microInst : miniInst;
            int units;
            if (SizeByRisk)
            {
                double tickValue = sizeInst.MasterInstrument.PointValue * sizeInst.MasterInstrument.TickSize;
                units = liveStop > 0 && tickValue > 0 ? (int)Math.Floor(RiskDollars / (liveStop * tickValue)) : 0;
            }
            else
            {
                units = qty;
            }
            int cap = routeOk ? MaxMicroQty : Math.Max(1, MaxMicroQty / ratio);
            return Math.Max(0, Math.Min(units, cap));
        }

        // split into legs (instrument, quantity)
        private List<Tuple<Instrument, int>> Legs(int units)
        {
            var legs = new List<Tuple<Instrument, int>>();
            if (units <= 0) return legs;
            if (!routeOk)
            {
                legs.Add(Tuple.Create(miniInst, units));
            }
            else if (SmartContracts)
            {
                int minis = units / ratio, micros = units % ratio;
                if (minis > 0) legs.Add(Tuple.Create(miniInst, minis));
                if (micros > 0) legs.Add(Tuple.Create(microInst, micros));
            }
            else
            {
                legs.Add(Tuple.Create(microInst, units));
            }
            return legs;
        }

        private string LegsText(List<Tuple<Instrument, int>> legs)
        {
            if (legs.Count == 0) return "0";
            return string.Join(" + ", legs.Select(l => l.Item2 + " " + l.Item1.MasterInstrument.Name));
        }

        private void PlaceEntry(bool isLong, OrderType type, double price)
        {
            string why;
            if (!AccountAllowed(out why)) { Warn(why); return; }

            // In a position and clicking the opposite side = exit order (TP/SL) for the whole position.
            // It never reverses: the quantity is the position's, on each contract it is held in.
            var exitLegs = new List<Position>();
            foreach (Instrument inst in new[] { miniInst, microInst })
            {
                Position pos = GetPosition(inst);
                if (pos != null && (pos.MarketPosition == MarketPosition.Long) != isLong) exitLegs.Add(pos);
            }
            if (exitLegs.Count > 0)
            {
                PlaceExit(exitLegs, type, price);
                return;
            }

            var legs = Legs(CurrentUnits());
            if (legs.Count == 0) { Warn("size is 0 (check Qty / Risk $ / Stop ticks)"); return; }

            var info = new EntryInfo { IsLong = isLong, StopTicks = liveBrackets ? liveStop : 0, TargetTicks = liveBrackets ? liveTarget : 0 };
            var orders = new List<Order>();
            string entryName = Tag + "Entry" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture)
                             + "_" + (++entrySeq).ToString(CultureInfo.InvariantCulture);   // all legs share it
            foreach (var leg in legs)
            {
                double p = leg.Item1.MasterInstrument.RoundToTickSize(price);
                Order o = account.CreateOrder(leg.Item1,
                    isLong ? OrderAction.Buy : OrderAction.SellShort,
                    type, OrderEntry.Manual, TimeInForce.Day, leg.Item2,
                    type == OrderType.Limit ? p : 0,
                    type == OrderType.StopMarket ? p : 0,
                    string.Empty, entryName, Core.Globals.MaxDate, null);
                if (o == null) continue;
                orders.Add(o);
                lock (sync) entries[entryName] = info;   // register BEFORE submit so a fast fill is not missed
            }
            if (orders.Count == 0) { Warn("order could not be created"); return; }

            account.Submit(orders);
            Print(string.Format(CultureInfo.InvariantCulture, "NQtoMNQRouter: {0} {1} {2} {3} on {4}",
                isLong ? "BUY" : "SELL", type, LegsText(legs), type == OrderType.Market ? "" : "@ " + price, account.Name));
        }

        private void PlaceExit(List<Position> positions, OrderType type, double price)
        {
            var list = new List<Order>();
            foreach (Position pos in positions)
            {
                bool posLong = pos.MarketPosition == MarketPosition.Long;
                double p = pos.Instrument.MasterInstrument.RoundToTickSize(price);
                string name = Tag + (type == OrderType.Limit ? "Target" : type == OrderType.Market ? "Exit" : "Stop");
                Order o = account.CreateOrder(pos.Instrument, posLong ? OrderAction.Sell : OrderAction.BuyToCover,
                    type, OrderEntry.Manual, TimeInForce.Day, pos.Quantity,
                    type == OrderType.Limit ? p : 0, type == OrderType.StopMarket ? p : 0,
                    ExitOco(pos.Instrument), name, Core.Globals.MaxDate, null);
                if (o != null) list.Add(o);
            }
            if (list.Count == 0) return;
            account.Submit(list);
            Print("NQtoMNQRouter: exit " + type + " for the position" + (type == OrderType.Market ? "" : " @ " + price));
        }

        // SL / TP button on the position line: stop market / limit for the whole position at the default distance
        private void AddPositionExit(bool sl)
        {
            string why;
            if (!AccountAllowed(out why)) { Warn(why); return; }

            var list = new List<Order>();
            var working = OurWorkingOrders();
            foreach (Instrument inst in new[] { miniInst, microInst })
            {
                Position pos = GetPosition(inst);
                if (pos == null) continue;
                bool posLong = pos.MarketPosition == MarketPosition.Long;

                bool already = working.Any(o => o.Instrument.FullName == inst.FullName && RoleOf(o) == (sl ? "SL" : "TP"));
                if (already) { Warn((sl ? "SL" : "TP") + " already working on " + inst.FullName + ": drag it instead"); continue; }

                int ticks = sl ? (liveStop > 0 ? liveStop : 80) : (liveTarget > 0 ? liveTarget : 160);
                double tick = inst.MasterInstrument.TickSize;
                bool below = posLong == sl;   // long SL / short TP go below
                double px = below ? pos.AveragePrice - ticks * tick : pos.AveragePrice + ticks * tick;
                // Price already past that level? A stop there would trigger at once and a limit would fill at once,
                // so place it at the same distance from the CURRENT price instead.
                if (lastPrice > 0 && (below ? px >= lastPrice : px <= lastPrice))
                {
                    px = below ? lastPrice - ticks * tick : lastPrice + ticks * tick;
                    Print(string.Format(CultureInfo.InvariantCulture,
                        "NQtoMNQRouter: {0} level already passed by the market, placed {1} ticks from the current price instead",
                        sl ? "SL" : "TP", ticks));
                }
                px = inst.MasterInstrument.RoundToTickSize(px);

                Order o = account.CreateOrder(inst, posLong ? OrderAction.Sell : OrderAction.BuyToCover,
                    sl ? OrderType.StopMarket : OrderType.Limit, OrderEntry.Manual, TimeInForce.Day, pos.Quantity,
                    sl ? 0 : px, sl ? px : 0, ExitOco(inst), Tag + (sl ? "Stop" : "Target"), Core.Globals.MaxDate, null);
                if (o != null) list.Add(o);
            }
            if (list.Count > 0) account.Submit(list);
        }

        // reuse the OCO of a working exit on the same contract (so SL and TP cancel each other), or start a new one
        private string ExitOco(Instrument inst)
        {
            foreach (Order o in OurWorkingOrders())
                if (o.Instrument.FullName == inst.FullName && RoleOf(o) != "Entry" && !string.IsNullOrEmpty(o.Oco))
                    return o.Oco;
            return Tag + "OCO_" + Guid.NewGuid().ToString("N");
        }

        private Position GetPosition(Instrument inst)
        {
            if (account == null || inst == null) return null;
            lock (account.Positions)
                foreach (Position p in account.Positions)
                    if (p.Instrument.FullName == inst.FullName && p.MarketPosition != MarketPosition.Flat)
                        return p;
            return null;
        }

        private string RoleOf(Order o)
        {
            if (o.Name != null && o.Name.StartsWith(Tag + "Entry")) return "Entry";
            if (o.OrderType == OrderType.Market) return "Exit";
            return o.OrderType == OrderType.Limit ? "TP" : "SL";
        }

        private void SubmitBracket(Instrument inst, bool isLong, int q, double fill, EntryInfo info)
        {
            if (q <= 0 || (info.StopTicks <= 0 && info.TargetTicks <= 0)) return;
            double tick = inst.MasterInstrument.TickSize;
            string oco = Tag + "OCO_" + Guid.NewGuid().ToString("N");
            OrderAction exit = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
            var list = new List<Order>();

            if (info.StopTicks > 0)
            {
                double sp = inst.MasterInstrument.RoundToTickSize(isLong ? fill - info.StopTicks * tick : fill + info.StopTicks * tick);
                list.Add(account.CreateOrder(inst, exit, OrderType.StopMarket, OrderEntry.Manual, TimeInForce.Day, q,
                                             0, sp, oco, Tag + "Stop", Core.Globals.MaxDate, null));
            }
            if (info.TargetTicks > 0)
            {
                double tp = inst.MasterInstrument.RoundToTickSize(isLong ? fill + info.TargetTicks * tick : fill - info.TargetTicks * tick);
                list.Add(account.CreateOrder(inst, exit, OrderType.Limit, OrderEntry.Manual, TimeInForce.Day, q,
                                             tp, 0, oco, Tag + "Target", Core.Globals.MaxDate, null));
            }
            list.RemoveAll(o => o == null);
            if (list.Count > 0) account.Submit(list);
        }

        private bool IsOurInstrument(Instrument i)
        {
            if (i == null) return false;
            return (miniInst != null && i.FullName == miniInst.FullName) || (microInst != null && i.FullName == microInst.FullName);
        }

        private List<Order> OurWorkingOrders()
        {
            var res = new List<Order>();
            if (account == null) return res;
            lock (account.Orders)
                foreach (Order o in account.Orders)
                    if (o.Name != null && o.Name.StartsWith(Tag) && !Order.IsTerminalState(o.OrderState) && IsOurInstrument(o.Instrument))
                        res.Add(o);
            return res;
        }

        private void CancelAll()
        {
            var list = OurWorkingOrders();
            if (list.Count > 0) account.Cancel(list);
        }

        private void FlattenAll()
        {
            if (account == null) return;
            var insts = new List<Instrument>();
            if (miniInst != null) insts.Add(miniInst);
            if (microInst != null) insts.Add(microInst);
            account.Flatten(insts);   // closes the positions and cancels the working orders of these contracts
        }

        private static Brush MakeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private void Warn(string msg)
        {
            Print("NQtoMNQRouter: " + msg);
            Log("NQtoMNQRouter: " + msg, LogLevel.Warning);
        }
        #endregion

        #region Account events
        private EntryInfo GetEntryInfo(Order o)
        {
            if (o == null || o.Name == null) return null;
            EntryInfo info;
            lock (sync)
                return entries.TryGetValue(o.Name, out info) ? info : null;
        }

        private void OnExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            if (e.Execution == null || e.Execution.Order == null) return;
            EntryInfo info = GetEntryInfo(e.Execution.Order);
            if (info != null)
            {
                // one bracket per fill (handles partial fills)
                SubmitBracket(e.Execution.Instrument, info.IsLong, e.Quantity, e.Price, info);
                Print(string.Format(CultureInfo.InvariantCulture, "NQtoMNQRouter: fill {0} {1} @ {2} -> bracket SL {3}t / TP {4}t",
                    e.Quantity, e.Execution.Instrument.MasterInstrument.Name, e.Price, info.StopTicks, info.TargetTicks));
            }
            ForceRefresh();
        }

        private void OnOrderUpdate(object sender, OrderEventArgs e)
        {
            // NinjaTrader sends "Filled" BEFORE the execution: keep the info for filled orders (the execution still needs it),
            // drop it only when the entry dies without filling. Small leftovers are harmless.
            if (e.Order != null && e.Order.Name != null && e.Order.Filled == 0
                && (e.OrderState == OrderState.Cancelled || e.OrderState == OrderState.Rejected)
                && !AnyWorkingWithName(e.Order.Name))
            {
                lock (sync) entries.Remove(e.Order.Name);
            }
            ForceRefresh();
        }

        // other legs of the same entry (Smart contracts) may still be working
        private bool AnyWorkingWithName(string name)
        {
            foreach (Order o in OurWorkingOrders())
                if (o.Name == name) return true;
            return false;
        }

        private void OnPositionUpdate(object sender, PositionEventArgs e)
        {
            // contract went flat: cancel its leftover TP/SL so nothing can open a new position by itself
            if (e.Position != null && e.MarketPosition == MarketPosition.Flat && IsOurInstrument(e.Position.Instrument))
            {
                var orphans = OurWorkingOrders().Where(o => RoleOf(o) != "Entry" && o.Instrument.FullName == e.Position.Instrument.FullName).ToList();
                if (orphans.Count > 0) account.Cancel(orphans);
            }
            ForceRefresh();
        }
        #endregion

        #region UI: Chart Trader panel (or toolbar fallback)
        private void BuildUi()
        {
            if (uiBuilt || ChartControl == null) return;
            chartWindow = System.Windows.Window.GetWindow(ChartControl.Parent) as NinjaTrader.Gui.Chart.Chart;
            if (chartWindow == null) return;

            lblRoute = new TextBlock
            {
                Text = routeText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 2),
                FontWeight = FontWeights.Bold,
                Foreground = routeOk ? (PosColor ?? Brushes.MediumPurple) : Brushes.Red,
                TextWrapping = TextWrapping.Wrap
            };
            lblQty = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = QtyTextColor ?? Brushes.Black,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            Border bMinus = MakeBoxButton("-", () => { qty = Math.Max(1, qty - 1); UpdateLabels(); });
            Border bPlus = MakeBoxButton("+", () => { qty = Math.Min(MaxMicroQty, qty + 1); UpdateLabels(); });
            Button bBuyM = MakeButton("Buy Mkt", BuyColor, (s, e) => PlaceEntry(true, OrderType.Market, 0));
            Button bSellM = MakeButton("Sell Mkt", SellColor, (s, e) => PlaceEntry(false, OrderType.Market, 0));
            btnBuyClick = MakeButton("Buy Click", Brushes.DimGray, (s, e) => SetArmed(armed == 1 ? 0 : 1));
            btnSellClick = MakeButton("Sell Click", Brushes.DimGray, (s, e) => SetArmed(armed == -1 ? 0 : -1));
            Button bCancel = MakeButton("Cancel", Brushes.DimGray, (s, e) => CancelAll());
            Button bFlat = MakeButton("Flat", PosColor ?? Brushes.MediumPurple, (s, e) => FlattenAll());

            Brush panelText = QtyTextColor ?? Brushes.Black;
            chkBrackets = new CheckBox
            {
                Content = new TextBlock { Text = "Brackets (SL / TP on fill)", Foreground = panelText, FontWeight = FontWeights.SemiBold },
                IsChecked = liveBrackets,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 4, 2, 2),
                Focusable = false
            };
            chkBrackets.Checked += (s, e) => { liveBrackets = true; UpdateLabels(); };
            chkBrackets.Unchecked += (s, e) => { liveBrackets = false; UpdateLabels(); };
            chkShowAvg = new CheckBox
            {
                Content = new TextBlock { Text = "Show avg price", Foreground = panelText, FontWeight = FontWeights.SemiBold },
                IsChecked = liveShowAvg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 2, 2, 2),
                Focusable = false
            };
            chkShowAvg.Checked += (s, e) => { liveShowAvg = true; ForceRefresh(); };
            chkShowAvg.Unchecked += (s, e) => { liveShowAvg = false; ForceRefresh(); };
            chkAlign = new CheckBox
            {
                Content = new TextBlock { Text = "Align TP/SL to position", Foreground = panelText, FontWeight = FontWeights.SemiBold },
                IsChecked = liveAlignToPos,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 2, 2, 2),
                Focusable = false
            };
            chkAlign.Checked += (s, e) => { liveAlignToPos = true; ForceRefresh(); };
            chkAlign.Unchecked += (s, e) => { liveAlignToPos = false; ForceRefresh(); };
            txtStop = MakeTicksBox(liveStop, v => liveStop = v);
            txtTarget = MakeTicksBox(liveTarget, v => liveTarget = v);
            var lblStop = new TextBlock { Text = "SL ticks", Foreground = panelText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) };
            var lblTarget = new TextBlock { Text = "TP ticks", Foreground = panelText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };

            bool placed = UseChartTraderPanel && BuildChartTraderPanel(bMinus, bPlus, bBuyM, bSellM, bCancel, bFlat, lblStop, lblTarget);
            if (!placed)
            {
                // fallback: chart toolbar
                lblRoute.Margin = new Thickness(6, 0, 4, 0);
                lblQty.Margin = new Thickness(4, 0, 4, 0);
                lblQty.MinWidth = 70;
                foreach (FrameworkElement el in new FrameworkElement[] { lblRoute, bMinus, lblQty, bPlus, bBuyM, bSellM, btnBuyClick, btnSellClick, bCancel, bFlat,
                                                                         chkBrackets, lblStop, txtStop, lblTarget, txtTarget, chkShowAvg, chkAlign })
                {
                    if (el is Button) ((Button)el).Margin = new Thickness(2, 0, 2, 0);
                    if (el is Border) { ((Border)el).Width = 24; ((Border)el).Margin = new Thickness(2, 0, 2, 0); }
                    uiItems.Add(el);
                    chartWindow.MainMenu.Add(el);
                }
                onToolbar = true;
            }

            ChartControl.PreviewMouseLeftButtonDown += OnChartMouseDown;
            ChartControl.PreviewMouseMove += OnChartMouseMove;
            ChartControl.PreviewMouseLeftButtonUp += OnChartMouseUp;
            ChartControl.PreviewKeyDown += OnChartKeyDown;
            chartWindow.MainTabControl.SelectionChanged += OnTabChanged;

            uiBuilt = true;
            UpdateLabels();
            UpdateVisibility();
        }

        // Adds our own block as a new row at the bottom of the Chart Trader panel (same technique as
        // NinjaTrader's official ChartTraderCustomButtonsExample).
        private bool BuildChartTraderPanel(Border bMinus, Border bPlus, Button bBuyM, Button bSellM, Button bCancel, Button bFlat,
                                           TextBlock lblStop, TextBlock lblTarget)
        {
            var ct = chartWindow.FindFirst("ChartWindowChartTraderControl") as NinjaTrader.Gui.Chart.ChartTrader;
            if (ct == null) return false;
            chartTraderGrid = ct.Content as Grid;
            if (chartTraderGrid == null) return false;

            panel = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // qty row: [-] label [+]
            var qtyGrid = new Grid();
            qtyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            qtyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            qtyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(bMinus, 0); Grid.SetColumn(lblQty, 1); Grid.SetColumn(bPlus, 2);
            qtyGrid.Children.Add(bMinus); qtyGrid.Children.Add(lblQty); qtyGrid.Children.Add(bPlus);

            AddPanelRow(lblRoute, null);
            AddPanelRow(qtyGrid, null);
            AddPanelRow(bBuyM, bSellM);
            AddPanelRow(btnBuyClick, btnSellClick);
            AddPanelRow(bCancel, bFlat);

            // brackets: [x] Brackets   /   SL ticks [ 80 ]  TP ticks [ 160 ]
            var ticksGrid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ticksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(lblStop, 0); Grid.SetColumn(txtStop, 1); Grid.SetColumn(lblTarget, 2); Grid.SetColumn(txtTarget, 3);
            ticksGrid.Children.Add(lblStop); ticksGrid.Children.Add(txtStop); ticksGrid.Children.Add(lblTarget); ticksGrid.Children.Add(txtTarget);

            AddPanelRow(chkBrackets, null);
            AddPanelRow(ticksGrid, null);
            AddPanelRow(chkShowAvg, null);
            AddPanelRow(chkAlign, null);

            panelRow = new RowDefinition { Height = GridLength.Auto };
            chartTraderGrid.RowDefinitions.Add(panelRow);
            Grid.SetRow(panel, chartTraderGrid.RowDefinitions.Count - 1);
            Grid.SetColumnSpan(panel, Math.Max(1, chartTraderGrid.ColumnDefinitions.Count));
            chartTraderGrid.Children.Add(panel);
            uiItems.Add(panel);
            return true;
        }

        private void AddPanelRow(FrameworkElement left, FrameworkElement right)
        {
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int r = panel.RowDefinitions.Count - 1;
            Grid.SetRow(left, r);
            Grid.SetColumn(left, 0);
            if (right == null) Grid.SetColumnSpan(left, 2);
            panel.Children.Add(left);
            if (right != null)
            {
                Grid.SetRow(right, r);
                Grid.SetColumn(right, 1);
                panel.Children.Add(right);
            }
        }

        // numeric ticks field: applied on Enter or when it loses focus; invalid input is reverted
        private TextBox MakeTicksBox(int initial, Action<int> apply)
        {
            var tb = new TextBox
            {
                Text = initial.ToString(CultureInfo.InvariantCulture),
                MinWidth = 44,
                Margin = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            Action commit = () =>
            {
                int v;
                if (int.TryParse(tb.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v >= 0 && v <= 10000)
                {
                    apply(v);
                    UpdateLabels();   // risk sizing depends on the stop
                }
                else
                {
                    Warn("ticks must be a whole number between 0 and 10000");
                }
                tb.Text = (tb == txtStop ? liveStop : liveTarget).ToString(CultureInfo.InvariantCulture);
            };
            tb.LostFocus += (s, e) => commit();
            tb.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { commit(); Keyboard.ClearFocus(); e.Handled = true; }
            };
            return tb;
        }

        // plain clickable box (used for + / -): a Border with a centered TextBlock, so it never depends on the button theme
        private Border MakeBoxButton(string text, Action click)
        {
            var normal = Brushes.DimGray;
            var hover = new SolidColorBrush(Color.FromRgb(130, 130, 130));
            hover.Freeze();
            var b = new Border
            {
                Background = normal,
                Margin = new Thickness(1),
                MinHeight = 24,
                MinWidth = 0,
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = text,
                    Foreground = Brushes.White,
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center
                }
            };
            b.MouseEnter += (s, e) => b.Background = hover;
            b.MouseLeave += (s, e) => b.Background = normal;
            b.MouseLeftButtonUp += (s, e) => { click(); e.Handled = true; };
            return b;
        }

        private Button MakeButton(string text, Brush bg, RoutedEventHandler click)
        {
            var b = new Button
            {
                Content = new TextBlock
                {
                    Text = text,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Background = bg,
                Foreground = Brushes.White,
                Margin = new Thickness(1, 1, 1, 1),
                Padding = new Thickness(6, 2, 6, 2),
                MinHeight = 24,
                BorderBrush = Brushes.Transparent,
                Focusable = false
            };
            b.Click += click;
            return b;
        }

        private void RemoveUi()
        {
            if (ChartControl != null)
            {
                ChartControl.PreviewMouseLeftButtonDown -= OnChartMouseDown;
                ChartControl.PreviewMouseMove -= OnChartMouseMove;
                ChartControl.PreviewMouseLeftButtonUp -= OnChartMouseUp;
                ChartControl.PreviewKeyDown -= OnChartKeyDown;
            }
            if (chartWindow != null)
            {
                chartWindow.MainTabControl.SelectionChanged -= OnTabChanged;
                if (onToolbar)
                    foreach (var el in uiItems) chartWindow.MainMenu.Remove(el);
            }
            if (chartTraderGrid != null && panel != null)
            {
                chartTraderGrid.Children.Remove(panel);
                if (panelRow != null) chartTraderGrid.RowDefinitions.Remove(panelRow);
            }
            uiItems.Clear();
            panel = null; panelRow = null; chartTraderGrid = null;
            uiBuilt = false;
        }

        private void UpdateLabels()
        {
            if (lblQty == null) return;
            string size = LegsText(Legs(CurrentUnits()));
            lblQty.Text = SizeByRisk ? "Risk $" + RiskDollars.ToString("F0", CultureInfo.InvariantCulture) + " = " + size : "Qty " + size;
        }

        private void SetArmed(int a)
        {
            armed = a;
            if (btnBuyClick == null) return;
            btnBuyClick.Background = a == 1 ? BuyColor : Brushes.DimGray;
            btnSellClick.Background = a == -1 ? SellColor : Brushes.DimGray;
            if (ChartControl != null) ChartControl.Cursor = a != 0 ? Cursors.Cross : null;
        }

        private bool TabSelected()
        {
            if (chartWindow == null) return false;
            foreach (TabItem tab in chartWindow.MainTabControl.Items)
            {
                var ct = tab.Content as NinjaTrader.Gui.Chart.ChartTab;
                if (ct != null && ct.ChartControl == ChartControl && tab == chartWindow.MainTabControl.SelectedItem)
                    return true;
            }
            return false;
        }

        private void OnTabChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateVisibility();
        }

        private void UpdateVisibility()
        {
            Visibility v = TabSelected() ? Visibility.Visible : Visibility.Collapsed;
            foreach (var el in uiItems) el.Visibility = v;
            if (v == Visibility.Collapsed) { SetArmed(0); CancelDrag(); }
        }
        #endregion

        #region Mouse: click-to-place, X / TP / SL buttons, drag to move
        private void OnChartKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            if (dragItem != null) { CancelDrag(); e.Handled = true; }
            else if (armed != 0) { SetArmed(0); e.Handled = true; }
        }

        private bool MousePixels(MouseEventArgs e, out float x, out float y)
        {
            Point p = e.GetPosition(ChartControl as IInputElement);
            x = ChartingExtensions.ConvertToHorizontalPixels(p.X, ChartControl.PresentationSource);
            y = ChartingExtensions.ConvertToVerticalPixels(p.Y, ChartControl.PresentationSource);
            return ChartPanel != null && y >= ChartPanel.Y && y <= ChartPanel.Y + ChartPanel.H;
        }

        // part: 0 = label, 1 = X, 2 = SL button, 3 = TP button
        private HitItem HitTest(float x, float y, out int part)
        {
            part = -1;
            lock (drawnOrderLines)
                foreach (HitItem h in drawnOrderLines)
                {
                    if (h.HasClose && h.CloseBox.Contains(x, y)) { part = 1; return h; }
                    if (h.HasSlTp && h.SlBox.Contains(x, y)) { part = 2; return h; }
                    if (h.HasSlTp && h.TpBox.Contains(x, y)) { part = 3; return h; }
                    if (h.Label.Contains(x, y)) { part = 0; return h; }
                }
            return null;
        }

        private void OnChartMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (lastScale == null) return;
            float x, y;
            if (!MousePixels(e, out x, out y)) return;

            if (armed != 0)
            {
                double price = Instrument.MasterInstrument.RoundToTickSize(lastScale.GetValueByY(y));
                bool isLong = armed > 0;
                double cur = lastPrice;
                OrderType type;
                if (cur <= 0 || price == cur)
                    type = OrderType.Limit;
                else
                    type = (isLong ? price < cur : price > cur) ? OrderType.Limit : OrderType.StopMarket;

                PlaceEntry(isLong, type, price);
                SetArmed(0);
                e.Handled = true;
                return;
            }

            int part;
            HitItem hit = HitTest(x, y, out part);
            if (hit == null) return;
            e.Handled = true;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

            // X, or shift + click on the label = remove
            if (part == 1 || (part == 0 && shift && hit.Kind != 3))
            {
                if (hit.Kind == 0) { if (account != null) account.Cancel(hit.Orders); }
                else if (hit.Kind == 1) lock (sync) hit.Info.StopTicks = 0;
                else if (hit.Kind == 2) lock (sync) hit.Info.TargetTicks = 0;
                ForceRefresh();
                return;
            }

            // SL / TP buttons
            if (part == 2 || part == 3)
            {
                bool sl = part == 2;
                if (hit.Kind == 0 && hit.Info != null)
                {
                    lock (sync)
                    {
                        if (sl && hit.Info.StopTicks <= 0) hit.Info.StopTicks = liveStop > 0 ? liveStop : 80;
                        if (!sl && hit.Info.TargetTicks <= 0) hit.Info.TargetTicks = liveTarget > 0 ? liveTarget : 160;
                    }
                }
                else if (hit.Kind == 3)
                {
                    AddPositionExit(sl);
                }
                ForceRefresh();
                return;
            }

            // label: start dragging (orders and pending SL/TP; the position line is not draggable)
            if (hit.Kind == 3) return;
            dragItem = hit;
            dragActive = false;
            dragStartY = y;
            dragPrice = hit.Price;
            ChartControl.CaptureMouse();
        }

        private void OnChartMouseMove(object sender, MouseEventArgs e)
        {
            if (lastScale == null) return;
            float x, y;
            bool inPanel = MousePixels(e, out x, out y);

            if (dragItem == null)
            {
                // cursor feedback over our labels/buttons (only touched when the state changes)
                int part = -1;
                HitItem h = armed == 0 && inPanel ? HitTest(x, y, out part) : null;
                int state = h == null ? 0 : (part == 0 && h.Kind != 3 ? 1 : 2);
                if (state != cursorState)
                {
                    cursorState = state;
                    ChartControl.Cursor = state == 1 ? Cursors.SizeNS : state == 2 ? Cursors.Hand : null;
                }
                return;
            }

            if (!dragActive && Math.Abs(y - dragStartY) > 3) dragActive = true;
            if (dragActive)
            {
                float yc = Math.Max(ChartPanel.Y, Math.Min(ChartPanel.Y + ChartPanel.H, y));
                dragPrice = Instrument.MasterInstrument.RoundToTickSize(lastScale.GetValueByY(yc));
                ForceRefresh();
            }
            e.Handled = true;
        }

        private void OnChartMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (dragItem == null) return;
            HitItem item = dragItem;
            bool moved = dragActive && dragPrice != item.Price;
            double target = dragPrice;
            CancelDrag();
            if (moved)
            {
                if (item.Kind == 0) MoveOrders(item.Orders, target);
                else MovePending(item, target);
            }
            e.Handled = true;
        }

        private void CancelDrag()
        {
            dragItem = null;
            dragActive = false;
            if (ChartControl != null && ChartControl.IsMouseCaptured) ChartControl.ReleaseMouseCapture();
            if (ChartControl != null) ChartControl.Cursor = armed != 0 ? Cursors.Cross : null;
            cursorState = 0;
            ForceRefresh();
        }

        // pending SL/TP of an unfilled entry: stored as a distance in ticks from the entry price
        private void MovePending(HitItem item, double newPrice)
        {
            bool sl = item.Kind == 1;
            bool belowEntry = newPrice < item.EntryPrice;
            bool ok = sl ? (item.IsLong ? belowEntry : !belowEntry) : (item.IsLong ? !belowEntry : belowEntry);
            if (!ok || newPrice == item.EntryPrice)
            {
                Warn((sl ? "SL" : "TP") + " must be on the " + ((sl == item.IsLong) ? "lower" : "upper") + " side of the entry");
                return;
            }
            int ticks = (int)Math.Round(Math.Abs(newPrice - item.EntryPrice) / item.Tick);
            lock (sync)
            {
                if (sl) item.Info.StopTicks = ticks;
                else item.Info.TargetTicks = ticks;
            }
            ForceRefresh();
        }

        private void MoveOrders(List<Order> orders, double newPrice)
        {
            if (account == null) return;
            string why;
            if (!AccountAllowed(out why)) { Warn(why); return; }

            var changed = new List<Order>();
            foreach (Order o in orders)
            {
                if (Order.IsTerminalState(o.OrderState)) continue;
                double p = o.Instrument.MasterInstrument.RoundToTickSize(newPrice);

                // moved through the market: a stop would trigger at once, a limit would fill at once -> refuse
                if (lastPrice > 0)
                {
                    bool buy = IsBuy(o.OrderAction);
                    bool isStop = o.OrderType == OrderType.StopMarket || o.OrderType == OrderType.StopLimit;
                    bool wrongSide = isStop ? (buy ? p <= lastPrice : p >= lastPrice)
                                            : (buy ? p >= lastPrice : p <= lastPrice);
                    if (wrongSide)
                    {
                        Warn(string.Format(CultureInfo.InvariantCulture,
                            "not moved: a {0} {1} at {2} would be on the wrong side of the market ({3}) and execute at once. Use Flat / Buy-Sell Mkt to exit now.",
                            buy ? "buy" : "sell", isStop ? "stop" : "limit", p, lastPrice));
                        return;
                    }
                }

                if (o.OrderType == OrderType.Limit)
                    o.LimitPriceChanged = p;
                else if (o.OrderType == OrderType.StopMarket || o.OrderType == OrderType.StopLimit)
                    o.StopPriceChanged = p;
                else
                    continue;
                changed.Add(o);
            }
            if (changed.Count > 0)
            {
                account.Change(changed);
                Print(string.Format(CultureInfo.InvariantCulture, "NQtoMNQRouter: moved {0} order(s) to {1}", changed.Count, newPrice));
            }
        }
        #endregion

        #region Rendering
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            lastScale = chartScale;
            if (RenderTarget == null || account == null || textFormat == null) return;
            if (dxBuy == null) OnRenderTargetChanged();
            if (dxBuy == null) return;

            float xRight = ChartPanel.X + ChartPanel.W - 4;
            float x0 = ChartPanel.X;
            var newLines = new List<HitItem>();
            float posTpLeft = float.NaN;   // left edge of the position's TP button (for "align TP/SL to position")

            // ---- combined position of both contracts + open P&L (priced off this chart, same price for mini and micro)
            double signedPts = 0, pnl = 0, microUnits = 0;
            var parts = new List<string>();
            lock (account.Positions)
            {
                foreach (Position pos in account.Positions)
                {
                    if (!IsOurInstrument(pos.Instrument) || pos.MarketPosition == MarketPosition.Flat) continue;
                    int dir = pos.MarketPosition == MarketPosition.Long ? 1 : -1;
                    double pv = pos.Instrument.MasterInstrument.PointValue;
                    double w = pos.Quantity * pv;               // weight by $ per point
                    signedPts += dir * w * pos.AveragePrice;
                    microUnits += dir * w;
                    if (lastPrice > 0) pnl += dir * (lastPrice - pos.AveragePrice) * pos.Quantity * pv;
                    parts.Add(pos.Quantity + " " + pos.Instrument.MasterInstrument.Name);
                }
            }
            if (parts.Count > 0 && microUnits != 0)
            {
                double avg = signedPts / microUnits;
                float y = chartScale.GetYByValue(avg);
                if (y >= ChartPanel.Y && y <= ChartPanel.Y + ChartPanel.H)
                {
                    string head = (microUnits > 0 ? "Long " : "Short ") + string.Join(" + ", parts)
                                + (liveShowAvg ? "  avg " + Instrument.MasterInstrument.FormatPrice(Instrument.MasterInstrument.RoundToTickSize(avg)) : "")
                                + "  ";
                    string pnlText = string.Format(CultureInfo.InvariantCulture, "{0}{1:N2} $", pnl >= 0 ? "+" : "", pnl);
                    RenderTarget.DrawLine(new SharpDX.Vector2(x0, y), new SharpDX.Vector2(xRight, y), dxPos, 2f);
                    SharpDX.RectangleF pl = DrawTwoColorLabel(head, pnlText, xRight - 330, y, dxPos, pnl >= 0 ? dxProfit : dxLoss);
                    var pItem = new HitItem { Kind = 3, Price = avg, Label = pl, HasSlTp = true, IsLong = microUnits > 0 };
                    pItem.SlBox = DrawTextButton(pl, "SL", dxLoss, GapSlToNext);
                    pItem.TpBox = DrawTextButton(pItem.SlBox, "TP", dxProfit, GapTpToSl);
                    posTpLeft = pItem.TpBox.Left;
                    newLines.Add(pItem);
                }
            }


            // ---- working orders, grouped by side + type + price: "Entry Buy LMT 1 NQ + 8 MNQ", "TP Sell LMT 25 MNQ"
            var groups = OurWorkingOrders()
                .Select(o => new { o, price = o.OrderType == OrderType.Limit ? o.LimitPrice : o.StopPrice })
                .GroupBy(x => new { x.price, buy = IsBuy(x.o.OrderAction), x.o.OrderType, role = RoleOf(x.o) });

            foreach (var g in groups)
            {
                var orders = g.Select(x => x.o).ToList();
                bool isEntry = g.Key.role == "Entry";
                EntryInfo info = null;
                if (isEntry)
                    info = GetEntryInfo(orders[0]);
                double tick = orders[0].Instrument.MasterInstrument.TickSize;

                // pending SL / TP of a not-yet-filled entry (dashed, draggable)
                if (info != null)
                {
                    for (int k = 1; k <= 2; k++)
                    {
                        int ticks = k == 1 ? info.StopTicks : info.TargetTicks;
                        if (ticks <= 0) continue;
                        bool slSide = k == 1;
                        double pp = info.IsLong == slSide ? g.Key.price - ticks * tick : g.Key.price + ticks * tick;
                        bool pDrag = dragItem != null && dragActive && dragItem.Kind == k && dragItem.Info == info;
                        if (pDrag) pp = dragPrice;
                        float yp = chartScale.GetYByValue(pp);
                        if (yp < ChartPanel.Y || yp > ChartPanel.Y + ChartPanel.H) continue;

                        SharpDX.Direct2D1.Brush pb = slSide ? dxLoss : dxProfit;
                        double pts = Math.Abs(pp - g.Key.price);
                        string ptxt = string.Format(CultureInfo.InvariantCulture, "{0} (pending) @ {1}  {2} pts",
                            slSide ? "SL" : "TP", Instrument.MasterInstrument.FormatPrice(pp), pts.ToString("0.00", CultureInfo.InvariantCulture));
                        RenderTarget.DrawLine(new SharpDX.Vector2(x0, yp), new SharpDX.Vector2(xRight, yp), pb, 1f, dashStyle);
                        double pendPnl = 0;
                        foreach (Order o in orders)
                            pendPnl += (info.IsLong ? 1 : -1) * (pp - g.Key.price) * (o.Quantity - o.Filled) * o.Instrument.MasterInstrument.PointValue;
                        SharpDX.RectangleF pl, px;
                        DrawExitBoxes(ptxt, pb, yp, pendPnl, true, xRight, posTpLeft, out px, out pl);
                        newLines.Add(new HitItem
                        {
                            Kind = k,
                            Price = pp,
                            Label = pl,
                            CloseBox = px,
                            HasClose = true,
                            Info = info,
                            EntryPrice = g.Key.price,
                            IsLong = info.IsLong,
                            Tick = tick,
                            Orders = orders
                        });
                    }
                }

                float y = chartScale.GetYByValue(g.Key.price);
                if (y < ChartPanel.Y || y > ChartPanel.Y + ChartPanel.H) continue;

                string qtyText = string.Join(" + ", orders
                    .GroupBy(o => o.Instrument.MasterInstrument.Name)
                    .OrderByDescending(gg => gg.First().Instrument.MasterInstrument.PointValue)
                    .Select(gg => gg.Sum(o => o.Quantity - o.Filled) + " " + gg.Key));
                string kind = g.Key.OrderType == OrderType.Limit ? "LMT" : "STP";
                string text = string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} @ {4}",
                    g.Key.role, g.Key.buy ? "Buy" : "Sell", kind, qtyText, Instrument.MasterInstrument.FormatPrice(g.Key.price));

                SharpDX.Direct2D1.Brush br = g.Key.role == "TP" ? dxProfit : g.Key.role == "SL" ? dxLoss : (g.Key.buy ? dxBuy : dxSell);
                bool isDragged = dragItem != null && dragActive && dragItem.Kind == 0 && dragItem.Orders.Count > 0 && orders.Contains(dragItem.Orders[0]);

                RenderTarget.DrawLine(new SharpDX.Vector2(x0, y), new SharpDX.Vector2(xRight, y), br, 1f);
                SharpDX.RectangleF label, box;
                if (!isEntry)
                {
                    // what this exit makes or loses if it fills, against the position's average price
                    double exitPnl = 0;
                    bool any = false;
                    foreach (Order o in orders)
                    {
                        Position pos = GetPosition(o.Instrument);
                        if (pos == null) continue;
                        any = true;
                        exitPnl += (pos.MarketPosition == MarketPosition.Long ? 1 : -1) * (g.Key.price - pos.AveragePrice)
                                 * (o.Quantity - o.Filled) * o.Instrument.MasterInstrument.PointValue;
                    }
                    DrawExitBoxes(text, br, y, exitPnl, any, xRight, posTpLeft, out box, out label);
                }
                else
                {
                    label = DrawLabel(text, xRight, y, br);
                    box = DrawCloseBox(label, GapXToLabel);
                }
                var item = new HitItem { Kind = 0, Price = g.Key.price, Label = label, CloseBox = box, HasClose = true, Orders = orders, Info = info };
                if (info != null)
                {
                    item.HasSlTp = true;
                    item.SlBox = DrawTextButton(box, "SL", dxLoss, GapSlToNext);
                    item.TpBox = DrawTextButton(item.SlBox, "TP", dxProfit, GapTpToSl);
                }

                // drag preview: dashed line + new price and distance
                if (isDragged)
                {
                    float yd = chartScale.GetYByValue(dragPrice);
                    RenderTarget.DrawLine(new SharpDX.Vector2(x0, yd), new SharpDX.Vector2(xRight, yd), br, 2f, dashStyle);
                    double diffPts = dragPrice - g.Key.price;
                    DrawLabel(string.Format(CultureInfo.InvariantCulture, "move to {0}  ({1}{2} pts)",
                        Instrument.MasterInstrument.FormatPrice(dragPrice), diffPts >= 0 ? "+" : "", diffPts.ToString("0.00", CultureInfo.InvariantCulture)),
                        xRight, yd, br);
                }

                newLines.Add(item);
            }

            lock (drawnOrderLines)
            {
                drawnOrderLines.Clear();
                drawnOrderLines.AddRange(newLines);
            }

            // ---- route badge on the chart, top-left
            string why;
            string badge = routeText + "  |  " + (account != null ? account.Name : "no account")
                         + (AccountAllowed(out why) ? "" : "  |  BLOCKED: " + why);
            DrawLabel(badge, ChartPanel.X + ChartPanel.W / 2f, ChartPanel.Y + 14, routeOk ? dxPos : dxSell, LabelAlign.Center);
        }

        private static bool IsBuy(OrderAction a)
        {
            return a == OrderAction.Buy || a == OrderAction.BuyToCover;
        }

        private enum LabelAlign { Right, Center, Left }

        // gaps between the boxes on a line (pixels)
        private const float GapXToLabel = 10f;   // [X] -10- [description]
        private const float GapLabelToMoney = 6f;    // [description] -6- [$]
        private const float GapSlToNext = 12f;   // [SL] -12- [X] / [position label]
        private const float GapTpToSl = 4f;    // [TP] -4- [SL]

        // label right-aligned at x (Right) or centered on x (Center)
        private SharpDX.RectangleF DrawLabel(string text, float xRight, float yCenter, SharpDX.Direct2D1.Brush bg,
                                             LabelAlign align = LabelAlign.Right, SharpDX.Direct2D1.Brush textBrush = null)
        {
            using (var layout = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, text, textFormat, 1000, 30))
            {
                float w = layout.Metrics.Width + 10, h = layout.Metrics.Height + 4;
                float x = align == LabelAlign.Center ? xRight - w / 2f : align == LabelAlign.Left ? xRight : xRight - w;
                var rect = new SharpDX.RectangleF(x, yCenter - h / 2f, w, h);
                RenderTarget.FillRectangle(rect, dxBg);
                RenderTarget.DrawRectangle(rect, bg, 1f);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(x + 5, yCenter - h / 2f + 2), layout, textBrush ?? dxText);
                return rect;
            }
        }

        // label with a white part followed by a colored part, right-aligned at xRight
        private SharpDX.RectangleF DrawTwoColorLabel(string white, string colored, float xRight, float yCenter,
                                                     SharpDX.Direct2D1.Brush border, SharpDX.Direct2D1.Brush color)
        {
            using (var l1 = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, white, textFormat, 1000, 30))
            using (var l2 = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, colored, textFormat, 1000, 30))
            {
                float w1 = l1.Metrics.WidthIncludingTrailingWhitespace;
                float w = w1 + l2.Metrics.Width + 10;
                float h = Math.Max(l1.Metrics.Height, l2.Metrics.Height) + 4;
                float x = xRight - w;
                var rect = new SharpDX.RectangleF(x, yCenter - h / 2f, w, h);
                RenderTarget.FillRectangle(rect, dxBg);
                RenderTarget.DrawRectangle(rect, border, 1f);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(x + 5, yCenter - h / 2f + 2), l1, dxText);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(x + 5 + w1, yCenter - h / 2f + 2), l2, color);
                return rect;
            }
        }

        // [X] -10- [description] -6- [$]
        //   aligned right (default)        : the $ box ends at xRight
        //   aligned to the position line   : the X starts where the position's TP button starts
        private void DrawExitBoxes(string text, SharpDX.Direct2D1.Brush br, float y, double pnl, bool showPnl,
                                   float xRight, float posTpLeft, out SharpDX.RectangleF closeBox, out SharpDX.RectangleF label)
        {
            if (liveAlignToPos && !float.IsNaN(posTpLeft))
            {
                float h = LabelHeight(text);
                closeBox = DrawCloseBoxAt(new SharpDX.RectangleF(posTpLeft, y - h / 2f, h, h));
                label = DrawLabel(text, closeBox.Right + GapXToLabel, y, br, LabelAlign.Left);
                if (showPnl) DrawMoneyBox(label.Right + GapLabelToMoney, y, pnl, LabelAlign.Left);
            }
            else
            {
                float labelRight = showPnl ? DrawMoneyBox(xRight, y, pnl).Left - GapLabelToMoney : xRight;
                label = DrawLabel(text, labelRight, y, br);
                closeBox = DrawCloseBox(label, GapXToLabel);
            }
        }

        private float LabelHeight(string text)
        {
            using (var layout = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, text, textFormat, 1000, 30))
                return layout.Metrics.Height + 4;
        }

        // "+$2,000.00" (buy color) / "-$532.50" (sell color) box, right-aligned at x (or starting at x with Left)
        private SharpDX.RectangleF DrawMoneyBox(float xRight, float yCenter, double value, LabelAlign align = LabelAlign.Right)
        {
            string text = (value >= 0 ? "+$" : "-$") + Math.Abs(value).ToString("N2", CultureInfo.InvariantCulture);
            SharpDX.Direct2D1.Brush color = value >= 0 ? dxProfit : dxLoss;
            using (var layout = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, text, textFormat, 1000, 30))
            {
                float w = layout.Metrics.Width + 10, h = layout.Metrics.Height + 4;
                var r = new SharpDX.RectangleF(align == LabelAlign.Left ? xRight : xRight - w, yCenter - h / 2f, w, h);
                RenderTarget.FillRectangle(r, dxBg);
                RenderTarget.DrawRectangle(r, color, 1f);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(r.Left + 5, r.Top + (h - layout.Metrics.Height) / 2f), layout, color);
                return r;
            }
        }

        // red X square on the left of a label
        private SharpDX.RectangleF DrawCloseBox(SharpDX.RectangleF label, float gap)
        {
            float bs = label.Height;
            return DrawCloseBoxAt(new SharpDX.RectangleF(label.Left - bs - gap, label.Top, bs, bs));
        }

        private SharpDX.RectangleF DrawCloseBoxAt(SharpDX.RectangleF box)
        {
            float bs = box.Height;
            float inset = Math.Max(3f, bs * 0.28f);
            float stroke = Math.Max(1.5f, bs / 12f);
            RenderTarget.FillRectangle(box, dxX);
            RenderTarget.DrawRectangle(box, dxText, 1f);
            RenderTarget.DrawLine(new SharpDX.Vector2(box.Left + inset, box.Top + inset), new SharpDX.Vector2(box.Right - inset, box.Bottom - inset), dxText, stroke);
            RenderTarget.DrawLine(new SharpDX.Vector2(box.Right - inset, box.Top + inset), new SharpDX.Vector2(box.Left + inset, box.Bottom - inset), dxText, stroke);
            return box;
        }

        // small filled button with text, placed on the left of 'rightOf'
        private SharpDX.RectangleF DrawTextButton(SharpDX.RectangleF rightOf, string text, SharpDX.Direct2D1.Brush fill, float gap)
        {
            float h = rightOf.Height;
            float w = h * 1.4f;
            var r = new SharpDX.RectangleF(rightOf.Left - w - gap, rightOf.Top, w, h);
            RenderTarget.FillRectangle(r, fill);
            RenderTarget.DrawRectangle(r, dxText, 1f);
            using (var layout = new SharpDX.DirectWrite.TextLayout(Core.Globals.DirectWriteFactory, text, textFormat, 100, 30))
            {
                float tx = r.Left + (w - layout.Metrics.Width) / 2f, ty = r.Top + (h - layout.Metrics.Height) / 2f;
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(tx, ty), layout, dxText);
            }
            return r;
        }

        public override void OnRenderTargetChanged()
        {
            DisposeDx();
            if (RenderTarget == null) return;
            dxBuy = (BuyColor ?? Brushes.DodgerBlue).ToDxBrush(RenderTarget);
            dxSell = (SellColor ?? Brushes.Crimson).ToDxBrush(RenderTarget);
            dxPos = (PosColor ?? Brushes.MediumPurple).ToDxBrush(RenderTarget);
            dxText = Brushes.White.ToDxBrush(RenderTarget);
            dxX = new SolidColorBrush(Color.FromRgb(200, 30, 30)).ToDxBrush(RenderTarget);
            dxProfit = (BuyColor ?? Brushes.DodgerBlue).ToDxBrush(RenderTarget);   // profit = buy color
            dxLoss = (SellColor ?? Brushes.Crimson).ToDxBrush(RenderTarget);      // loss   = sell color
            dxBg = new SolidColorBrush(Color.FromArgb(200, 20, 20, 28)).ToDxBrush(RenderTarget);
            dashStyle = new SharpDX.Direct2D1.StrokeStyle(Core.Globals.D2DFactory,
                new SharpDX.Direct2D1.StrokeStyleProperties { DashStyle = SharpDX.Direct2D1.DashStyle.Dash });
        }

        private void DisposeDx()
        {
            if (dxBuy != null) { dxBuy.Dispose(); dxBuy = null; }
            if (dxSell != null) { dxSell.Dispose(); dxSell = null; }
            if (dxPos != null) { dxPos.Dispose(); dxPos = null; }
            if (dxText != null) { dxText.Dispose(); dxText = null; }
            if (dxX != null) { dxX.Dispose(); dxX = null; }
            if (dxProfit != null) { dxProfit.Dispose(); dxProfit = null; }
            if (dxLoss != null) { dxLoss.Dispose(); dxLoss = null; }
            if (dxBg != null) { dxBg.Dispose(); dxBg = null; }
            if (dashStyle != null) { dashStyle.Dispose(); dashStyle = null; }
        }
        #endregion

        #region Properties
        // ===== Account =====
        [Display(Name = "Account name", Description = "Exact account name, e.g. Sim101.", Order = 0, GroupName = "1. Account")]
        public string AccountName { get; set; }

        [Display(Name = "Allow live accounts", Description = "Off: the tool refuses to trade anything that is not a Sim/Playback account.", Order = 1, GroupName = "1. Account")]
        public bool AllowLiveAccounts { get; set; }

        // ===== Panel =====
        [Display(Name = "Buttons in Chart Trader panel", Description = "On: buttons go in the Chart Trader panel (Chart Trader must be visible, not hidden). Off or not available: chart toolbar.", Order = 2, GroupName = "1. Account")]
        public bool UseChartTraderPanel { get; set; }

        // ===== Routing =====
        [Display(Name = "Route to micro", Description = "NQ->MNQ, ES->MES, YM->MYM, RTY->M2K, GC->MGC, CL->MCL, same contract month. Off: trade the chart contract.", Order = 0, GroupName = "2. Routing")]
        public bool RouteToMicro { get; set; }

        [Display(Name = "Smart contracts", Description = "Split the size into whole minis + remaining micros (23 MNQ -> 2 NQ + 3 MNQ). Same exposure, fewer commissions.", Order = 1, GroupName = "2. Routing")]
        public bool SmartContracts { get; set; }

        // ===== Size =====
        [Range(1, 1000)]
        [Display(Name = "Default qty (micros)", Description = "Starting size in micro contracts (10 = 1 NQ). Change it live with -/+.", Order = 0, GroupName = "3. Size")]
        public int DefaultQty { get; set; }

        [Range(1, 1000)]
        [Display(Name = "Max qty (micros)", Description = "Hard cap per order, in micro contracts.", Order = 1, GroupName = "3. Size")]
        public int MaxMicroQty { get; set; }

        [Display(Name = "Size by risk", Description = "On: size = Risk $ / (Stop ticks x tick value of the traded contract).", Order = 2, GroupName = "3. Size")]
        public bool SizeByRisk { get; set; }

        [Range(1, 100000)]
        [Display(Name = "Risk $", Order = 3, GroupName = "3. Size")]
        public double RiskDollars { get; set; }

        // ===== Brackets =====
        [Display(Name = "Use brackets", Description = "Starting value of the Brackets checkbox in the panel. On fill, send a stop and a target (OCO) for the filled quantity.", Order = 0, GroupName = "4. Brackets")]
        public bool UseBrackets { get; set; }

        [Range(1, 10000)]
        [Display(Name = "Stop (ticks)", Description = "4 ticks = 1 point on NQ/MNQ.", Order = 1, GroupName = "4. Brackets")]
        public int StopTicks { get; set; }

        [Range(0, 10000)]
        [Display(Name = "Target (ticks)", Description = "0 = no target.", Order = 2, GroupName = "4. Brackets")]
        public int TargetTicks { get; set; }

        // ===== Visual =====

        [Display(Name = "Show avg price", Description = "Starting value of the 'Show avg price' checkbox: average price in the position label.", Order = 10, GroupName = "5. Visual")]
        public bool ShowAvgPrice { get; set; }

        [Display(Name = "Align TP/SL to position", Description = "Starting value of the panel checkbox. Off: TP/SL boxes aligned to the right edge. On: their X starts under the position line's TP button.", Order = 11, GroupName = "5. Visual")]
        public bool AlignExitsToPosition { get; set; }

        [XmlIgnore]
        [Display(Name = "Buy color", Order = 0, GroupName = "5. Visual")]
        public Brush BuyColor { get; set; }

        [Browsable(false)]
        public string BuyColorSerialize
        {
            get { return Serialize.BrushToString(BuyColor); }
            set { BuyColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Sell color", Order = 1, GroupName = "5. Visual")]
        public Brush SellColor { get; set; }

        [Browsable(false)]
        public string SellColorSerialize
        {
            get { return Serialize.BrushToString(SellColor); }
            set { SellColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Qty text color (panel)", Description = "Color of the size text in the Chart Trader panel. Dark for light window themes.", Order = 3, GroupName = "5. Visual")]
        public Brush QtyTextColor { get; set; }

        [Browsable(false)]
        public string QtyTextColorSerialize
        {
            get { return Serialize.BrushToString(QtyTextColor); }
            set { QtyTextColor = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Position color", Order = 2, GroupName = "5. Visual")]
        public Brush PosColor { get; set; }

        [Browsable(false)]
        public string PosColorSerialize
        {
            get { return Serialize.BrushToString(PosColor); }
            set { PosColor = Serialize.StringToBrush(value); }
        }
        #endregion
    }
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private giuli13.NQtoMNQRouter[] cacheNQtoMNQRouter;
		public giuli13.NQtoMNQRouter NQtoMNQRouter()
		{
			return NQtoMNQRouter(Input);
		}

		public giuli13.NQtoMNQRouter NQtoMNQRouter(ISeries<double> input)
		{
			if (cacheNQtoMNQRouter != null)
				for (int idx = 0; idx < cacheNQtoMNQRouter.Length; idx++)
					if (cacheNQtoMNQRouter[idx] != null &&  cacheNQtoMNQRouter[idx].EqualsInput(input))
						return cacheNQtoMNQRouter[idx];
			return CacheIndicator<giuli13.NQtoMNQRouter>(new giuli13.NQtoMNQRouter(), input, ref cacheNQtoMNQRouter);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.giuli13.NQtoMNQRouter NQtoMNQRouter()
		{
			return indicator.NQtoMNQRouter(Input);
		}

		public Indicators.giuli13.NQtoMNQRouter NQtoMNQRouter(ISeries<double> input )
		{
			return indicator.NQtoMNQRouter(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.giuli13.NQtoMNQRouter NQtoMNQRouter()
		{
			return indicator.NQtoMNQRouter(Input);
		}

		public Indicators.giuli13.NQtoMNQRouter NQtoMNQRouter(ISeries<double> input )
		{
			return indicator.NQtoMNQRouter(input);
		}
	}
}

#endregion
