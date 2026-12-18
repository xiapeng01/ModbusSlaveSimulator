using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace 通用模拟器
{
    /// <summary>
    /// 新版本提示与升级对话框：展示版本差异与更新说明，下载安装包后调用静默安装完成升级。
    /// </summary>
    public partial class UpdateWindow : Window
    {
        readonly MainWindowViewModel vm;
        UpdateInfo info;
        CancellationTokenSource? cts;
        bool busy;

        public UpdateWindow(MainWindowViewModel viewModel, UpdateInfo updateInfo)
        {
            InitializeComponent();
            vm = viewModel;
            info = updateInfo;

            txtCurrent.Text = UpdateService.CurrentVersion.ToString();
            txtNew.Text = info.Version.ToString();

            cmbKind.ItemsSource = new[]
            {
                new ChoiceOption { Text = "不含运行时（需已安装 .NET 10 桌面运行时，约 1 MB）", Value = false },
                new ChoiceOption { Text = "自带运行时（无需安装 .NET，约 45 MB）", Value = true },
            };
            cmbKind.SelectedValue = info.SelfContained;

            // 既不是安装态，程序目录也不可写：无法自动替换程序文件
            var method = UpdateService.CurrentUpgradeMethod;
            if (method == UpdateService.UpgradeMethod.Portable)
            {
                // 便携部署：解压覆盖自己的程序目录即可完成升级，不需要管理员权限
                txtAssetTitle.Text = "便携包";
                txtWarn.Text = "便携部署：将下载便携包并覆盖当前程序目录，无需管理员权限。";
                txtWarn.Visibility = Visibility.Visible;
            }
            else if (method == UpdateService.UpgradeMethod.None)
            {
                txtWarn.Text = "当前程序目录不可写，无法自动替换程序文件。" +
                               "将为你打开发布页面，请手动下载。";
                txtWarn.Visibility = Visibility.Visible;
                btnUpgrade.Content = "打开发布页面";
            }
            else if (info.AssetUrl.Length == 0)
            {
                txtWarn.Text = "未能自动定位到安装包（发布资产命名可能不一致），请手动下载。";
                txtWarn.Visibility = Visibility.Visible;
                btnUpgrade.Content = "打开发布页面";
            }

            RefreshNotes();
            RefreshMeta();
        }

        void RefreshNotes()
        {
            var notes = StripMarkdown(info.Notes);
            if (notes.Length == 0)
            {
                txtNotes.Visibility = Visibility.Collapsed;
                txtNoNotes.Text = "该版本没有提供更新说明，可点击下方按钮查看发布页面。";
                txtNoNotes.Visibility = Visibility.Visible;
                return;
            }
            txtNotes.Text = notes;
        }

        /// <summary>把 Markdown 粗略转成纯文本：发布说明只是给人看的，不需要完整渲染</summary>
        static string StripMarkdown(string markdown)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return "";
            var text = markdown.Replace("\r\n", "\n");
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                // 标题标记
                line = line.TrimStart('#').Trim();
                // 行内强调与链接：只保留可读文本
                line = line.Replace("**", "").Replace("__", "").Replace("`", "");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\[([^\]]*)\]\([^)]*\)", "$1");
                lines[i] = line;
            }
            var joined = string.Join("\n", lines).Trim();
            // 去掉连续空行：发布说明可能来自 HTML 转换，空白行会撑出大片留白
            joined = System.Text.RegularExpressions.Regex.Replace(joined, @"\n{3,}", "\n\n");
            return joined;
        }

        void RefreshMeta()
        {
            var parts = new System.Collections.Generic.List<string>();
            var isZip = info.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (info.AssetSize > 0)
                parts.Add($"{(isZip ? "便携包" : "安装包")} {info.AssetSize / 1024.0 / 1024.0:0.0} MB");
            if (info.AssetName.Length > 0)
                parts.Add(info.AssetName);
            parts.Add(info.Sha256 is null ? "无可用校验和" : "已提供 SHA-256 校验");
            txtSize.Text = string.Join("　·　", parts);
        }

        async void Kind_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (cmbKind.SelectedValue is not bool selfContained) return;
            if (selfContained == info.SelfContained) return;
            try
            {
                txtStatus.Text = "正在切换下载内容…";
                // 只换资产信息，不重新拉发布说明（说明与资产类型无关）
                var resolved = await UpdateService.ResolveVariantAsync(info, selfContained, default);
                info = resolved;
                RefreshMeta();
                RefreshNotes();
                txtStatus.Text = "";
            }
            catch (Exception ex)
            {
                txtStatus.Text = $"切换下载内容失败：{ex.Message}";
            }
        }

        void ReleasePage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                txtStatus.Text = $"打开发布页面失败：{ex.Message}";
            }
        }

        void Later_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            Close();
        }

        void Close_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            Close();
        }

        async void Upgrade_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;

            var method = UpdateService.CurrentUpgradeMethod;

            // 定位不到资产，或当前环境无法自动升级：只能引导用户手动下载
            if (info.AssetUrl.Length == 0 || method == UpdateService.UpgradeMethod.None)
            {
                ReleasePage_Click(sender, e);
                return;
            }

            busy = true;
            btnUpgrade.IsEnabled = false;
            btnLater.IsEnabled = false;
            btnUpgrade.Content = "正在下载…";
            panelProgress.Visibility = Visibility.Visible;
            barProgress.IsIndeterminate = false;
            barProgress.Value = 0;
            txtStatus.Text = "";
            var isZip = info.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            txtProgress.Text = isZip ? "正在下载便携包…" : "正在下载安装包…";

            cts = new CancellationTokenSource();
            try
            {
                var progress = new Progress<double>(p =>
                {
                    barProgress.Value = p;
                    txtProgress.Text = $"{(isZip ? "正在下载便携包…" : "正在下载安装包…")} {p * 100:0}%";
                });
                var path = await UpdateService.DownloadAsync(info, progress, cts.Token);

                txtProgress.Text = "正在校验…";
                // 去掉“来自互联网”标记，否则运行安装包会弹 SmartScreen 拦截
                UpdateService.UnblockFile(path);

                if (!string.IsNullOrWhiteSpace(info.Sha256))
                {
                    if (!UpdateService.VerifySha256(path, info.Sha256))
                    {
                        txtProgress.Text = "";
                        txtStatus.Text = "校验失败：下载内容与发布方提供的校验和不符，已中止升级。";
                        AppLogger.Error("下载内容 SHA-256 校验失败，已中止升级", nameof(Upgrade_Click));
                        ResetButtons();
                        return;
                    }
                }
                else
                {
                    txtStatus.Text = "未取得校验和，已跳过完整性校验。";
                }

                if (method == UpdateService.UpgradeMethod.Portable)
                {
                    // 便携部署：解压到暂存目录，再由升级助手覆盖程序目录（无需管理员权限）
                    txtProgress.Text = "正在解压…";
                    var staging = Path.Combine(Path.GetTempPath(), "Modbus从站模拟器", "update",
                        info.Version.ToString(), "staging");
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                    UpdateService.ExtractZip(path, staging);

                    txtProgress.Text = "正在准备重启，请在系统弹窗中允许…";
                    // 助手会等待本进程退出后再覆盖文件并拉起新版本
                    UpdateService.LaunchUpdateHelper(staging, UpdateService.AppDirectory);
                    Close();
                    await vm.PrepareForUpgradeAndExitAsync();
                }
                else
                {
                    // 安装态：静默安装，需要管理员权限，会弹一次 UAC
                    txtProgress.Text = "正在启动安装程序，请在系统弹窗中允许…";
                    // 安装程序会等待本进程退出后替换文件并自动启动新版本
                    UpdateService.LaunchInstaller(path);
                    Close();
                    await vm.PrepareForUpgradeAndExitAsync();
                }
            }
            catch (OperationCanceledException)
            {
                txtProgress.Text = "";
                txtStatus.Text = "已取消下载。";
                ResetButtons();
            }
            catch (UpdatePermissionException ex)
            {
                // 权限不足（UAC 被拒 / 被安全软件拦截）：给出可操作的提示
                txtProgress.Text = "";
                txtStatus.Text = ex.Message;
                AppLogger.Error($"升级失败：{ex.Message}", nameof(Upgrade_Click));
                ResetButtons();
            }
            catch (Exception ex)
            {
                txtProgress.Text = "";
                txtStatus.Text = $"升级失败：{ex.Message}";
                AppLogger.Exception("自动升级失败", ex, nameof(Upgrade_Click));
                ResetButtons();
            }
            finally
            {
                cts?.Dispose();
                cts = null;
                busy = false;
            }
        }

        void ResetButtons()
        {
            btnUpgrade.IsEnabled = true;
            btnLater.IsEnabled = true;
            btnUpgrade.Content = "立即升级";
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            // 关闭窗口时取消尚未完成的下载，避免后台继续占用网络
            try { cts?.Cancel(); } catch { }
        }
    }
}
