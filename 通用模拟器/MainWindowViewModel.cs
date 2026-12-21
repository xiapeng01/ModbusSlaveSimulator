using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using NModbus.Extensions;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Threading;

namespace 通用模拟器
{
    public partial class MainWindowViewModel:ObservableObject,IDisposable
    {
        [ObservableProperty] BindingList<NetworkConfigModel> networkList = new();
        [ObservableProperty] BindingList<NetworkTargetOption> networkTargets = new();
        [ObservableProperty] BindingList<StationTargetOption> stationTargets = new();
        [ObservableProperty] NetworkConfigModel? selectedNetwork;
        /// <summary>参数名称：仅在停止状态可由用户设定，导出时作为默认文件名</summary>
        [ObservableProperty] string configName = DefaultConfigName;
        /// <summary>状态栏显示的当前时间，由 DispatcherTimer 每秒刷新</summary>
        [ObservableProperty] string currentTimeText = DateTime.Now.ToString(TimeFormat);

        // ===== MCP Server =====
        [JsonIgnore] public McpService? McpService { get; private set; }
        [ObservableProperty][JsonIgnore] bool isMcpRunning;
        /// <summary>状态栏 MCP 按钮的提示文本（含端点/错误）。</summary>
        [ObservableProperty][JsonIgnore] string mcpStatusText = "MCP 服务：已关闭";

        // ===== 自动更新 =====
        /// <summary>状态栏更新按钮上的文字</summary>
        [ObservableProperty][JsonIgnore] string updateStatusText = "检查更新";
        /// <summary>版本检查状态（决定状态栏指示灯颜色）</summary>
        [ObservableProperty][JsonIgnore] UpdateCheckState updateState = UpdateCheckState.Unknown;
        /// <summary>是否存在可升级的新版本</summary>
        [ObservableProperty][JsonIgnore] bool hasUpdate;
        /// <summary>已是最新版本（状态栏指示灯用）</summary>
        [ObservableProperty][JsonIgnore] bool isUpdateLatest;
        /// <summary>未联网（状态栏指示灯用）</summary>
        [ObservableProperty][JsonIgnore] bool isUpdateOffline;
        /// <summary>最新版本号（文本）</summary>
        [ObservableProperty][JsonIgnore] string? latestVersion;
        /// <summary>正在检查更新（避免重复发起请求）</summary>
        [ObservableProperty][JsonIgnore] bool isUpdateBusy;
        /// <summary>启动时自动检查新版本</summary>
        [ObservableProperty][JsonIgnore] bool updateAutoCheck = true;
        /// <summary>发现新版本时自动弹窗提示</summary>
        [ObservableProperty][JsonIgnore] bool updateAutoPrompt = true;

        public bool IsRunning => cts is not null;
        public bool IsStopped => cts is null;

        /// <summary>最近一次停止过程中的错误（为空表示停止过程没有异常）；供 MCP stop_all 如实反馈</summary>
        internal string? LastStopError { get; private set; }

        /// <summary>
        /// MCP stop_all 使用：触发停止命令并返回可等待的完成 Task（准确反映停止结束时刻）。
        /// </summary>
        internal Task? RequestStopForMcp()
        {
            if (disposed) return null;
            if (cts is null) return null;
            if (StopCommand is CommunityToolkit.Mvvm.Input.AsyncRelayCommand asyncCmd)
            {
                asyncCmd.Execute(null);
                return asyncCmd.ExecutionTask;
            }
            StopCommand.Execute(null);
            return null;
        }

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if(e.PropertyName is nameof(IsRunning))
            {
                OnPropertyChanged(nameof(IsStopped));
            }
        }

        /// <summary>状态栏 MCP 开关：按当前设置启动/停止服务。</summary>
        [RelayCommand]
        void ToggleMcp()
        {
            var service = McpService;
            if (service is null) return;
            if (service.IsRunning)
            {
                service.Stop();
                // 关闭后落盘：否则下次启动会按旧的 Enabled=true 又自动开启 MCP
                try
                {
                    var settings = McpSettings.Load();
                    settings.Enabled = false;
                    settings.Save();
                }
                catch (Exception ex)
                {
                    AppLogger.Exception("保存 MCP 关闭状态失败", ex, nameof(ToggleMcp));
                }
            }
            else
            {
                var settings = McpSettings.Load();
                try
                {
                    service.Start(settings);
                    settings.Enabled = true;
                    settings.Save();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "MCP 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    AppLogger.Exception("MCP Server 启动失败", ex, nameof(ToggleMcp));
                }
            }
            UpdateMcpStatus();
        }

        [RelayCommand(CanExecute = nameof(IsStopped))]
        void AddNetwork()
        {
            NetworkConfigModel model = new NetworkConfigModel();
            // 同名时自动追加 (数字)，避免多个「未命名」难以区分、也避免启动时的资源冲突提示里全是同一个名字
            model.Name = ModelCloner.NextName(model.Name, NetworkList.Select(n => n.Name));
            NetworkList.Add(model);
            SelectedNetwork = model;  // 新增后自动选中，右侧直接可编辑
        }

        const string ConfigFilter = "参数文件 (*.lsts)|*.lsts|所有文件 (*.*)|*.*";
        const string DefaultConfigName = "通用模拟器";

