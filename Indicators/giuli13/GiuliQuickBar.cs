#region Using declarations
using System;
using System.Windows.Media;

using NinjaTrader.Gui.Chart;

using SW = System.Windows;
using SWC = System.Windows.Controls;
#endregion

// Shared quick-settings bar at the bottom right of the chart window (on the tab strip).
// Used by DeltaFootprint, LegVolumeProfile and any other giuli13 indicator:
//   - the first indicator creates the bar, the next ones add their own group of switches to it
//   - groups are separated by a thin line; switches inside a group too
//   - each group is visible only while the tab of its own chart is selected
//   - when the last group is removed, the bar is removed too
// Keep this file in the Indicators folder (e.g. Indicators\giuli13\GiuliQuickBar.cs).

namespace NinjaTrader.NinjaScript.Indicators.giuli13
{
    public static class GiuliQuickBar
    {
        private const string HostTag = "giuli13.QuickBar.Host";
        private const string GroupSepTag = "giuli13.QuickBar.GroupSep";

        // Creates a new (empty) group in the bar of the chart window, creating the bar if needed.
        // Call on the UI thread. Returns null if the chart window is not available.
        public static SWC.StackPanel AddGroup(ChartControl chartControl, out Chart window)
        {
            window = chartControl != null ? SW.Window.GetWindow(chartControl.Parent) as Chart : null;
            if (window == null)
                return null;

            SWC.Panel host = FindOrCreateHost(window);
            if (host == null)
                return null;

            var group = new SWC.StackPanel
            {
                Orientation = SWC.Orientation.Horizontal,
                VerticalAlignment = SW.VerticalAlignment.Center
            };
            group.Children.Add(MakeGroupLine());   // divider before the group (hidden for the first visible group)
            host.Children.Add(group);
            RefreshSeparators(host);
            return group;
        }

        // Radio-style switch: a ring that gets a green dot when on, label on the right. Independent on / off.
        public static void AddSwitch(SWC.StackPanel group, string text, string tip, bool state, Action<bool> apply)
        {
            if (group == null)
                return;

            // line between two switches of the same group (child 0 is the group separator)
            if (group.Children.Count > 1)
                group.Children.Add(MakeLine(null, 10));

            var ring = new SW.Shapes.Ellipse
            {
                Width = 12,
                Height = 12,
                Stroke = MakeBrush("#FF606060"),
                StrokeThickness = 1.2,
                Fill = Brushes.Transparent
            };
            var dot = new SW.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = MakeBrush("#FF2EC85A"),
                HorizontalAlignment = SW.HorizontalAlignment.Center,
                VerticalAlignment = SW.VerticalAlignment.Center,
                Visibility = state ? SW.Visibility.Visible : SW.Visibility.Hidden
            };
            var mark = new SWC.Grid { Width = 12, Height = 12, VerticalAlignment = SW.VerticalAlignment.Center };
            mark.Children.Add(ring);
            mark.Children.Add(dot);

            var label = new SWC.TextBlock
            {
                Text = text,
                Foreground = MakeBrush("#FF202020"),
                FontSize = 11,
                Margin = new SW.Thickness(4, 0, 0, 0),
                VerticalAlignment = SW.VerticalAlignment.Center
            };

            var item = new SWC.StackPanel
            {
                Orientation = SWC.Orientation.Horizontal,
                Background = Brushes.Transparent,      // whole item clickable
                Margin = new SW.Thickness(10, 0, 2, 0),
                Height = 20,
                Cursor = SW.Input.Cursors.Hand,
                ToolTip = tip
            };
            item.Children.Add(mark);
            item.Children.Add(label);

            bool on = state;
            item.MouseLeftButtonUp += (s, e) =>
            {
                on = !on;
                dot.Visibility = on ? SW.Visibility.Visible : SW.Visibility.Hidden;
                if (apply != null) apply(on);
                e.Handled = true;
            };
            item.MouseLeftButtonDown += (s, e) => e.Handled = true;   // the chart must not react to the click

            group.Children.Add(item);
        }

        // Shows the group only while the tab of 'chartControl' is selected
        public static void UpdateVisibility(Chart window, ChartControl chartControl, SWC.StackPanel group)
        {
            if (window == null || group == null)
                return;

            bool selected = true;
            var tabs = window.MainTabControl;
            if (tabs != null)
            {
                selected = false;
                foreach (object it in tabs.Items)
                {
                    var tab = it as SWC.TabItem;
                    var ct = tab != null ? tab.Content as ChartTab : null;
                    if (ct != null && ct.ChartControl == chartControl && tab == tabs.SelectedItem)
                    {
                        selected = true;
                        break;
                    }
                }
            }
            group.Visibility = selected ? SW.Visibility.Visible : SW.Visibility.Collapsed;
            RefreshSeparators(group.Parent as SWC.Panel);
        }

