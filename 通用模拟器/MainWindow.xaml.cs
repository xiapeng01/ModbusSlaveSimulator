using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace 通用模拟器
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        void ClearLog_Click(object sender, RoutedEventArgs e) => AppLogger.Clear();

        #region 最大化不遮挡任务栏（限制到显示器工作区）

        private const int WM_GETMINMAXINFO = 0x0024;
        private const int MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero)
                {
                    var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(monitor, ref info))
                    {
                        // 最大化时使用当前显示器的工作区（排除任务栏），支持多显示器
                        mmi.ptMaxPosition.x = Math.Abs(info.rcWork.left - info.rcMonitor.left);
                        mmi.ptMaxPosition.y = Math.Abs(info.rcWork.top - info.rcMonitor.top);
                        mmi.ptMaxSize.x = Math.Abs(info.rcWork.right - info.rcWork.left);
                        mmi.ptMaxSize.y = Math.Abs(info.rcWork.bottom - info.rcWork.top);
                        Marshal.StructureToPtr(mmi, lParam, true);
                        handled = true;
                    }
                }
            }
            return IntPtr.Zero;
        }

        #endregion

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel) return;
            // 记录关闭来源的调用栈：窗口被意外关闭时（如安装程序、系统会话结束）要能定位到发起方
            AppLogger.Info($"主窗口开始关闭：{Environment.StackTrace}", nameof(MainWindow));
            if (DataContext is MainWindowViewModel vm)
            {
                // 保存前先提交所有输入框的绑定值：用户改完直接点关闭时焦点不会离开输入框，
                // 绑定还没写回数据源，保存下来的是旧值（改过的配置会“丢失”）
                CommitPendingInput();
                try { vm.SaveSetting(); }
                catch (Exception ex)
                {
                    e.Cancel = true;
                    MessageBox.Show($"保存配置失败，已取消关闭：{ex.Message}", "错误",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                vm.Dispose();      // 保存成功后再停止并释放网络资源
            }
        }

        /// <summary>遍历可视树，把输入控件当前显示的值强制写回绑定源</summary>
        void CommitPendingInput()
        {
            try { CommitPendingInput(this); }
            catch (Exception ex) { AppLogger.Exception("提交输入框绑定值失败", ex); }
        }

        static void CommitPendingInput(DependencyObject root)
        {
            switch (root)
            {
                case TextBox tb:
                    {
                        var expr = tb.GetBindingExpression(TextBox.TextProperty);
                        if (expr is not null) { try { expr.UpdateSource(); } catch { } }
                        break;
                    }
                case PasswordBox:
                    {
                        // PasswordBox.Password 不是依赖属性，无法用绑定表达式提交，跳过
                        break;
                    }
                case ComboBox cb:
                    {
                        var expr = cb.GetBindingExpression(ComboBox.SelectedValueProperty)
                                ?? cb.GetBindingExpression(ComboBox.SelectedItemProperty)
                                ?? cb.GetBindingExpression(ComboBox.TextProperty);
                        if (expr is not null) { try { expr.UpdateSource(); } catch { } }
                        break;
                    }
                case Slider sl:
                    {
                        var expr = sl.GetBindingExpression(Slider.ValueProperty);
                        if (expr is not null) { try { expr.UpdateSource(); } catch { } }
                        break;
                    }
            }

            if (root is not System.Windows.Media.Visual and not System.Windows.Media.Media3D.Visual3D) return;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                CommitPendingInput(VisualTreeHelper.GetChild(root, i));
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void Maximize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            var chrome = WindowChrome.GetWindowChrome(this);
            if (chrome is null) return;

            if (WindowState == WindowState.Maximized)
            {
                RootBorder.Margin = new Thickness(7);
                chrome.ResizeBorderThickness = new Thickness(0);
            }
            else
            {
                RootBorder.Margin = new Thickness(0);
                chrome.ResizeBorderThickness = new Thickness(6);
            }
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {

        }

        private void McpSettings_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var window = new McpSettingsWindow(vm)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            window.ShowDialog();
        }

        // 串口下拉展开时重新枚举，支持运行期热插拔。
        // 延迟到 Dispatcher 空闲时执行，避免下拉展开事件里 WPF 正在枚举 ItemsSource 时集合被修改
        private void PortName_DropDownOpened(object sender, EventArgs e)
        {
            if (sender is System.Windows.Controls.ComboBox { DataContext: NetworkConfigModel network })
            {
                Dispatcher.BeginInvoke(new Action(network.RefreshPortNames));
            }
        }

        /// <summary>
        /// 右键修正多选：右键点在未选中项上时改为只选中该项；点在已选中项上时保留多选。
        /// 避免“右键复制/删除”作用到与视觉不一致的旧选中项。
        /// </summary>
        private void ListView_PreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not ListView lv) return;
            if (ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) is not ListViewItem item) return;
            if (item.IsSelected) return;
            lv.SelectedItems.Clear();
            item.IsSelected = true;
        }

        private void lvStation_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if(sender is ListView lw)
            {
                var item = lw.SelectedItem as StationInformationModel;
                if(item is not null)
                {
                    var window = new Window1(item);
                    window.Owner = Application.Current.MainWindow;
                    window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                    window.ShowDialog();
                }
            }
        }

        #region 列表拖拽：网络内排序 / 拖到其它容器视为移动（从站、规则均支持多选）

        const string StationDragFormat = "通用模拟器.StationDragData";
        const string RulerDragFormat = "通用模拟器.RulerDragData";

        sealed class StationDragPayload
        {
            public StationDragPayload(NetworkConfigModel sourceNetwork, List<StationInformationModel> stations)
            {
                SourceNetwork = sourceNetwork;
                Stations = stations;
            }
            public NetworkConfigModel SourceNetwork { get; }
            public List<StationInformationModel> Stations { get; }
        }

        sealed class RulerDragPayload
        {
            public RulerDragPayload(StationInformationModel sourceStation, List<RulerModel> rulers)
            {
                SourceStation = sourceStation;
                Rulers = rulers;
            }
            public StationInformationModel SourceStation { get; }
            public List<RulerModel> Rulers { get; }
        }

        /// <summary>一次潜在拖拽的状态：候选项、按下瞬间的多选快照、起点。用泛型在从站/规则列表间复用。</summary>
        struct DragCandidate<T> where T : class
        {
            public Point? Start;
            public T? Item;
            public List<T>? Multi;
            public bool Pending;
        }

        DragCandidate<StationInformationModel> stationDrag;
        DragCandidate<RulerModel> rulerDrag;

        static StationDragPayload? GetStationDrag(IDataObject data)
            => data.GetData(StationDragFormat) as StationDragPayload;

        static RulerDragPayload? GetRulerDrag(IDataObject data)
            => data.GetData(RulerDragFormat) as RulerDragPayload;

        // 必须在 PreviewMouseLeftButtonDown（早于 WPF 默认处理）快照多选：
        // Extended 模式下无修饰键按下已选中项会收敛为单选，等到 MouseMove 再读 SelectedItems 就只剩一项。
        static bool CaptureDrag<T>(ListView lv, MouseButtonEventArgs e, out DragCandidate<T> state) where T : class
        {
            state = default;
            // 复选框等交互控件上不发起拖拽，避免误触
            if (e.OriginalSource is CheckBox or Button) return false;
            if (ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) is not ListViewItem container) return false;
            if (container.DataContext is not T item) return false;
            state.Item = item;
            state.Start = e.GetPosition(null);
            state.Pending = true;
            if (lv.SelectedItems.Count > 1 && lv.SelectedItems.Contains(item))
                state.Multi = lv.SelectedItems.OfType<T>().ToList();
            return true;
        }

        // 超过阈值启动拖拽时调用：恢复多选高亮（WPF 可能已收敛为单选）并返回本组项
        static List<T>? PrepareDrag<T>(ListView lv, DragCandidate<T> state) where T : class
        {
            if (state.Item is null) return null;
            lv.SelectedItems.Clear();
            var items = state.Multi is { Count: > 1 } ? state.Multi : new List<T> { state.Item };
            foreach (var s in items) lv.SelectedItems.Add(s);
            return items;
        }

        static bool PassedThreshold(Point? start, Point current)
            => start is not null &&
               (Math.Abs(current.X - start.Value.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(current.Y - start.Value.Y) >= SystemParameters.MinimumVerticalDragDistance);

        // 当前显示的站点：规则列表的 DataContext 来自 lvStation 的选中项
        static StationInformationModel? CurrentStation(MainWindowViewModel? vm, ListView lv)
            => lv.DataContext as StationInformationModel ?? vm?.SelectedNetwork?.SelectedStation;

        // ---------- 从站列表 ----------

        void LvStation_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            stationDrag = default;
            if (sender is not ListView lv) return;
            if ((DataContext as MainWindowViewModel)?.SelectedNetwork is not { CanEdit: true }) return;
            CaptureDrag(lv, e, out stationDrag);
        }

        void LvStation_MouseMove(object sender, MouseEventArgs e)
        {
            if (!stationDrag.Pending || e.LeftButton != MouseButtonState.Pressed) return;
            if (!PassedThreshold(stationDrag.Start, e.GetPosition(null))) return;

            stationDrag.Pending = false;
            if (sender is not ListView lv) return;
            var source = (DataContext as MainWindowViewModel)?.SelectedNetwork;
            if (source is null || !source.CanEdit) return;

            var items = PrepareDrag(lv, stationDrag);
            if (items is null) return;
            var stations = items.Where(s => source.StationList.Contains(s))
                .OrderBy(s => source.StationList.IndexOf(s)).ToList();
            if (stations.Count == 0) return;

            var payload = new StationDragPayload(source, stations);
            DragDrop.DoDragDrop(lv, new DataObject(StationDragFormat, payload), DragDropEffects.Move);
        }

        // ---------- 规则列表 ----------

        void LvRuler_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            rulerDrag = default;
            if (sender is not ListView lv) return;
            var station = CurrentStation(DataContext as MainWindowViewModel, lv);
            if (station is null || !station.CanEdit) return;
            CaptureDrag(lv, e, out rulerDrag);
        }

        void LvRuler_MouseMove(object sender, MouseEventArgs e)
        {
            if (!rulerDrag.Pending || e.LeftButton != MouseButtonState.Pressed) return;
            if (!PassedThreshold(rulerDrag.Start, e.GetPosition(null))) return;

            rulerDrag.Pending = false;
            if (sender is not ListView lv) return;
            var station = CurrentStation(DataContext as MainWindowViewModel, lv);
            if (station is null || !station.CanEdit) return;

            var items = PrepareDrag(lv, rulerDrag);
            if (items is null) return;
            var rulers = items.Where(r => station.RulerList.Contains(r))
                .OrderBy(r => station.RulerList.IndexOf(r)).ToList();
            if (rulers.Count == 0) return;

            var payload = new RulerDragPayload(station, rulers);
            DragDrop.DoDragDrop(lv, new DataObject(RulerDragFormat, payload), DragDropEffects.Move);
        }

        // ---------- 落点解析 ----------

        static T? GetItemUnderDrag<T>(ListView lv, DragEventArgs e, out bool insertAfter) where T : class
        {
            insertAfter = false;
            var container = ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) as ListViewItem;
            if (container?.DataContext is not T item) return null;
            // 落在项的下半部分时插到该项之后
            insertAfter = e.GetPosition(container).Y > container.ActualHeight / 2;
            return item;
        }

        static NetworkConfigModel? GetNetworkUnderDrag(ListView lv, DragEventArgs e)
        {
            var container = ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) as ListViewItem;
            return container?.DataContext as NetworkConfigModel;
        }

        // ---------- 从站列表作为放置目标：既收从站（跨网络移动），也收规则（移动到该从站） ----------

        void LvStation_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            if (sender is ListView lv)
            {
                var stationPayload = GetStationDrag(e.Data);
                var rulerPayload = GetRulerDrag(e.Data);
                if (stationPayload is not null)
                {
                    var network = (DataContext as MainWindowViewModel)?.SelectedNetwork;
                    if (network is not null && network.CanEdit && stationPayload.SourceNetwork.CanEdit)
                        e.Effects = DragDropEffects.Move;
                }
                else if (rulerPayload is not null)
                {
                    var target = GetItemUnderDrag<StationInformationModel>(lv, e, out _);
                    if (target is not null && target.CanEdit && rulerPayload.SourceStation.CanEdit &&
                        !ReferenceEquals(target, rulerPayload.SourceStation))
                        e.Effects = DragDropEffects.Move;
                }
            }
            e.Handled = true;
        }

        void LvStation_Drop(object sender, DragEventArgs e)
        {
            if (sender is not ListView lv) return;
            var vm = DataContext as MainWindowViewModel;
            var stationPayload = GetStationDrag(e.Data);
            var rulerPayload = GetRulerDrag(e.Data);

            if (stationPayload is not null)
            {
                var network = vm?.SelectedNetwork;
                if (network is null || !network.CanEdit || !stationPayload.SourceNetwork.CanEdit) return;
                var station = GetItemUnderDrag<StationInformationModel>(lv, e, out bool insertAfter);
                if (ReferenceEquals(stationPayload.SourceNetwork, network))
                {
                    // 本网络内：拖拽排序
                    vm!.ReorderStationsInNetwork(network, stationPayload.Stations, station, insertAfter);
                }
                else
                {
                    // 跨网络：视为移动，插入到落点附近
                    int? index = station is null ? null : network.StationList.IndexOf(station) + (insertAfter ? 1 : 0);
                    vm!.MoveStationsToNetwork(stationPayload.SourceNetwork, network, stationPayload.Stations, index);
                }
                e.Handled = true;
                return;
            }

            if (rulerPayload is not null)
            {
                var target = GetItemUnderDrag<StationInformationModel>(lv, e, out _);
                if (target is null || !target.CanEdit || !rulerPayload.SourceStation.CanEdit) return;
                // 放到从站上：追加到目标从站规则列表末尾（规则没有“从站内位置”的落点信息）
                vm?.MoveRulersToStation(rulerPayload.SourceStation, target, rulerPayload.Rulers);
                e.Handled = true;
            }
        }

        // ---------- 规则列表作为放置目标 ----------

        void LvRuler_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            var payload = GetRulerDrag(e.Data);
            var vm = DataContext as MainWindowViewModel;
            var station = vm?.SelectedNetwork?.SelectedStation;
            if (payload is not null && station is not null && station.CanEdit && payload.SourceStation.CanEdit)
                e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        void LvRuler_Drop(object sender, DragEventArgs e)
        {
            var payload = GetRulerDrag(e.Data);
            var vm = DataContext as MainWindowViewModel;
            var target = vm?.SelectedNetwork?.SelectedStation;
            if (payload is null || vm is null || target is null || !target.CanEdit || !payload.SourceStation.CanEdit) return;
            if (sender is not ListView lv) return;

            var ruler = GetItemUnderDrag<RulerModel>(lv, e, out bool insertAfter);
            if (ReferenceEquals(payload.SourceStation, target))
            {
                // 本从站内：拖拽排序
                target.ReorderRulers(payload.Rulers, ruler, insertAfter);
            }
            else
            {
                // 跨从站：视为移动，插入到落点附近
                int? index = ruler is null ? null : target.RulerList.IndexOf(ruler) + (insertAfter ? 1 : 0);
                vm.MoveRulersToStation(payload.SourceStation, target, payload.Rulers, index);
            }
            e.Handled = true;
        }

        // ---------- 网络列表作为放置目标：只接收从站（跨网络移动） ----------

        void LvNetwork_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            var payload = GetStationDrag(e.Data);
            if (payload is not null && sender is ListView lv)
            {
                var target = GetNetworkUnderDrag(lv, e);
                if (target is not null && target.CanEdit && payload.SourceNetwork.CanEdit &&
                    !ReferenceEquals(target, payload.SourceNetwork))
                    e.Effects = DragDropEffects.Move;
            }
            e.Handled = true;
        }

        void LvNetwork_Drop(object sender, DragEventArgs e)
        {
            var payload = GetStationDrag(e.Data);
            if (payload is null || sender is not ListView lv) return;
            var target = GetNetworkUnderDrag(lv, e);
            if (target is null || !target.CanEdit || !payload.SourceNetwork.CanEdit) return;
            (DataContext as MainWindowViewModel)?.MoveStationsToNetwork(payload.SourceNetwork, target, payload.Stations);
            e.Handled = true;
        }

        #endregion
    }
}
