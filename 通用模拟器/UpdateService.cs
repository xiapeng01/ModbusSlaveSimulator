using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace 通用模拟器
{
    /// <summary>版本检查的结果</summary>
    public sealed class UpdateInfo
    {
        /// <summary>发布标签，如 v1.0.9848.14499（带 v 前缀，拼 URL 时直接可用）</summary>
        public string Tag { get; init; } = "";
        /// <summary>解析出的版本号</summary>
        public Version Version { get; init; } = new(0, 0);
        /// <summary>安装包下载地址；为空表示没定位到安装包（只能提示手动下载）</summary>
        public string AssetUrl { get; init; } = "";
        /// <summary>安装包文件名</summary>
        public string AssetName { get; init; } = "";
        /// <summary>安装包大小（字节），未知为 0</summary>
        public long AssetSize { get; init; }
        /// <summary>期望的 SHA-256（小写十六进制）；为空表示没有可用的校验和</summary>
        public string? Sha256 { get; init; }
        /// <summary>发布说明页面</summary>
        public string ReleaseUrl { get; init; } = "";
        /// <summary>更新说明（纯文本，可能为空）</summary>
        public string Notes { get; init; } = "";
        /// <summary>是否使用自带运行时的安装包</summary>
        public bool SelfContained { get; init; }
    }

    /// <summary>版本检查的状态</summary>
    public enum UpdateCheckState
    {
        /// <summary>尚未检查</summary>
        Unknown,
        /// <summary>未联网（或无法访问 GitHub）</summary>
        Offline,
        /// <summary>已是最新版本</summary>
        UpToDate,
        /// <summary>发现新版本</summary>
        UpdateAvailable,
        /// <summary>检查过程出错</summary>
        Failed
    }

    /// <summary>无法访问 GitHub（多半是没联网）</summary>
    sealed class UpdateOfflineException : Exception
    {
        public UpdateOfflineException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// 自动升级服务：从 GitHub Releases 检测新版本、下载安装包、校验后调用静默安装完成升级。
    ///
    /// 版本检测刻意不走 GitHub API（未认证配额只有 60 次/小时且按出口 IP 计，
    /// 共享出口的办公网很容易被打满），而是请求 releases/latest 并读取 302 跳转里的标签，
    /// 该路径不限流；API 只作为取发布说明与旧版资产列表的补充，取不到也不影响升级。
    /// </summary>
    internal static class UpdateService
    {
        const string Owner = "xiapeng01";
        const string Repo = "ModbusSlaveSimulator";
        const string UserAgent = "ModbusSlaveSimulator";

        /// <summary>不含运行时的安装包名（CI 固定命名）</summary>
        const string FdAsset = "Setup-FD.exe";
        /// <summary>自带运行时的安装包名（CI 固定命名）</summary>
        const string ScAsset = "Setup-SC.exe";
        /// <summary>校验和文件（CI 固定命名）</summary>
        const string SumsAsset = "SHA256SUMS.txt";

        static readonly string ReleasesBase = $"https://github.com/{Owner}/{Repo}/releases";

        /// <summary>检测版本用：不跟随重定向，靠 302 的 Location 拿到最新标签</summary>
        static readonly HttpClient TagClient = CreateClient(allowRedirect: false, timeout: TimeSpan.FromSeconds(15));
        /// <summary>下载用：跟随重定向（GitHub 资产地址会 302 到对象存储），超时给足</summary>
        static readonly HttpClient DownloadClient = CreateClient(allowRedirect: true, timeout: TimeSpan.FromMinutes(15));

        static HttpClient CreateClient(bool allowRedirect, TimeSpan timeout) => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = allowRedirect,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        })
        { Timeout = timeout };

        /// <summary>当前程序版本（与程序集版本一致，即安装包版本）</summary>
        public static Version CurrentVersion { get; } =
            typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0);

        /// <summary>本机安装信息</summary>
        sealed class InstallInfo
        {
            public string? Location;
            public bool SelfContained;
            public bool Installed;
        }

        static InstallInfo? installInfo;

        /// <summary>读取本机安装信息（注册表 → 目录内容），失败返回 null 表示未安装</summary>
        static InstallInfo? GetInstallInfo()
        {
            if (installInfo is not null) return installInfo;
            var info = new InstallInfo();
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var sub = hk.OpenSubKey(UninstallKey);
                    if (sub is null) continue;
                    var loc = sub.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                    {
                        info.Location = loc;
                        info.Installed = true;
                        // 安装程序写入的种类标记（FD=不含运行时 / SC=自带运行时）
                        var kind = sub.GetValue("InstallKind") as string;
                        if (!string.IsNullOrWhiteSpace(kind))
                            info.SelfContained = kind.Trim().Equals("SC", StringComparison.OrdinalIgnoreCase);
                        else
                            // 旧版本没有标记：按目录内容判断（自带运行时会多出 coreclr 等文件）
                            info.SelfContained = File.Exists(Path.Combine(loc, "System.Private.CoreLib.dll"));
                        installInfo = info;
                        return info;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warning($"读取安装信息失败：{ex.Message}", nameof(GetInstallInfo));
                }
            }
            installInfo = info;
            return info;
        }

        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Modbus从站模拟器";

        /// <summary>是否通过安装包安装（源码运行或便携运行时不提供自动升级）</summary>
        public static bool IsInstalled => GetInstallInfo()!.Installed;

        /// <summary>本机安装的是否是自带运行时的版本</summary>
        public static bool UsesSelfContained => GetInstallInfo()!.SelfContained;

        /// <summary>
        /// 检查是否有新版本。
        /// preferSelfContained 为 null 时按本机安装情况自动判断。
        /// </summary>
        public static async Task<(UpdateCheckState State, UpdateInfo? Info)> CheckAsync(
            bool? preferSelfContained, CancellationToken ct)
        {
            try
            {
                var tag = await GetLatestTagAsync(ct).ConfigureAwait(false);
                if (tag is null) return (UpdateCheckState.Failed, null);
                var version = ParseTagVersion(tag);
                if (version is null)
                {
                    AppLogger.Warning($"无法解析发布标签：{tag}", nameof(CheckAsync));
                    return (UpdateCheckState.Failed, null);
                }
                // 已是最新也要留痕：否则“没检查”与“检查了但无更新”在日志里无法区分
                if (version <= CurrentVersion)
                {
                    AppLogger.Info($"检查新版本：已是最新（当前 {CurrentVersion}，线上 {version}）", nameof(CheckAsync));
                    return (UpdateCheckState.UpToDate, null);
                }

                var selfContained = preferSelfContained ?? UsesSelfContained;
                var info = await ResolveAsync(tag, version, selfContained, ct).ConfigureAwait(false);
                AppLogger.Info($"发现新版本 {version}（当前 {CurrentVersion}）", nameof(CheckAsync));
                return (UpdateCheckState.UpdateAvailable, info);
            }
            catch (UpdateOfflineException ex)
            {
                AppLogger.Info($"检查新版本失败（可能未联网）：{ex.Message}", nameof(CheckAsync));
                return (UpdateCheckState.Offline, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Exception("检查新版本失败", ex);
                return (UpdateCheckState.Failed, null);
            }
        }

        /// <summary>
        /// 取最新发布标签：请求 releases/latest 并读取 302 跳转目标。
        /// 该接口不限流，且比 API 轻得多。
        /// </summary>
        static async Task<string?> GetLatestTagAsync(CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, $"{ReleasesBase}/latest");
                req.Headers.UserAgent.ParseAdd(UserAgent);
                using var resp = await TagClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.Found && resp.StatusCode != HttpStatusCode.MovedPermanently)
                {
                    AppLogger.Warning($"获取最新版本失败：HTTP {(int)resp.StatusCode}", nameof(GetLatestTagAsync));
                    return null;
                }
                var loc = resp.Headers.Location;
                if (loc is null) return null;
                var segments = loc.Segments;
                if (segments.Length == 0) return null;
                var last = segments[^1].TrimEnd('/');
                if (last.Length == 0) return null;
                // 必须保留 v 前缀：下载地址、发布页地址、API 的 releases/tags/{tag} 都以它为准，
                // 剥掉会拼出 404 的地址（踩过一次：探测安装包恒失败，只能提示手动下载）
                var tag = NormalizeTag(last);
                AppLogger.Info($"获取最新发布标签：{tag}", nameof(GetLatestTagAsync));
                return tag;
            }
            catch (HttpRequestException ex)
            {
                throw new UpdateOfflineException(ex.Message, ex);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new UpdateOfflineException("连接 GitHub 超时", new TimeoutException());
            }
        }

        /// <summary>
        /// 归一化发布标签：统一带 v 前缀（小写）。
        /// 各处拼 URL 都依赖这个形式，混用会导致地址 404。
        /// </summary>
        static string NormalizeTag(string tag)
        {
            var text = tag.Trim();
            if (text.Length == 0) return text;
            return text.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "v" + text[1..] : "v" + text;
        }

        /// <summary>把发布标签解析成版本号（标签形如 v1.0.9848.14499，也可不带 v）</summary>
        static Version? ParseTagVersion(string tag)
        {
            var text = tag.Trim();
            if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
            return Version.TryParse(text, out var v) ? v : null;
        }

        /// <summary>定位安装包并收集校验和与发布说明</summary>
        internal static async Task<UpdateInfo> ResolveAsync(string tag, Version version, bool selfContained, CancellationToken ct)
        {
            // 统一成带 v 前缀的形式：调用方可能传入不带 v 的标签，拼出的地址会 404
            tag = NormalizeTag(tag);
            var assetName = selfContained ? ScAsset : FdAsset;
            var url = $"{ReleasesBase}/download/{tag}/{assetName}";
            long size = 0;
            string? digest = null;
            var notes = "";
            var apiQueried = false;

            // 先按固定名探测：CI 改造后的新版本都能命中，不依赖 API
            var (exists, probeSize) = await ProbeAssetAsync(url, ct).ConfigureAwait(false);
            if (exists)
            {
                size = probeSize;
            }
            else
            {
                // 旧版本发布用的是含中文的资产名，退回 API 查资产列表
                var api = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
                apiQueried = true;
                notes = api?.Notes ?? "";
                var asset = api is null ? null : PickAsset(api.Assets, selfContained);
                if (asset is null)
                {
                    AppLogger.Warning($"未能定位安装包：{tag}", nameof(ResolveAsync));
                    url = "";
                    assetName = "";
                }
                else
                {
                    url = asset.Url;
                    assetName = asset.Name;
                    size = asset.Size;
                    digest = asset.Digest;
                }
            }

            // 校验和：优先用 API 返回的 digest，否则取同目录下的 SHA256SUMS.txt
            if (digest is null && url.Length > 0)
                digest = await FetchSumAsync(tag, assetName, ct).ConfigureAwait(false);

            // 发布说明：API 取不到就留空，界面改为提示用户查看发布页
            if (notes.Length == 0 && !apiQueried)
            {
                var api2 = await QueryReleaseAsync(tag, ct).ConfigureAwait(false);
                notes = api2?.Notes ?? "";
            }

            return new UpdateInfo
            {
                Tag = tag,
                Version = version,
                AssetUrl = url,
                AssetName = assetName,
                AssetSize = size,
                Sha256 = digest,
                ReleaseUrl = $"{ReleasesBase}/tag/{tag}",
                Notes = notes,
                SelfContained = selfContained,
            };
        }

        /// <summary>探测资产是否存在，并取回文件大小</summary>
        static async Task<(bool Exists, long Size)> ProbeAssetAsync(string url, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                req.Headers.UserAgent.ParseAdd(UserAgent);
                using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    // 记录状态码与地址：地址拼错（如少了 v 前缀）时只有这两条能定位问题
                    AppLogger.Warning($"探测安装包失败：HTTP {(int)resp.StatusCode} {url}", nameof(ProbeAssetAsync));
                    return (false, 0);
                }
                return (true, resp.Content.Headers.ContentLength ?? 0);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warning($"探测安装包失败：{ex.Message} {url}", nameof(ProbeAssetAsync));
                return (false, 0);
            }
        }

        sealed class AssetApi
        {
            public string Name = "";
            public string Url = "";
            public long Size;
            public string? Digest;
        }

        sealed class ReleaseApi
        {
            public List<AssetApi> Assets = new();
            public string Notes = "";
        }

        /// <summary>查询 Release 详情（资产列表 + 发布说明）。失败返回 null，不影响主流程。</summary>
        static async Task<ReleaseApi?> QueryReleaseAsync(string tag, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.github.com/repos/{Owner}/{Repo}/releases/tags/{NormalizeTag(tag)}");
                req.Headers.UserAgent.ParseAdd(UserAgent);
                req.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var resp = await TagClient.SendAsync(req, ct).ConfigureAwait(false);
                // 403 = 触发未认证限流；404 = 标签不存在；都按“没有详情”处理
                if (!resp.IsSuccessStatusCode) return null;
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var obj = JObject.Parse(json);
                var result = new ReleaseApi { Notes = (string?)obj["body"] ?? "" };
                if (obj["assets"] is JArray arr)
                {
                    foreach (var item in arr)
                    {
                        var name = (string?)item["name"];
                        var url = (string?)item["browser_download_url"];
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                        var digest = (string?)item["digest"];
                        // GitHub 现在直接给出 "sha256:xxxx"，省得自己算
                        if (!string.IsNullOrEmpty(digest) &&
                            digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            digest = digest[7..];
                        result.Assets.Add(new AssetApi
                        {
                            Name = name,
                            Url = url,
                            Size = (long?)item["size"] ?? 0,
                            Digest = digest,
                        });
                    }
                }
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warning($"查询 Release 详情失败：{ex.Message}", nameof(QueryReleaseAsync));
                return null;
            }
        }

        /// <summary>从资产列表里挑出对应种类的安装包</summary>
        static AssetApi? PickAsset(List<AssetApi> assets, bool selfContained)
        {
            // 优先固定命名（CI 改造后统一使用）
            var exact = assets.FirstOrDefault(a =>
                a.Name.Equals(selfContained ? ScAsset : FdAsset, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            // 兼容旧命名：xxx-Setup-SelfContained.exe 与 xxx-Setup.exe
            if (selfContained)
                return assets.FirstOrDefault(a =>
                    a.Name.EndsWith("-Setup-SelfContained.exe", StringComparison.OrdinalIgnoreCase));
            return assets.FirstOrDefault(a =>
                a.Name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase) &&
                !a.Name.EndsWith("-Setup-SelfContained.exe", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>从 SHA256SUMS.txt 里取指定文件的校验和</summary>
        static async Task<string?> FetchSumAsync(string tag, string assetName, CancellationToken ct)
        {
            if (assetName.Length == 0) return null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesBase}/download/{tag}/{SumsAsset}");
                req.Headers.UserAgent.ParseAdd(UserAgent);
                using var resp = await DownloadClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    AppLogger.Warning($"获取校验和失败：HTTP {(int)resp.StatusCode} {req.RequestUri}", nameof(FetchSumAsync));
                    return null;
                }
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                foreach (var raw in text.Split('\n'))
                {
                    var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    var name = parts[1].Trim().TrimStart('*');
                    if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                        return parts[0].Trim().ToLowerInvariant();
                }
                return null;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warning($"获取校验和失败：{ex.Message}", nameof(FetchSumAsync));
                return null;
            }
        }

        /// <summary>下载安装包到临时目录，返回本地路径</summary>
        public static async Task<string> DownloadAsync(
            UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
        {
            if (info.AssetUrl.Length == 0) throw new InvalidOperationException("未定位到安装包地址");
            var dir = Path.Combine(Path.GetTempPath(), "Modbus从站模拟器", "update", info.Version.ToString());
            Directory.CreateDirectory(dir);
            var fileName = info.AssetName.Length > 0 ? info.AssetName : "Setup.exe";
            var path = Path.Combine(dir, fileName);

            using var req = new HttpRequestMessage(HttpMethod.Get, info.AssetUrl);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new IOException($"下载失败：HTTP {(int)resp.StatusCode}");

            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(total > 0 ? (double)done / total : 0);
            }
            progress?.Report(1);
            return path;
        }

        /// <summary>校验文件 SHA-256</summary>
        public static bool VerifySha256(string path, string expected)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            var hash = sha.ComputeHash(fs);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            return string.Equals(hex, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFileW(string lpFileName);

        /// <summary>
        /// 去掉下载文件的“来自互联网”标记。
        /// 不去掉的话，运行安装包时 Windows 会弹出 SmartScreen 警告甚至直接拦截。
        /// </summary>
        public static void UnblockFile(string path)
        {
            try
            {
                DeleteFileW(path + ":Zone.Identifier");
            }
            catch (Exception ex)
            {
                AppLogger.Warning($"去除下载标记失败：{ex.Message}", nameof(UnblockFile));
            }
        }

        /// <summary>
        /// 静默启动安装包完成升级。
        /// 安装目录在 Program Files 下，替换文件需要管理员权限，因此会弹一次 UAC 确认。
        /// </summary>
        public static void LaunchInstaller(string installerPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/S",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? "",
            };
            using var process = Process.Start(psi);
            AppLogger.Info($"已启动静默安装：{installerPath}", nameof(LaunchInstaller));
        }
    }
}