        /// <summary>导入参数：读取文件并反序列化，替换整个参数名称与 NetworkList（仅停止状态可用）</summary>
        [RelayCommand(CanExecute = nameof(IsStopped))]
        void Import()
        {
            var dlg = new OpenFileDialog
            {
                Title = "导入参数",
                Filter = ConfigFilter,
                DefaultExt = ".lsts",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var js = File.ReadAllText(dlg.FileName);
                var file = ParameterFile.Parse(js);
                var list = file.NetworkList;
                if (list is null) throw new Exception("文件内容不是有效的参数配置");

                // 先对新配置补齐 ID 并完成校验：任何异常都发生在替换前，不影响当前正在使用的配置
                EnsureIds(list);

                // 配置里已有的重名只提示、不自动改名：自动改名会破坏规则按 GUID 的引用关系与用户预期，
                // 由用户手动修改更安全。检测在任何异常发生之后、替换之前，保持现状。
                var duplicates = ModelCloner.FindDuplicateNames(list);
                if (duplicates.Length > 0)
                    MessageBox.Show($"配置中存在同名项目，已按原样导入，请手动修改：{Environment.NewLine}{duplicates}",
                        "配置提示", MessageBoxButton.OK, MessageBoxImage.Warning);

                // 校验通过后再整体替换；旧对象最后释放，避免中途失败留下半套配置
                var oldItems = NetworkList.ToArray();
                NetworkList.Clear();
                foreach (var item in list) NetworkList.Add(item);
                RefreshStationTargets();
                if (!string.IsNullOrWhiteSpace(file.Name)) ConfigName = file.Name;
                SelectedNetwork = NetworkList.FirstOrDefault();
                foreach (var item in oldItems) item.Dispose();

                MessageBox.Show($"导入成功，共 {NetworkList.Count} 个网络。", "导入参数",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppLogger.Exception("导入参数失败", ex);
                MessageBox.Show($"导入失败：{ex.Message}", "导入参数", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>导出参数：以参数名称作为默认文件名，并把名称随配置一起写入文件</summary>
        [RelayCommand]
        void Export()
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出参数",
                Filter = ConfigFilter,
                DefaultExt = ".lsts",
                FileName = SafeFileName(ConfigName) + ".lsts",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var file = new ParameterFile { Name = ConfigName, NetworkList = NetworkList };
                AtomicFile.WriteAllText(dlg.FileName, file.ToJson(Formatting.Indented));
                MessageBox.Show("导出成功。", "导出参数", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"导出失败：{ex.Message}", "导出参数", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>过滤文件名中的非法字符，保证参数名称可直接作为默认文件名</summary>
        static string SafeFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return DefaultConfigName;
            var chars = Path.GetInvalidFileNameChars();
            var cleaned = new string(name.Select(c => chars.Contains(c) ? '_' : c).ToArray()).Trim();
            return cleaned.Length == 0 ? DefaultConfigName : cleaned;
        }

        /// <summary>删除网络（支持多选）：仅停止状态可用，避免运行中释放正在使用的端口/串口</summary>
        [RelayCommand(CanExecute = nameof(IsStopped))]
        void RemoveNetwork(object? parameter)
        {
            var models = ListSelection.Of<NetworkConfigModel>(parameter);
            if (models.Count == 0) return;
            var text = models.Count == 1 ? "确定要删除吗？" : $"确定要删除选中的 {models.Count} 个网络吗？";
            if (MessageBox.Show(text, "提示", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            foreach (var model in models)
            {
                if (NetworkList.Contains(model)) NetworkList.Remove(model);
                model.Dispose();
            }
            // 选中项可能已被删除，回退到第一个可用网络
            if (SelectedNetwork is null || !NetworkList.Contains(SelectedNetwork))
                SelectedNetwork = NetworkList.FirstOrDefault();
        }

        /// <summary>复制并粘贴网络（支持多选）：深拷贝选中网络（含站点与规则）并依次插入其后，仅停止状态可用</summary>
        [RelayCommand(CanExecute = nameof(IsStopped))]
        void DuplicateNetwork(object? parameter)
        {
            var models = ListSelection.Of<NetworkConfigModel>(parameter)
                .OrderBy(m => NetworkList.IndexOf(m)).ToList();
            if (models.Count == 0) return;

            int index = NetworkList.IndexOf(models[^1]);
            if (index < 0) index = NetworkList.Count - 1;
            NetworkConfigModel? last = null;
            foreach (var model in models)
            {
                var copy = ModelCloner.Clone(model);
                // 副本逐个插入，NextName 能看到已插入的副本，序号自然递增
                copy.Name = ModelCloner.NextName(copy.Name, NetworkList.Select(n => n.Name));
                index = Math.Clamp(index + 1, 0, NetworkList.Count);
                NetworkList.Insert(index, copy);
                last = copy;
            }
            if (last is not null) SelectedNetwork = last;
        }

        /// <summary>复制网络到内存剪贴板（支持多选）：不修改原对象与列表，仅停止状态可用</summary>
        [RelayCommand(CanExecute = nameof(IsStopped))]
        void CopyNetwork(object? parameter)
        {
            var models = ListSelection.Of<NetworkConfigModel>(parameter);
            if (models.Count == 0) return;
            ModelClipboard.CopyMany(models);
        }

        bool CanPasteNetwork => IsStopped && ModelClipboard.CanPaste<NetworkConfigModel>();

        /// <summary>粘贴网络（支持一次粘贴多个）：从剪贴板快照克隆，按锚点顺序插入；类型不匹配时菜单项已禁用</summary>
        [RelayCommand(CanExecute = nameof(CanPasteNetwork))]
        void PasteNetwork(object? parameter)
        {
            var copies = ModelClipboard.CreatePasteCopies<NetworkConfigModel>();
            if (copies.Count == 0) return;
            var target = ListSelection.Anchor<NetworkConfigModel>(parameter);

            int index = target is not null ? NetworkList.IndexOf(target) : -1;
            if (index < 0) index = NetworkList.Count - 1;
            foreach (var copy in copies)
            {
                copy.Name = ModelCloner.NextName(copy.Name, NetworkList.Select(n => n.Name));
                index = Math.Clamp(index + 1, 0, NetworkList.Count);
                NetworkList.Insert(index, copy);
            }
            SelectedNetwork = copies[^1];
        }

        [RelayCommand(CanExecute = nameof(IsStopped))]
        void MoveNetworkUp() => MoveNetwork(-1);

        [RelayCommand(CanExecute = nameof(IsStopped))]
        void MoveNetworkDown() => MoveNetwork(1);

        void MoveNetwork(int offset)
        {
            var item = SelectedNetwork;
            if (item is null) return;
            int index = NetworkList.IndexOf(item);
            if (index < 0) return;
            int target = index + offset;
            if (target < 0 || target >= NetworkList.Count) return;
            NetworkList.RemoveAt(index);
            // RemoveAt 会同步触发 ListChanged；重入可能改变集合长度，插入前重新钳制并在失败时回滚
            target = Math.Clamp(target, 0, NetworkList.Count);
            try { NetworkList.Insert(target, item); }
            catch { if (!NetworkList.Contains(item)) NetworkList.Add(item); }
            SelectedNetwork = item;  // RemoveAt 会使 ListView 清空选中，这里恢复
        }

        CancellationTokenSource? cts;
        readonly List<Task> tasks = new();

        const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
        readonly DispatcherTimer clockTimer;
        /// <summary>Tick 显示刷新：后台高频计数不通知，改由低频 UI 定时器批量刷新，避免跨线程通知风暴</summary>
        readonly DispatcherTimer tickRefreshTimer;
        /// <summary>配置自动保存定时器：崩溃/断电会丢失只在关闭时落盘的配置</summary>
        readonly DispatcherTimer autoSaveTimer;
        /// <summary>启动后延迟检查新版本：避免拖慢启动，也避免打断用户正在做的操作</summary>
        readonly DispatcherTimer updateCheckTimer;
        static readonly TimeSpan TickRefreshInterval = TimeSpan.FromMilliseconds(200);
        /// <summary>配置自动保存间隔：30 秒一次，兼顾及时性与写盘开销</summary>
        static readonly TimeSpan AutoSaveInterval = TimeSpan.FromSeconds(30);
        /// <summary>启动后多久开始检查新版本</summary>
        static readonly TimeSpan UpdateCheckDelay = TimeSpan.FromSeconds(8);

        // 静态事件处理器需保存引用以便 Dispose 退订，避免已释放 VM 被静态根引用
        readonly EventHandler stationsChangedHandler;
        readonly System.ComponentModel.ListChangedEventHandler networkListChangedHandler;
        readonly EventHandler clipboardChangedHandler;
        volatile bool disposed; // Dispose 与异步 Stop 竞态时，只允许一方做 CTS/tasks 收尾

        public void Dispose()
        {
            disposed = true;
            clockTimer.Stop();
            tickRefreshTimer.Stop();
            autoSaveTimer.Stop();
            stationTargetsTimer?.Stop();
            updateCheckTimer.Stop();
            // 取消尚未完成的版本检查请求
            try { updateCts?.Cancel(); } catch { }
            McpService?.Dispose();

            // 退订静态事件/委托：否则 VM 及其配置被静态根引用，释放后仍收到通知
            NetworkConfigModel.StationsChanged -= stationsChangedHandler;
            ModelClipboard.Changed -= clipboardChangedHandler;
            NetworkList.ListChanged -= networkListChangedHandler;
            if (McpService is not null) McpService.StateChanged -= McpService_StateChanged;
            RuleRuntime.ResolveSlave = null;

            var source = cts;
            cts = null;
            if (source is null) return;
            source.Cancel();
            var oldTasks = tasks.ToArray();
            tasks.Clear();
            // 有界等待网络任务退出：确保监听/串口在进程退出前被释放。
            // 完全不等会让进程先退出，端口可能被系统保留一段时间，下一次启动报“端口被占用”
            try { Task.WaitAll(oldTasks, TimeSpan.FromSeconds(2)); } catch { }
            // 任务都已退出才释放 CTS：仍有任务在跑时提前释放，
            // 会让 DoWork 里 Task.Delay 注册取消回调抛 ObjectDisposedException
            if (oldTasks.All(t => t.IsCompleted))
            {
                try { source.Dispose(); } catch { }
            }
            else
            {
                // 超时未退出：CTS 延后到任务真正结束再释放，否则这里释放会让后台任务抛
                // ObjectDisposedException，而永远不释放又会泄漏等待句柄
                _ = Task.WhenAll(oldTasks).ContinueWith(_ =>
                {
                    try { source.Dispose(); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        public MainWindowViewModel()
        {
            stationsChangedHandler = (_, __) =>
            {
                if (suppressStationTargetRefresh) return;
                // 后台线程（DoWork 停止时恢复 CanEdit）也会触发这条通知链，
                // 而刷新会改动 UI 绑定的集合，必须切回 UI 线程执行
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.CheckAccess())
                {
                    try
                    {
                        dispatcher.BeginInvoke(ScheduleStationTargetsRefresh);
                    }
                    catch { }
                    return;
                }
                ScheduleStationTargetsRefresh();
            };
            networkListChangedHandler = (_, __) =>
            {
                OnPropertyChanged(nameof(NetworkList));
                if (!suppressStationTargetRefresh) RefreshStationTargets();
            };
            clipboardChangedHandler = (_, __) =>
            {
                PasteNetworkCommand.NotifyCanExecuteChanged();
                foreach (var n in NetworkList.ToArray())
                {
                    n.NotifyPasteCommandsChanged();
                    foreach (var s in n.StationList.ToArray())
                    {
                        if (s is null) continue;
                        s.NotifyPasteCommandsChanged();
                        s.NotifyEditCommandsChanged();
                    }
                }
            };

            LoadSetting();//加载配置
            EnsureIds();
            RefreshStationTargets();
            // 规则按稳定 ID 解析目标从站（运行期对象不入配置）
            RuleRuntime.ResolveSlave = (networkId, stationId) => FindStationByGuid(networkId, stationId)?.Slave;
            // BindingList 增删项不会触发 Count 相关绑定刷新，这里手动通知
            NetworkList.ListChanged += networkListChangedHandler;
            NetworkConfigModel.StationsChanged += stationsChangedHandler;
            // 剪贴板内容变化后刷新各级粘贴命令的可用状态
            ModelClipboard.Changed += clipboardChangedHandler;

            // 状态栏时钟：每秒刷新（DispatcherTimer 在 UI 线程触发，可直接改绑定源）
            clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            clockTimer.Tick += (_, __) => CurrentTimeText = DateTime.Now.ToString(TimeFormat);
            clockTimer.Start();

            // Tick 显示低频批量刷新：仅在运行时启用，停止时数据不变无需刷新
            tickRefreshTimer = new DispatcherTimer { Interval = TickRefreshInterval };
            tickRefreshTimer.Tick += (_, __) => RefreshTickDisplay();

            // 下拉选项刷新防抖：连续输入站点名/站号时合并成一次刷新
            stationTargetsTimer = new DispatcherTimer { Interval = StationTargetsDebounce };
            stationTargetsTimer.Tick += (_, __) =>
            {
                stationTargetsTimer?.Stop();
                if (!suppressStationTargetRefresh) RefreshStationTargets();
            };

            // 配置自动保存：定时比对内容指纹，改动过才落盘
            autoSaveTimer = new DispatcherTimer { Interval = AutoSaveInterval };
            autoSaveTimer.Tick += (_, __) => AutoSaveTick();
            autoSaveTimer.Start();

            // 自动更新设置（独立文件，不随配置导出）
            updateSettings = UpdateSettings.Load();
            updateAutoCheck = updateSettings.AutoCheck;
            updateAutoPrompt = updateSettings.AutoPrompt;

            // 启动后延迟检查新版本：联网状态与新版本提示都体现在状态栏，不打断用户
            updateCheckTimer = new DispatcherTimer { Interval = UpdateCheckDelay };
            updateCheckTimer.Tick += (_, __) =>
            {
                updateCheckTimer.Stop();
                AppLogger.Info($"启动后自动检查新版本（延迟 {UpdateCheckDelay.TotalSeconds:0} 秒）", nameof(MainWindowViewModel));
                _ = CheckUpdateOnStartupAsync();
            };
            updateCheckTimer.Start();

            // MCP Server：按持久化设置自启动（失败只记日志，不影响主程序）
            McpService = new McpService(this);
            // MCP 异常退出发生在后台线程：不订阅状态变化，状态栏会一直显示“运行中”
            McpService.StateChanged += McpService_StateChanged;
            var mcpSettings = McpSettings.Load();
            if (mcpSettings.Enabled)
            {
                try
                {
                    McpService.Start(mcpSettings);
                    IsMcpRunning = true;
                    UpdateMcpStatus();
                }
                catch (Exception ex)
                {
                    AppLogger.Exception("MCP Server 自启动失败", ex, nameof(MainWindowViewModel));
                    UpdateMcpStatus();
                }
            }
        }

        void UpdateMcpStatus()
        {
            var service = McpService;
            if (service is null) return;
            IsMcpRunning = service.IsRunning;
            McpStatusText = service.IsRunning
                ? $"MCP 服务：运行中\n{service.Settings.Transport}  {service.Endpoint}\n访问级别：{service.Settings.AccessLevel}"
                : string.IsNullOrWhiteSpace(service.LastError)
                    ? "MCP 服务：已关闭（点击开启）"
                    : $"MCP 服务：已停止\n{service.LastError}";
        }

        /// <summary>MCP 服务状态变化（含后台线程的异常退出）：切回 UI 线程刷新状态栏</summary>
        void McpService_StateChanged(object? sender, EventArgs e)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                try { dispatcher.BeginInvoke(UpdateMcpStatus); } catch { }
                return;
            }
            UpdateMcpStatus();
        }

        /// <summary>供设置窗口在保存后刷新状态栏显示。</summary>
        public void RefreshMcpStatus() => UpdateMcpStatus();

        /// <summary>按公开 GUID 查找站点对象；不依赖运行期才创建的 Slave，故可用于启动前校验</summary>
        StationInformationModel? FindStationByGuid(Guid networkId, Guid stationId)
        {
            // 本方法由后台 DoWork 经 ResolveSlave 调用，UI 可能同时增删网络/站点；
            // 用快照遍历，避免索引与 Count 之间集合缩短导致越界
            foreach (var network in NetworkList.ToArray())
            {
                if (network.Id != networkId) continue;
                foreach (var station in network.StationList.ToArray())
                    if (station.Id == stationId) return station;
                return null;
            }
            return null;
        }

        /// <summary>
        /// 在 UI 线程刷新 Tick 显示：按三层列表的实际可见范围通知——
        /// 左侧网络列表的全部网络、选中网络的全部站点、选中站点的全部规则；
        /// 未展开显示的其它网络站点/其它站点规则跳过，避免全量遍历造成通知风暴。
        /// </summary>
        void RefreshTickDisplay()
        {
            // 左侧网络列表：所有网络项都可见
            foreach (var n in NetworkList.ToArray()) n.NotifyTickChanged();

            // 站点列表：只显示选中网络的站点
            var network = SelectedNetwork;
            if (network is null) return;
            foreach (var s in network.StationList.ToArray()) s.NotifyTickChanged();

            // 规则列表：只显示选中站点的规则
            var station = network.SelectedStation;
            if (station is null) return;
            foreach (var r in station.RulerList.ToArray()) r.NotifyTickChanged();
        }

        [RelayCommand]
        void Start()
        {
            if (disposed) return;
            if (cts is not null) return;
            // 启动前校验配置：UI 路径弹窗提示，MCP 走 TryStartForMcp 返回错误信息
            var error = ValidateConfiguration();
            if (error is not null)
            {
                MessageBox.Show(error, "配置有误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            StartCore();
        }

        /// <summary>MCP start_all 使用：不弹模态框，校验失败返回错误文本，成功返回 null。</summary>
        internal string? TryStartForMcp()
        {
            if (disposed) return "应用已退出，无法启动";
            if (cts is not null) return "当前已在运行";
            var error = ValidateConfiguration();
            if (error is not null) return error;
            StartCore();
            return null;
        }

        /// <summary>
        /// MCP start_all 使用：启动后等待各网络完成首轮初始化。
        /// 端口被占用等真实失败发生在后台 DoWork 里，前置校验发现不了，
        /// 不等待就会把“启动失败”当成“启动成功”返回给调用方。
        /// </summary>
        internal async Task<string?> TryStartForMcpAsync(int timeoutMs = 5000)
        {
            var error = TryStartForMcp();
            if (error is not null) return error;

            var probes = NetworkList
                .Where(n => n is not null && n.IsEnable)
                .Select(n => n.StartProbe?.Task)
                .Where(t => t is not null)
                .Select(t => t!)
                .ToList();
            if (probes.Count == 0) return null;

            var all = Task.WhenAll(probes);
            var finished = await Task.WhenAny(all, Task.Delay(timeoutMs)).ConfigureAwait(true);
            if (!ReferenceEquals(finished, all))
                return $"网络启动超时（{timeoutMs / 1000} 秒内未完成初始化），请查看日志";
            // 结果为 null 表示该网络启动成功；非 null 为失败原因
            var errors = all.Result.Where(e => e is not null).Select(e => e!).ToList();
            return errors.Count > 0 ? string.Join("；", errors) : null;
        }

        void StartCore()
        {
            if (disposed) return;
            if (cts is not null) return;
            AppLogger.Info($"启动所有网络（共 {NetworkList.Count} 个）", nameof(Start));

            cts = new();
            var token = cts.Token;
            tasks.Clear();
            foreach (var item in NetworkList)
            {
                // 重置上一轮停止时留下的释放标记，否则重启后网络会被误判为已释放而无法创建
                item.PrepareForStart();
                // 首轮启动探测：让调用方（MCP start_all）能等到真实启动结果
                item.StartProbe = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                // 启动即锁定配置（DoWork 里也会再置一次，这里是为了让 UI 立刻变灰）
                item.CanEdit = false;
                foreach (var station in item.StationList.ToArray()) station.CanEdit = false;

                tasks.Add(Task.Run(() => item?.DoWork(token)));
            }
            tickRefreshTimer.Start();
            OnPropertyChanged(nameof(IsRunning));
            NotifyStoppedCommands();
        }

        /// <summary>运行状态变化后刷新“仅停止状态可用”的命令</summary>
        void NotifyStoppedCommands()
        {
            AddNetworkCommand.NotifyCanExecuteChanged();
            RemoveNetworkCommand.NotifyCanExecuteChanged();
            ImportCommand.NotifyCanExecuteChanged();
            DuplicateNetworkCommand.NotifyCanExecuteChanged();
            CopyNetworkCommand.NotifyCanExecuteChanged();
            MoveNetworkUpCommand.NotifyCanExecuteChanged();
            MoveNetworkDownCommand.NotifyCanExecuteChanged();
            PasteNetworkCommand.NotifyCanExecuteChanged();
            // 站点/规则的复制/删除/重复/粘贴都依赖各自模型的 CanEdit，启停后必须同步刷新，
            // 否则右键菜单在运行中仍显示为可用
            foreach (var n in NetworkList.ToArray())
            {
                n.NotifyPasteCommandsChanged();
                n.NotifyEditCommandsChanged();
                foreach (var s in n.StationList.ToArray())
                    {
                        if (s is null) continue;
                        s.NotifyPasteCommandsChanged();
                        s.NotifyEditCommandsChanged();
                    }
            }
        }

        /// <summary>校验站号与端口/串口冲突，返回首个错误信息（null 表示无问题）</summary>
        string? ValidateConfiguration()
        {
            foreach (var network in NetworkList)
            {
                if (!network.IsEnable) continue;

                if (network.Interval < 10)
                    return $"网络「{network.Name}」刷新间隔 {network.Interval} ms 无效，应不小于 10 ms";
                var badIntervalStation = network.StationList
                    .Where(s => s.Interval < 1)
                    .Select(s => s.Name)
                    .FirstOrDefault();
                if (badIntervalStation is not null)
                    return $"网络「{network.Name}」的站点「{badIntervalStation}」间隔时间无效，应不小于 1 ms";

                // 跨网络引用的 GUID 可能悬空（导入/删除站点后），启动前一次性校验，避免运行期静默失效
                foreach (var station in network.StationList)
                {
                    foreach (var ruler in station.RulerList)
                    {
                        if (!ruler.IsEnable) continue;
                        if (ruler.PumpInputSource == EnumPumpInputSource.OtherStation &&
                            (ruler.InputNetworkId == Guid.Empty || ruler.InputStationId == Guid.Empty ||
                             FindStationByGuid(ruler.InputNetworkId, ruler.InputStationId) is null))
                            return $"规则「{ruler.Name}」未选择有效的输入源网络或从站";
                        if (ruler.PumpOutputTarget == EnumPumpOutputTarget.OtherStation &&
                            (ruler.TargetNetworkId == Guid.Empty || ruler.TargetStationId == Guid.Empty ||
                             FindStationByGuid(ruler.TargetNetworkId, ruler.TargetStationId) is null))
                            return $"规则「{ruler.Name}」未选择有效的输出目标网络或从站";
                    }
                }

                var invalid = network.StationList
                    .Where(s => s.IsEnable && (s.StationNo < 1 || s.StationNo > 247))
                    .Select(s => s.StationNo).Distinct().ToArray();
                if (invalid.Length > 0)
                    return $"网络「{network.Name}」存在无效站号：{string.Join("、", invalid)}（有效范围 1~247）";

                var duplicated = network.StationList
                    .Where(s => s.IsEnable)
                    .GroupBy(s => s.StationNo)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key).ToArray();
                if (duplicated.Length > 0)
                    return $"网络「{network.Name}」存在重复站号：{string.Join("、", duplicated)}";
            }

            var conflict = NetworkList
                .Where(n => n.IsEnable)
                .GroupBy(n => n.ProtocolType == EnumProtocolType.ModbusRtu ? $"串口:{n.PortName}" : $"{n.ProtocolType}:{n.IP}:{n.Port}")
                .FirstOrDefault(g => g.Count() > 1);
            if (conflict is not null)
                return $"多个启用的网络使用了相同的通信资源：{string.Join("、", conflict.Select(n => n.Name))}";

            return null;
        }

        [RelayCommand(AllowConcurrentExecutions = false)]
        async Task Stop()
        {
            if (cts is null) return;
            AppLogger.Info("停止所有网络", nameof(Stop));
            LastStopError = null;
            var source = cts;
            source.Cancel();
            // 等待所有网络退出并释放资源后才置空：期间 IsRunning 仍为 true，
            // 用户无法点击“启动”，避免新旧网络抢同一端口
            try { await Task.WhenAll(tasks.ToArray()); }
            catch (Exception ex)
            {
                // 停止过程中的异常必须让调用方看见：吞掉后无法判断网络是否真的停干净
                LastStopError = ex.Message;
                AppLogger.Exception("停止网络时发生异常", ex, nameof(Stop));
            }
            // 等待期间窗口可能已关闭并由 Dispose 接管清理：此时不要重复 Dispose/Clear
            if (ReferenceEquals(cts, source)) cts = null;
            if (!disposed)
            {
                source.Dispose();
                tasks.Clear();
            }
            tickRefreshTimer.Stop();
            OnPropertyChanged(nameof(IsRunning));
            NotifyStoppedCommands();
        } 

        const string fileName = "通用模拟器Setting.json";
        // 配置放在 我的文档\Modbus从站模拟器 下（与 McpSettings.json 同目录）：
        // 安装到 C:\Program Files 后程序目录不可写，普通权限下会静默丢失配置
        static readonly string AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Modbus从站模拟器");
        static string SettingPath => Path.Combine(AppDataDir, fileName);
        // 旧版本（安装在哪就存哪）的遗留位置，仅用于首次迁移
        static string LegacySettingPath => Path.Combine(AppContext.BaseDirectory, fileName);

        /// <summary>配置加载失败（原文件损坏）：退出保存时不能直接覆盖原文件，否则用户配置被清空</summary>
        bool settingLoadFailed;
        /// <summary>损坏的原配置文件是否已成功备份</summary>
        bool settingBackupOk;

        public void SaveSetting()
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                var file = new ParameterFile { Name = ConfigName, NetworkList = NetworkList };
                var json = file.ToJson();
                var target = SettingPath;
                if (settingLoadFailed && !settingBackupOk)
                {
                    // 原文件损坏且没能备份：写到恢复文件，绝不覆盖用户原始数据
                    target = SettingPath + ".recovered";
                    AppLogger.Warning($"原配置文件未能备份，当前配置已保存到 {target}", nameof(SaveSetting));
                }
                AtomicFile.WriteAllText(target, json);
                lastSavedFingerprint = json;
            }
            catch (Exception ex)
            {
                AppLogger.Exception("保存配置失败", ex);
                throw new IOException($"保存配置失败：{ex.Message}", ex);
            }
        }

        /// <summary>上次落盘的配置内容指纹：用于自动保存时判断配置是否真的改过</summary>
        string? lastSavedFingerprint;

        /// <summary>
        /// 自动保存：配置原本只在关闭窗口时落盘，程序崩溃、被任务管理器结束或断电都会丢失全部配置。
        /// 这里定时比对内容指纹，只有真的改过才写盘，避免无谓的磁盘写入。
        /// </summary>
        void AutoSaveTick()
        {
            if (disposed) return;
            try
            {
                var json = new ParameterFile { Name = ConfigName, NetworkList = NetworkList }.ToJson();
                if (json == lastSavedFingerprint) return;
                SaveSetting();
                AppLogger.Info("配置已自动保存", nameof(AutoSaveTick));
            }
            catch (Exception ex)
            {
                // 自动保存失败不弹窗（可能发生在用户正忙其它操作时），只记日志
                AppLogger.Exception("自动保存配置失败", ex, nameof(AutoSaveTick));
            }
        }

        /// <summary>加载失败时备份损坏的配置文件，保证退出保存不会把用户原始数据覆盖掉</summary>
        void BackupBrokenSettingFile()
        {
            settingBackupOk = false;
            try
            {
                if (!File.Exists(SettingPath)) { settingBackupOk = true; return; }
                var backup = Path.Combine(AppDataDir,
                    $"{Path.GetFileNameWithoutExtension(fileName)}.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(SettingPath, backup, overwrite: true);
                settingBackupOk = true;
                AppLogger.Warning($"原配置文件已损坏，已备份到：{backup}", nameof(LoadSetting));
            }
            catch (Exception ex)
            {
                AppLogger.Exception("备份损坏的配置文件失败", ex);
            }
        }

        public void LoadSetting()
        {
            try
            {
                // 旧配置迁移：程序目录里有、%LOCALAPPDATA% 里没有时，复制一份过来
                if (!File.Exists(SettingPath) && File.Exists(LegacySettingPath))
                {
                    Directory.CreateDirectory(AppDataDir);
                    File.Copy(LegacySettingPath, SettingPath, overwrite: true);
                }

                if (!File.Exists(SettingPath)) return;
                var js = File.ReadAllText(SettingPath);
                var file = ParameterFile.Parse(js);
                if (!string.IsNullOrWhiteSpace(file.Name)) ConfigName = file.Name;
                var list = file.NetworkList;
                if (list is not null)
                {
                    NetworkList.Clear();
                    foreach (var item in list)
                    {
                        if (item is null) continue;
                        // 剔除 null 站点/规则，避免后续遍历抛 NullReferenceException
                        item.RemoveNullItems();
                        NetworkList.Add(item);
                    }
                    // 已有重名只记日志、不自动改名：避免每次启动都弹窗打扰；导入时已弹窗提示过。
                    // 用户可在界面上按 Guid 精确定位并手动改名。
                    var duplicates = ModelCloner.FindDuplicateNames(NetworkList);
                    if (duplicates.Length > 0)
                        AppLogger.Warning($"配置中存在同名项目（请手动修改）：{Environment.NewLine}{duplicates}", nameof(LoadSetting));
                    // 记录当前指纹：避免启动后立刻重复写盘
                    lastSavedFingerprint = new ParameterFile { Name = ConfigName, NetworkList = NetworkList }.ToJson();
                }
            }
            catch (Exception ex)
            {
                // 启动加载失败不能阻断程序：只记录日志，继续使用默认/当前配置；
                // 但必须备份原文件——否则退出时会把空配置写回，把用户数据清掉
                settingLoadFailed = true;
                BackupBrokenSettingFile();
                AppLogger.Exception("加载本地配置失败", ex);
            }
        }

        /// <summary>旧配置补齐稳定 ID，保证规则跨网络引用可用</summary>
        void EnsureIds() => EnsureIds(NetworkList);

        /// <summary>供 MCP import_config 使用：替换配置前统一补齐/去重所有层级 Id。</summary>
        internal void EnsureImportedIds(IEnumerable<NetworkConfigModel> list) => EnsureIds(list);

        /// <summary>
        /// 对指定网络列表补齐并去重稳定 ID（导入时先处理新列表，避免污染当前配置）。
        /// 重复 Id 会让按 GUID 的查找命中错误对象，必须重新生成。
        /// </summary>
        void EnsureIds(IEnumerable<NetworkConfigModel> list)
        {
            var all = list.ToList();

            // 先剔除 null 站点/规则：这些空元素会让后续遍历抛 NullReferenceException，
            // 手改过的 JSON 或导入的异常数据都可能带进来
            foreach (var network in all)
                network?.RemoveNullItems();

            // 第一步：记录改写前的 (网络 Id, 站点 Id) → 站点对象。
            // 重复 GUID 时同一键可能对应多个对象，因此保留列表，供后面按“引用实际指向谁”解析
            var candidates = new Dictionary<(Guid netId, Guid staId), List<StationInformationModel>>();
            var stationOwner = new Dictionary<StationInformationModel, NetworkConfigModel>();
            var originalNetworkIds = new Dictionary<NetworkConfigModel, Guid>();
            foreach (var network in all)
            {
                if (network is null) continue;
                originalNetworkIds[network] = network.Id;
                if (network.StationList is null) continue;
                foreach (var station in network.StationList)
                {
                    if (station is null) continue;
                    stationOwner[station] = network;
                    var key = (network.Id, station.Id);
                    if (!candidates.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<StationInformationModel>();
                        candidates[key] = bucket;
                    }
                    bucket.Add(station);
                }
            }

            // 第二步：补齐/去重各级 Id（空 Id 与重复 Id 重新生成），并记录每个对象的新 Id
            var networkIds = new HashSet<Guid>();
            var stationIds = new HashSet<Guid>();
            var rulerIds = new HashSet<Guid>();
            var newNetworkIds = new Dictionary<NetworkConfigModel, Guid>();
            var newStationIds = new Dictionary<StationInformationModel, Guid>();

            foreach (var network in all)
            {
                if (network is null) continue;
                if (network.Id == Guid.Empty || !networkIds.Add(network.Id)) network.Id = Guid.NewGuid();
                newNetworkIds[network] = network.Id;
                if (network.StationList is null) continue;
                foreach (var station in network.StationList)
                {
                    if (station is null) continue;
                    if (station.Id == Guid.Empty || !stationIds.Add(station.Id)) station.Id = Guid.NewGuid();
                    newStationIds[station] = station.Id;
                    if (station.RulerList is null) continue;
                    foreach (var ruler in station.RulerList)
                    {
                        if (ruler is null) continue;
                        if (ruler.Id == Guid.Empty || !rulerIds.Add(ruler.Id)) ruler.Id = Guid.NewGuid();
                    }
                }
            }

            // 第三步：把规则的跨站引用换算到新 Id。
            // 不能用“旧 Id → 新 Id”的全局字典：重复 GUID 时旧 Id 同时属于“保留原值的对象”和“被改名的对象”，
            // 全局替换会把指向保留对象的引用改指到被改名的对象上（写到了别的站点）
            foreach (var network in all)
            {
                if (network is null) continue;
                if (network.StationList is null) continue;
                foreach (var station in network.StationList)
                {
                    if (station is null) continue;
                    if (station.RulerList is null) continue;
                    foreach (var ruler in station.RulerList)
                    {
                        if (ruler is null) continue;
                        var input = ResolveRef(ruler.InputNetworkId, ruler.InputStationId, network);
                        if (input is not null)
                        {
                            ruler.InputNetworkId = input.Value.netId;
                            ruler.InputStationId = input.Value.staId;
                        }
                        var target = ResolveRef(ruler.TargetNetworkId, ruler.TargetStationId, network);
                        if (target is not null)
                        {
                            ruler.TargetNetworkId = target.Value.netId;
                            ruler.TargetStationId = target.Value.staId;
                        }
                    }
                }
            }

            // 解析一条引用：先确定它指向哪个具体对象，再换算成改写后的 Id
            (Guid netId, Guid staId)? ResolveRef(Guid refNetId, Guid refStaId, NetworkConfigModel owner)
            {
                if (refNetId == Guid.Empty && refStaId == Guid.Empty) return null;

                // 只引用网络（未指定站点）
                if (refStaId == Guid.Empty)
                {
                    NetworkConfigModel? net = null;
                    // 优先取规则所属网络：重复网络 Id 时它才是这条引用最可能指向的对象
                    if (originalNetworkIds.TryGetValue(owner, out var ownerOldId) && ownerOldId == refNetId)
                        net = owner;
                    else
                        net = all.FirstOrDefault(n => originalNetworkIds.TryGetValue(n, out var id) && id == refNetId);
                    if (net is null) return null;
                    return (newNetworkIds[net], Guid.Empty);
                }

                if (!candidates.TryGetValue((refNetId, refStaId), out var bucket) || bucket.Count == 0) return null;
                // 同一站点 Id 可能在多个网络重复：优先取规则所属网络内的站点（“本网络引用”的常见语义）
                var target = bucket.FirstOrDefault(s => stationOwner.TryGetValue(s, out var o) && o == owner) ?? bucket[0];
                if (!stationOwner.TryGetValue(target, out var targetNet)) return null;
                return (newNetworkIds[targetNet], newStationIds[target]);
            }
        }

        bool refreshingStationTargets;
        /// <summary>跨网络移动站点期间暂停选项刷新：避免移除/加入的中间态清空规则里对移动站点的引用</summary>
        bool suppressStationTargetRefresh;

        /// <summary>
        /// 防抖刷新下拉选项：站点名/站号改为逐字提交后，每敲一个键都会触发一次全量刷新
        /// （重建三层下拉选项 + 对所有规则重新同步选择），大配置下会明显卡顿。
        /// 这里把连续输入合并成最后一次刷新。
        /// </summary>
        /// <remarks>可空：构造函数里事件订阅早于定时器创建，未赋值时不能直接访问。</remarks>
        readonly DispatcherTimer? stationTargetsTimer;

        static readonly TimeSpan StationTargetsDebounce = TimeSpan.FromMilliseconds(200);

        void ScheduleStationTargetsRefresh()
        {
            if (disposed) return;
            var timer = stationTargetsTimer;
            // 构造尚未完成（定时器还没创建）时直接刷新，避免空引用
            if (timer is null) { RefreshStationTargets(); return; }
            timer.Stop();
            timer.Start();
        }

        /// <summary>刷新所有站点下拉选项（供伺服流量泵选择输出目标）</summary>
        public void RefreshStationTargets()
        {
            // ListChanged/StationsChanged 会在增删项时同步触发；重入时直接返回，
            // 避免在同一通知链里反复 Add/RemoveAt 导致索引失效与绑定集合枚举异常
            if (refreshingStationTargets) return;
            refreshingStationTargets = true;
            try
            {
                var networks = RuleRuntime.Networks;
                var stations = RuleRuntime.Stations;
                // 配置里可能混入 null 元素（手改 JSON / 导入异常数据）：
                // 直接遍历会在启动时抛 NullReferenceException，整个程序起不来
                var networkList = NetworkList.ToArray().Where(n => n is not null).ToArray();

                // 原地更新选项对象，保持引用稳定，避免 SelectedItem 因对象重建而丢失
                var networkIds = new HashSet<Guid>();
                // 用字典索引替代 FirstOrDefault 线性查找：站点多时每次刷新都是 O(n²)
                var networkIndex = new Dictionary<Guid, NetworkTargetOption>();
                foreach (var o in networks)
                    if (!networkIndex.ContainsKey(o.Id)) networkIndex[o.Id] = o;
                foreach (var network in networkList)
                {
                    networkIds.Add(network.Id);
                    if (!networkIndex.TryGetValue(network.Id, out var opt))
                    {
                        opt = new NetworkTargetOption { Id = network.Id, Name = network.Name };
                        networkIndex[network.Id] = opt;
                        networks.Add(opt);
                    }
                    else if (opt.Name != network.Name)
                    {
                        opt.Name = network.Name;
                    }
                }
                for (int i = networks.Count - 1; i >= 0; i--)
                {
                    if (i >= networks.Count) continue;
                    if (!networkIds.Contains(networks[i].Id)) networks.RemoveAt(i);
                }

                var stationIds = new HashSet<Guid>();
                var stationIndex = new Dictionary<Guid, StationTargetOption>();
                foreach (var o in stations)
                    if (!stationIndex.ContainsKey(o.StationId)) stationIndex[o.StationId] = o;
                foreach (var network in networkList)
                {
                    foreach (var station in network.StationList.ToArray())
                    {
                        if (station is null) continue;
                        stationIds.Add(station.Id);
                        if (!stationIndex.TryGetValue(station.Id, out var opt))
                        {
                            opt = new StationTargetOption
                            {
                                NetworkId = network.Id, StationId = station.Id,
                                NetworkName = network.Name, StationNo = station.StationNo,
                                StationName = station.Name,
                                DisplayName = $"{station.StationNo} ({station.Name})"
                            };
                            stationIndex[station.Id] = opt;
                            stations.Add(opt);
                        }
                        else
                        {
                            opt.NetworkId = network.Id;
                            opt.NetworkName = network.Name;
                            opt.StationNo = station.StationNo;
                            opt.StationName = station.Name;
                            opt.DisplayName = $"{station.StationNo} ({station.Name})";
                        }
                    }
                }
                for (int i = stations.Count - 1; i >= 0; i--)
                {
                    if (i >= stations.Count) continue;
                    if (!stationIds.Contains(stations[i].StationId)) stations.RemoveAt(i);
                }

                // 保持集合实例稳定：RuleRuntime 的集合已被原地更新，只有首次（实例不同）才赋值，
                // 避免每次编辑站点名/站号都整体替换 BindingList 引发三层 ComboBox 级联重绑定
                if (!ReferenceEquals(NetworkTargets, networks)) NetworkTargets = networks;
                if (!ReferenceEquals(StationTargets, stations)) StationTargets = stations;

                // 配置加载/列表变化后，按 Guid 重新关联下拉选择
                foreach (var network in networkList)
                    foreach (var station in network.StationList.ToArray())
                    {
                        if (station is null) continue;
                        foreach (var ruler in station.RulerList.ToArray())
                            if (ruler is not null) ruler.SyncTargetOptions();
                    }
            }
            finally { refreshingStationTargets = false; }
        }

        /// <summary>
        /// 同一网络内拖拽排序。移除/插入会多次触发列表变更通知，
        /// 期间暂停选项刷新，避免中间态清空规则引用并减少无谓的全量重绑定。
        /// </summary>
        public void ReorderStationsInNetwork(NetworkConfigModel network,
            IReadOnlyList<StationInformationModel> stations, StationInformationModel? target, bool insertAfter)
        {
            suppressStationTargetRefresh = true;
            try { network.ReorderStations(stations, target, insertAfter); }
            finally
            {
                suppressStationTargetRefresh = false;
                RefreshStationTargets();
            }
        }

        /// <summary>
        /// 把站点从 source 移动到 target（拖拽到其它网络）：保留站点对象及其规则，
        /// 目标网络站号冲突时自动分配空闲站号，并同步更新规则中以 (网络Guid,站点Guid) 保存的跨网络引用。仅停止状态可用。
        /// </summary>
        public void MoveStationsToNetwork(NetworkConfigModel source, NetworkConfigModel target,
            IReadOnlyList<StationInformationModel> stations, int? insertIndex = null)
        {
            if (ReferenceEquals(source, target) || !source.CanEdit || !target.CanEdit) return;
            var moving = stations.Where(s => source.StationList.Contains(s)).ToList();
            if (moving.Count == 0) return;
            var movedIds = new HashSet<Guid>(moving.Select(s => s.Id));

            // 移除/加入会多次触发 StationsChanged；期间暂停选项刷新，
            // 否则中间态（站点不在任何网络里）会把规则中对该站点的引用清空。
            suppressStationTargetRefresh = true;
            try
            {
                foreach (var s in moving) source.StationList.Remove(s);

                int index = insertIndex is null
                    ? target.StationList.Count
                    : Math.Clamp(insertIndex.Value, 0, target.StationList.Count);
                foreach (var s in moving)
                {
                    // Modbus 站号在同一网络内必须唯一：冲突时改分配目标网络的空闲站号
                    if (target.StationList.Any(x => x.StationNo == s.StationNo))
                    {
                        int free = Enumerable.Range(1, 247)
                            .FirstOrDefault(n => !target.StationList.Any(x => x.StationNo == n), 0);
                        if (free > 0)
                        {
                            AppLogger.Warning(
                                $"站点「{s.Name}」移动到网络「{target.Name}」时站号 {s.StationNo} 冲突，已改为 {free}。",
                                nameof(MoveStationsToNetwork));
                            s.StationNo = free;
                        }
                    }
                    target.StationList.Insert(index++, s);
                }

                // 站点换了所属网络，规则引用里的网络 Guid 要跟着变；站点 Guid 与全部设置保持不变。
                // 改网络 Guid 会触发下拉刷新并把不在该网络的站点 Guid 清空，故先记下站点 Guid 再写回。
                foreach (var network in NetworkList.ToArray())
                    foreach (var station in network.StationList.ToArray())
                        foreach (var ruler in station.RulerList.ToArray())
                        {
                            if (ruler.InputNetworkId == source.Id && movedIds.Contains(ruler.InputStationId))
                            {
                                Guid stationId = ruler.InputStationId;
                                ruler.InputNetworkId = target.Id;
                                ruler.InputStationId = stationId;
                            }
                            if (ruler.TargetNetworkId == source.Id && movedIds.Contains(ruler.TargetStationId))
                            {
                                Guid stationId = ruler.TargetStationId;
                                ruler.TargetNetworkId = target.Id;
                                ruler.TargetStationId = stationId;
                            }
                        }

                // 修正选中项：源网络可能失去了当前选中站点
                if (source.SelectedStation is null || !source.StationList.Contains(source.SelectedStation))
                    source.SelectedStation = source.StationList.FirstOrDefault();
                // 目标网络正好是当前显示的网络时，选中最后移入的站点
                if (ReferenceEquals(SelectedNetwork, target))
                    target.SelectedStation = moving[^1];
            }
            finally
            {
                suppressStationTargetRefresh = false;
                RefreshStationTargets();
            }
        }

        /// <summary>
        /// 把规则从 source 移动到 target（拖拽到其它从站）：保留规则对象与全部参数。
        /// 规则对其它从站的引用以 Guid 保存、与规则自身归属无关，移动后依然有效，无需改写。仅停止状态可用。
        /// </summary>
        public void MoveRulersToStation(StationInformationModel source, StationInformationModel target,
            IReadOnlyList<RulerModel> rulers, int? insertIndex = null)
        {
            if (ReferenceEquals(source, target) || !source.CanEdit || !target.CanEdit) return;
            var moving = rulers.Where(r => source.RulerList.Contains(r)).ToList();
            if (moving.Count == 0) return;

            foreach (var r in moving) source.RulerList.Remove(r);
            int index = insertIndex is null
                ? target.RulerList.Count
                : Math.Clamp(insertIndex.Value, 0, target.RulerList.Count);
            foreach (var r in moving) target.RulerList.Insert(index++, r);

            // 修正选中项：源站点可能失去了当前选中规则
            if (source.SelectedRuler is null || !source.RulerList.Contains(source.SelectedRuler))
                source.SelectedRuler = source.RulerList.FirstOrDefault();
            // 目标站点选中最后移入的规则（可能是当前显示的站点）
            if (target.RulerList.Contains(moving[^1])) target.SelectedRuler = moving[^1];
        }

        #region 自动更新

        /// <summary>自动更新的持久化设置</summary>
        UpdateSettings updateSettings = new();
        /// <summary>已定位到的最新版本信息（用于打开升级对话框）</summary>
        UpdateInfo? pendingUpdate;
        /// <summary>检查更新的取消令牌（与网络运行无关，单独管理）</summary>
        CancellationTokenSource? updateCts;

        partial void OnUpdateAutoCheckChanged(bool value)
        {
            if (updateSettings.AutoCheck == value) return;
            updateSettings.AutoCheck = value;
            updateSettings.Save();
        }

        partial void OnUpdateAutoPromptChanged(bool value)
        {
            if (updateSettings.AutoPrompt == value) return;
            updateSettings.AutoPrompt = value;
            updateSettings.Save();
        }

        /// <summary>状态栏按钮：已有新版本时直接打开升级对话框，否则重新检查</summary>
        [RelayCommand]
        async Task CheckUpdateAsync()
        {
            if (IsUpdateBusy) return;
            if (HasUpdate && pendingUpdate is not null)
            {
                ShowUpdateWindow(pendingUpdate);
                return;
            }
            await CheckUpdateCoreAsync(force: true);
        }

        /// <summary>启动后自动检查：受 24 小时间隔限制，避免每次启动都联网</summary>
        [RelayCommand]
        async Task CheckUpdateOnStartupAsync() => await CheckUpdateCoreAsync(force: false);

        async Task CheckUpdateCoreAsync(bool force)
        {
            if (disposed) return;
            if (IsUpdateBusy) return;

            var settings = UpdateSettings.Load();
            updateSettings = settings;
            if (!force)
            {
                if (!settings.AutoCheck)
                {
                    AppLogger.Info("跳过自动检查：已关闭启动时自动检查", nameof(MainWindowViewModel));
                    return;
                }
                if (DateTime.Now - settings.LastCheckTime < UpdateSettings.CheckInterval)
                {
                    AppLogger.Info($"跳过自动检查：距上次检查不足 {UpdateSettings.CheckInterval.TotalHours:0} 小时", nameof(MainWindowViewModel));
                    return;
                }
            }

            IsUpdateBusy = true;
            UpdateStatusText = "检查中…";
            var cts = new CancellationTokenSource();
            updateCts = cts;
            // 需要弹窗时先记下来，等 finally 收尾（IsUpdateBusy 复位）后再弹：
            // ShowDialog 是模态的，会阻塞在这里，不先复位的话状态栏会一直停在“检查中…”，
            // 用户手动点检查也会被 IsUpdateBusy 守卫挡住
            UpdateInfo? toPrompt = null;
            try
            {
                var (state, info) = await UpdateService.CheckAsync(settings.PreferSelfContained, cts.Token);
                if (disposed) return;

                settings.LastCheckTime = DateTime.Now;
                settings.Save();

                ApplyUpdateState(state, info);
                AppLogger.Info($"新版本检查结果：{state}", nameof(MainWindowViewModel));

                // 发现新版本：按设置决定是否自动弹窗
                if (state == UpdateCheckState.UpdateAvailable && info is not null)
                {
                    pendingUpdate = info;
                    LatestVersion = info.Version.ToString();
                    var skipped = settings.SkippedVersion;
                    if (settings.AutoPrompt && skipped != info.Version.ToString())
                        toPrompt = info;
                }
                else if (state != UpdateCheckState.UpdateAvailable)
                {
                    pendingUpdate = null;
                    LatestVersion = null;
                }
            }
            catch (OperationCanceledException)
            {
                // 用户主动取消或程序退出，不算失败
            }
            catch (Exception ex)
            {
                AppLogger.Exception("检查新版本失败", ex);
                ApplyUpdateState(UpdateCheckState.Failed, null);
            }
            finally
            {
                updateCts = null;
                cts.Dispose();
                IsUpdateBusy = false;
            }

            // 收尾之后再弹窗
            if (toPrompt is not null && !disposed)
                ShowUpdateWindow(toPrompt);
        }

        void ApplyUpdateState(UpdateCheckState state, UpdateInfo? info)
        {
            UpdateState = state;
            HasUpdate = state == UpdateCheckState.UpdateAvailable && info is not null;
            IsUpdateLatest = state == UpdateCheckState.UpToDate;
            IsUpdateOffline = state == UpdateCheckState.Offline;
            switch (state)
            {
                case UpdateCheckState.Offline:
                    UpdateStatusText = "离线";
                    break;
                case UpdateCheckState.UpToDate:
                    UpdateStatusText = "已是最新";
                    break;
                case UpdateCheckState.UpdateAvailable:
                    UpdateStatusText = $"新版本 v{info?.Version}";
                    break;
                case UpdateCheckState.Failed:
                    UpdateStatusText = "检查失败";
                    break;
                default:
                    UpdateStatusText = "检查更新";
                    break;
            }
        }

        /// <summary>打开升级对话框（模态）</summary>
        void ShowUpdateWindow(UpdateInfo info)
        {
            var main = System.Windows.Application.Current?.MainWindow;
            if (main is null) return;
            try
            {
                AppLogger.Info($"打开升级对话框：{info.Version}（便携包 {info.AssetName}）", nameof(ShowUpdateWindow));
                var window = new UpdateWindow(this, info)
                {
                    Owner = main,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                AppLogger.Exception("打开升级窗口失败", ex);
            }
        }

        /// <summary>跳过当前版本：不再提示，但仍会继续检查后续版本</summary>
        [RelayCommand]
        void SkipCurrentVersion()
        {
            if (pendingUpdate is null) return;
            updateSettings.SkippedVersion = pendingUpdate.Version.ToString();
            updateSettings.Save();
            HasUpdate = false;
            UpdateStatusText = "已跳过";
        }

        /// <summary>在浏览器中打开发布页面</summary>
        [RelayCommand]
        void OpenReleasePage()
        {
            var url = pendingUpdate?.ReleaseUrl;
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLogger.Exception("打开发布页面失败", ex);
            }
        }

        /// <summary>
        /// 升级前收尾：停网络、保存配置、关闭主窗口。
        /// 安装程序会等待本进程退出后再替换文件，因此这里必须让程序干净地退出。
        /// </summary>
        internal async Task PrepareForUpgradeAndExitAsync()
        {
            try
            {
                if (cts is not null)
                {
                    // 停网络：释放监听端口，避免新版本启动时端口被占
                    try { await Task.WhenAll(tasks.ToArray()); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Exception("升级前停止网络失败", ex);
            }

            try { SaveSetting(); }
            catch (Exception ex) { AppLogger.Exception("升级前保存配置失败", ex); }

            var main = System.Windows.Application.Current?.MainWindow;
            if (main is not null)
            {
                // 走正常关闭流程：OnClosing 里会再保存一次并释放资源
                main.Close();
            }
            else
            {
                System.Windows.Application.Current?.Shutdown();
            }
        }

        #endregion
    }
}