        // Removes the group; removes the whole bar when it was the last one. Call on the UI thread.
        public static void RemoveGroup(Chart window, SWC.StackPanel group)
        {
            if (group == null)
                return;
            var host = group.Parent as SWC.Panel;
            if (host == null)
                return;

            host.Children.Remove(group);
            if (host.Children.Count == 0)
            {
                var parent = host.Parent as SWC.Panel;
                if (parent != null)
                    parent.Children.Remove(host);
                else if (window != null && window.MainMenu != null)
                    window.MainMenu.Remove(host);
            }
            else
                RefreshSeparators(host);
        }

        // ---------------------------------------------------------------------
        private static SWC.Panel FindOrCreateHost(Chart window)
        {
            var tabs = window.MainTabControl;
            var tabsParent = tabs != null ? tabs.Parent as SWC.Panel : null;

            if (tabsParent != null)
            {
                foreach (object c in tabsParent.Children)
                {
                    var fe = c as SW.FrameworkElement;
                    if (fe != null && HostTag.Equals(fe.Tag) && fe is SWC.Panel)
                        return (SWC.Panel)fe;
                }

                var host = NewHost(SW.VerticalAlignment.Bottom);
                if (tabsParent is SWC.Grid)
                {
                    SWC.Grid.SetRow(host, SWC.Grid.GetRow(tabs));
                    SWC.Grid.SetColumn(host, SWC.Grid.GetColumn(tabs));
                    SWC.Grid.SetRowSpan(host, SWC.Grid.GetRowSpan(tabs));
                    SWC.Grid.SetColumnSpan(host, SWC.Grid.GetColumnSpan(tabs));
                }
                SWC.Panel.SetZIndex(host, 1000);
                tabsParent.Children.Add(host);
                return host;
            }

            // fallback: top toolbar of the chart window
            if (window.MainMenu == null)
                return null;
            foreach (object c in window.MainMenu)
            {
                var fe = c as SW.FrameworkElement;
                if (fe != null && HostTag.Equals(fe.Tag) && fe is SWC.Panel)
                    return (SWC.Panel)fe;
            }
            var menuHost = NewHost(SW.VerticalAlignment.Center);
            window.MainMenu.Add(menuHost);
            return menuHost;
        }

        private static SWC.StackPanel NewHost(SW.VerticalAlignment va)
        {
            return new SWC.StackPanel
            {
                Tag = HostTag,
                Orientation = SWC.Orientation.Horizontal,
                HorizontalAlignment = SW.HorizontalAlignment.Right,
                VerticalAlignment = va,
                Margin = new SW.Thickness(0, 0, 4, 2)
            };
        }

        // the first visible group has no line in front of it
        private static void RefreshSeparators(SWC.Panel host)
        {
            if (host == null)
                return;
            bool first = true;
            foreach (object c in host.Children)
            {
                var g = c as SWC.Panel;
                if (g == null || g.Visibility != SW.Visibility.Visible || g.Children.Count == 0)
                    continue;
                var sep = g.Children[0] as SW.FrameworkElement;
                if (sep != null && GroupSepTag.Equals(sep.Tag))
                    sep.Visibility = first ? SW.Visibility.Collapsed : SW.Visibility.Visible;
                first = false;
            }
        }

        // divider between two indicators: double width, darker and a bit taller than the switch divider
        private static SW.Shapes.Rectangle MakeGroupLine()
        {
            return new SW.Shapes.Rectangle
            {
                Tag = GroupSepTag,
                Width = 2,
                Height = 16,
                Fill = MakeBrush("#FF707070"),
                Margin = new SW.Thickness(14, 0, 4, 0),
                VerticalAlignment = SW.VerticalAlignment.Center
            };
        }

        // divider between two switches of the same indicator
        private static SW.Shapes.Rectangle MakeLine(string tag, double marginLeft)
        {
            return new SW.Shapes.Rectangle
            {
                Tag = tag,
                Width = 1,
                Height = 12,
                Fill = MakeBrush("#FFB0B0B0"),
                Margin = new SW.Thickness(marginLeft, 0, 0, 0),
                VerticalAlignment = SW.VerticalAlignment.Center
            };
        }

        private static Brush MakeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }
    }
}
