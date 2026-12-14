using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
            if (DataContext is MainWindowViewModel vm)
            {
                vm.Dispose();      // 先停止并释放网络资源
                vm.SaveSetting();  // 再保存配置（此时 CanEdit 已恢复）
            }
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

        #region 从站列表拖拽：本网络内排序 / 拖到其它网络视为移动

        const string StationDragFormat = "通用模拟器.StationDragData";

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

        Point? dragStartPoint;
        StationInformationModel? dragCandidate;
        // 按下瞬间快照的多选集合：必须早于 WPF 默认 MouseDown 处理，
        // 否则 Extended 模式下按下已选中项会清空其它选择，等到 MouseMove 就只剩一项。
        List<StationInformationModel>? dragCandidates;
        bool stationDragPending;

        static StationDragPayload? GetStationDrag(IDataObject data)
            => data.GetData(StationDragFormat) as StationDragPayload;

        // 左键按下时记录候选站点与多选快照；未超过阈值不启动拖拽，因此不影响普通单击与双击
        void LvStation_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            stationDragPending = false;
            dragCandidate = null;
            dragCandidates = null;
            // 复选框等交互控件上不发起拖拽，避免误触
            if (e.OriginalSource is CheckBox or Button) return;
            if (sender is not ListView lv) return;
            var vm = DataContext as MainWindowViewModel;
            var network = vm?.SelectedNetwork;
            if (network is null || !network.CanEdit) return;
            if (ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) is not ListViewItem container) return;
            if (container.DataContext is not StationInformationModel station) return;
            dragCandidate = station;
            // 在 WPF 默认处理之前快照：Extended 模式下无修饰键按下已选中项会收敛为单选，
            // 若等到 MouseMove 再读 SelectedItems，多选就丢了。
            if (lv.SelectedItems.Count > 1 && lv.SelectedItems.Contains(station))
                dragCandidates = lv.SelectedItems.OfType<StationInformationModel>()
                    .Where(s => network.StationList.Contains(s))
                    .OrderBy(s => network.StationList.IndexOf(s))
                    .ToList();
            dragStartPoint = e.GetPosition(null);
            stationDragPending = true;
        }

        void LvStation_MouseMove(object sender, MouseEventArgs e)
        {
            if (!stationDragPending || e.LeftButton != MouseButtonState.Pressed || dragStartPoint is null) return;
            var current = e.GetPosition(null);
            if (Math.Abs(current.X - dragStartPoint.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - dragStartPoint.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            stationDragPending = false;
            if (sender is not ListView lv || dragCandidate is null) return;
            var vm = DataContext as MainWindowViewModel;
            var source = vm?.SelectedNetwork;
            if (source is null || !source.CanEdit) return;

            // 用按下瞬间快照的多选集合整组拖动；未多选则先只选中被拖项。
            // 同时恢复视觉选中：WPF 的默认 MouseDown 可能已把选择收敛为单项。
            List<StationInformationModel> stations;
            if (dragCandidates is { Count: > 1 })
            {
                lv.SelectedItems.Clear();
                foreach (var s in dragCandidates) lv.SelectedItems.Add(s);
                stations = dragCandidates;
            }
            else
            {
                lv.SelectedItems.Clear();
                lv.SelectedItems.Add(dragCandidate);
                stations = new List<StationInformationModel> { dragCandidate };
            }
            // 过滤掉期间已不在源列表中的项
            stations = stations.Where(s => source.StationList.Contains(s)).ToList();
            if (stations.Count == 0) return;

            var payload = new StationDragPayload(source, stations);
            DragDrop.DoDragDrop(lv, new DataObject(StationDragFormat, payload), DragDropEffects.Move);
        }

        static StationInformationModel? GetStationUnderDrag(ListView lv, DragEventArgs e, out bool insertAfter)
        {
            insertAfter = false;
            var container = ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) as ListViewItem;
            if (container?.DataContext is not StationInformationModel station) return null;
            // 落在项的下半部分时插到该项之后
            insertAfter = e.GetPosition(container).Y > container.ActualHeight / 2;
            return station;
        }

        static NetworkConfigModel? GetNetworkUnderDrag(ListView lv, DragEventArgs e)
        {
            var container = ItemsControl.ContainerFromElement(lv, e.OriginalSource as DependencyObject) as ListViewItem;
            return container?.DataContext as NetworkConfigModel;
        }

        void LvStation_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            var payload = GetStationDrag(e.Data);
            var target = (DataContext as MainWindowViewModel)?.SelectedNetwork;
            if (payload is not null && target is not null && target.CanEdit && payload.SourceNetwork.CanEdit)
                e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        void LvStation_Drop(object sender, DragEventArgs e)
        {
            var payload = GetStationDrag(e.Data);
            var vm = DataContext as MainWindowViewModel;
            var target = vm?.SelectedNetwork;
            if (payload is null || vm is null || target is null || !target.CanEdit || !payload.SourceNetwork.CanEdit) return;
            if (sender is not ListView lv) return;

            var station = GetStationUnderDrag(lv, e, out bool insertAfter);
            if (ReferenceEquals(payload.SourceNetwork, target))
            {
                // 本网络内：拖拽排序
                vm.ReorderStationsInNetwork(target, payload.Stations, station, insertAfter);
            }
            else
            {
                // 跨网络放到站点列表：视为移动，插入到落点附近
                int? index = station is null ? null : target.StationList.IndexOf(station) + (insertAfter ? 1 : 0);
                vm.MoveStationsToNetwork(payload.SourceNetwork, target, payload.Stations, index);
            }
            e.Handled = true;
        }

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
