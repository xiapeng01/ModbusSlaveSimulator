using System;
using System.Windows;
using System.Windows.Controls;

namespace 通用模拟器
{
    /// <summary>下拉选项：显示文本 + 实际值（配合 SelectedValuePath 使用）</summary>
    public sealed class ChoiceOption
    {
        public string Text { get; init; } = "";
        public object Value { get; init; } = null!;
        public override string ToString() => Text;
    }

    public partial class McpSettingsWindow : Window
    {
        readonly MainWindowViewModel vm;

        public McpSettingsWindow(MainWindowViewModel viewModel)
        {
            InitializeComponent();
            vm = viewModel;
            // 下拉选项用 ItemsSource + SelectedValue：
            // 固定写死的 ComboBoxItem 只能靠 SelectedIndex 回显，
            // 导入的设置值（尤其列表里没有的值）根本显示不出来
            cmbTransport.ItemsSource = new[]
            {
                new ChoiceOption { Text = "Streamable HTTP（推荐）", Value = McpTransport.Http },
                new ChoiceOption { Text = "stdio（子进程）", Value = McpTransport.Stdio },
            };
            cmbTransport.DisplayMemberPath = "Text";
            cmbTransport.SelectedValuePath = "Value";

            cmbAccess.ItemsSource = new[]
            {
                new ChoiceOption { Text = "只读", Value = McpAccessLevel.ReadOnly },
                new ChoiceOption { Text = "读写（可改配置与写寄存器）", Value = McpAccessLevel.ReadWrite },
                new ChoiceOption { Text = "完全（含启停等运行期控制）", Value = McpAccessLevel.Full },
            };
            cmbAccess.DisplayMemberPath = "Text";
            cmbAccess.SelectedValuePath = "Value";

            // 所有 XAML 控件已创建完毕后再挂事件；若在 XAML 上挂接，
            // Text="3000"/IsSelected="True" 等初始值会在 InitializeComponent 期间触发处理器，
            // 此时后面的控件（如 cmbHost）尚未生成，访问会抛 NullReferenceException。
            cmbTransport.SelectionChanged += CmbTransport_SelectionChanged;
            txtPort.TextChanged += PortOrPath_TextChanged;
            txtPath.TextChanged += PortOrPath_TextChanged;
            LoadFrom(McpSettings.Load());
            RefreshStatus();
        }

        void LoadFrom(McpSettings s)
        {
            chkEnabled.IsChecked = s.Enabled;
            cmbTransport.SelectedValue = s.Transport;
            cmbHost.Text = s.Host;
            txtPort.Text = s.Port.ToString();
            txtPath.Text = s.Path;
            txtToken.Password = s.Token;
            cmbAccess.SelectedValue = s.AccessLevel;
            chkRead.IsChecked = s.ToolGroups.HasFlag(McpToolGroups.Read);
            chkConfig.IsChecked = s.ToolGroups.HasFlag(McpToolGroups.ConfigWrite);
            chkRuntime.IsChecked = s.ToolGroups.HasFlag(McpToolGroups.RuntimeControl);
            chkRegister.IsChecked = s.ToolGroups.HasFlag(McpToolGroups.RegisterWrite);
            chkLog.IsChecked = s.ToolGroups.HasFlag(McpToolGroups.Log);
            UpdateExample();
        }

        McpSettings Collect()
        {
            var s = new McpSettings
            {
                Enabled = chkEnabled.IsChecked == true,
                Transport = cmbTransport.SelectedValue is McpTransport transport ? transport : McpTransport.Http,
                Host = string.IsNullOrWhiteSpace(cmbHost.Text) ? "127.0.0.1" : cmbHost.Text.Trim(),
                Path = string.IsNullOrWhiteSpace(txtPath.Text) ? "/mcp" : txtPath.Text.Trim(),
                Token = txtToken.Password ?? ""
            };
            if (!int.TryParse(txtPort.Text.Trim(), out var port) || port < 1 || port > 65535)
                throw new ArgumentException("端口必须是 1~65535 之间的整数");
            s.Port = port;

            s.AccessLevel = cmbAccess.SelectedValue is McpAccessLevel level ? level : McpAccessLevel.ReadWrite;
            var groups = McpToolGroups.None;
            if (chkRead.IsChecked == true) groups |= McpToolGroups.Read;
            if (chkConfig.IsChecked == true) groups |= McpToolGroups.ConfigWrite;
            if (chkRuntime.IsChecked == true) groups |= McpToolGroups.RuntimeControl;
            if (chkRegister.IsChecked == true) groups |= McpToolGroups.RegisterWrite;
            if (chkLog.IsChecked == true) groups |= McpToolGroups.Log;
            s.ToolGroups = groups;
            return s;
        }

        void UpdateExample()
        {
            // 控件未全部创建完成时不更新示例，避免初始化期间的事件重入
            if (cmbHost is null || txtPort is null || txtPath is null || txtExample is null) return;
            var host = string.IsNullOrWhiteSpace(cmbHost.Text) ? "127.0.0.1" : cmbHost.Text.Trim();
            var port = int.TryParse(txtPort.Text.Trim(), out var p) ? p : 3000;
            var path = string.IsNullOrWhiteSpace(txtPath.Text) ? "/mcp" : txtPath.Text.Trim();
            if (!path.StartsWith("/")) path = "/" + path;
            if (!path.EndsWith("/")) path += "/";
            txtExample.Text = $"{{\"mcpServers\":{{\"通用模拟器\":{{\"url\":\"http://{host}:{port}{path}\"}}}}}}";
        }

        void RefreshStatus()
        {
            var service = vm.McpService;
            if (service is null) return;
            txtStatus.Text = service.IsRunning ? "● 运行中" : "○ 已关闭";
            txtEndpoint.Text = service.IsRunning
                ? $"{service.Settings.Transport}  {service.Endpoint}  ·  级别 {service.Settings.AccessLevel}"
                : string.IsNullOrWhiteSpace(service.LastError) ? "" : service.LastError;
        }

        void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var settings = Collect();
                // 先落盘：保存失败时服务保持原状，界面与实际状态不会出现不一致
                settings.Save();
                if (vm.McpService?.IsRunning == true)
                {
                    // 正在运行时：先停服务，再按“启用”勾选决定是否重启（取消勾选即保持关闭）
                    vm.McpService.Stop();
                    if (settings.Enabled)
                    {
                        try { vm.McpService.Start(settings); }
                        catch (Exception ex)
                        {
                            MessageBox.Show($"设置已保存，但服务启动失败：{ex.Message}", "MCP",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                }
                else if (settings.Enabled)
                {
                    try { vm.McpService?.Start(settings); }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"设置已保存，但服务启动失败：{ex.Message}", "MCP",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                vm.RefreshMcpStatus();
                RefreshStatus();
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
                // 保存失败时也刷新状态：服务可能已经被停止，界面不能还显示“运行中”
                vm.RefreshMcpStatus();
                RefreshStatus();
            }
        }

        void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        void Close_Click(object sender, RoutedEventArgs e) => Close();

        void CmbTransport_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateExample();
        void PortOrPath_TextChanged(object sender, TextChangedEventArgs e) => UpdateExample();
    }
}
