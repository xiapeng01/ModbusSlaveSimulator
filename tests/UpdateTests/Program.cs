using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using 通用模拟器;

namespace UpdateTests;

/// <summary>
/// 自动更新回归测试：覆盖版本检测、发布标签归一化、资产定位、下载校验与去下载标记。
/// UpdateService 是 internal，一律用反射调用。
/// 运行方式：dotnet run --project tests/UpdateTests
/// </summary>
static class Program
{
    static int passed, failed;
    static readonly List<string> failures = new();

    [STAThread]
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 子进程模式：把本程序当作「升级助手」或「占位进程」运行
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "--apply-update":
                    return RunAsHelper(args);
                case "--hold":
                    return RunAsHolder(args);
            }
        }

        try
        {
            await Run("update_check_finds_release", UpdateCheckFindsRelease);
            await Run("update_asset_resolved", UpdateAssetResolved);
            await Run("update_version_compare", UpdateVersionCompare);
            await Run("update_settings_roundtrip", UpdateSettingsRoundTrip);
            await Run("update_tag_normalization", UpdateTagNormalization);
            await Run("update_sums_as_existence_proof", UpdateSumsAsExistenceProof);
            await Run("update_release_notes_source", UpdateReleaseNotesSource);
            await Run("update_variant_switch", UpdateVariantSwitch);
            await Run("update_zip_upgrade_chain", UpdateZipUpgradeChain);
            await Run("update_helper_upgrade_chain", UpdateHelperUpgradeChain);
            await Run("update_asset_selection_is_zip_only", UpdateAssetSelectionIsZipOnly);
            await Run("update_helper_elevation_arg", UpdateHelperElevationArg);
            await Run("update_helper_elevation_startinfo", UpdateHelperElevationStartInfo);
        }
        catch (Exception ex)
        {
            Fail("probe_crashed", ex.ToString());
        }

        Console.WriteLine();
        Console.WriteLine($"通过 {passed} 项，失败 {failed} 项");
        foreach (var f in failures) Console.WriteLine("  FAIL " + f);
        return failed == 0 ? 0 : 1;
    }

    // ---------- 子进程模式 ----------

    /// <summary>
    /// 以升级助手模式运行：调用的是应用里同一份 UpdateHelper 代码，
    /// 验证的是真实的等待/覆盖/退出码逻辑。
    /// </summary>
    static int RunAsHelper(string[] args)
    {
        if (!UpdateHelper.TryGetArgs(args, out var staging, out var target, out var pid,
                out var noLaunch, out var elevated))
        {
            Console.Error.WriteLine("升级助手参数无效");
            return 2;
        }
        return UpdateHelper.Run(staging, target, pid, noLaunch, elevated);
    }

    /// <summary>
    /// 占位进程：锁住指定文件（别人不能写），到期退出。
    /// 用来模拟「主程序仍在运行、文件被占用」的真实情形。
    /// </summary>
    static int RunAsHolder(string[] args)
    {
        if (args.Length < 3) return 2;
        var file = args[1];
        var holdMs = int.TryParse(args[2], out var ms) ? ms : 1000;
        // FileShare.Read：别人可以读，但不能写也不能删——等价于文件被占用
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        Thread.Sleep(holdMs);
        return 0;
    }

    // ---------- 断言辅助 ----------

    static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            passed++;
            Console.WriteLine($"[OK]   {name}");
        }
        catch (Exception ex)
        {
            failed++;
            var msg = $"{name}: {ex.Message}";
            failures.Add(msg);
            Console.WriteLine($"[FAIL] {msg}");
        }
    }

    static void Fail(string name, string reason) => throw new Exception(reason);

    static void Assert(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }

    static void AssertEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}：期望 {expected}，实际 {actual}");
    }

    // ---------- 反射辅助 ----------

    static Type Svc => typeof(NetworkConfigModel).Assembly.GetType("通用模拟器.UpdateService")!;

    static object? GetProp(object? target, string name)
        => target?.GetType().GetProperty(name)!.GetValue(target);

    static object? GetPropOrNull(object? target, string name)
        => target?.GetType().GetProperty(name)!.GetValue(target);

    /// <summary>调用 internal 的静态方法</summary>
    static object? InvokeStatic(string name, params object?[] args)
        => Svc.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, args);

    /// <summary>调用 internal 的静态异步方法并等待完成</summary>
    static async Task<object?> InvokeStaticAsync(string name, params object?[] args)
    {
        var task = (Task)InvokeStatic(name, args)!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    static Version CurrentVersion => (Version)InvokeStatic("get_CurrentVersion")!;

    // ---------- T1 版本检测 ----------

    static async Task UpdateCheckFindsRelease()
    {
        var result = await InvokeStaticAsync("CheckAsync", null, CancellationToken.None);
        var state = result!.GetType().GetField("Item1")!.GetValue(result)!.ToString();
        var info = result.GetType().GetField("Item2")!.GetValue(result);

        Console.WriteLine($"      [诊断] 状态={state}，当前版本={CurrentVersion}");
        if (state == "Offline")
            Fail("update_check_finds_release", "检测到离线：本机应能访问 GitHub");
        Assert(state is "UpdateAvailable" or "UpToDate", $"状态异常：{state}");

        if (state == "UpToDate")
        {
            Console.WriteLine("      [诊断] 本地版本已不低于线上版本（符合预期，跳过资产检查）");
            return;
        }

        Assert(info is not null, "有更新时应返回版本信息");
        var version = (Version)GetPropOrNull(info, "Version")!;
        Assert(version > CurrentVersion, $"线上版本 {version} 应大于本地版本 {CurrentVersion}");
        var tag = (string)GetProp(info, "Tag")!;
        Assert(tag.StartsWith("v") && tag.Length > 1, $"发布标签格式异常：{tag}");
    }

    // ---------- T2 资产定位 ----------

    static async Task UpdateAssetResolved()
    {
        // 走真实链路：自己拿 tag 会绕过“标签是否带 v 前缀”这类拼 URL 的错误，
        // 那样测出来的通过率是假的。这里用 UpdateService 内部取到的 tag 解析资产。
        var latestTag = await GetLatestTagViaService();
        Assert(latestTag is not null, "取不到最新发布标签");
        Console.WriteLine($"      [诊断] 内部标签={latestTag}");

        var versionText = latestTag!.TrimStart('v');
        Assert(Version.TryParse(versionText, out var version), $"无法解析版本号：{latestTag}");

        var info = await InvokeStaticAsync("ResolveAsync", latestTag, version!, false, CancellationToken.None);
        Assert(info is not null, "解析结果为空");

        var url = (string)GetProp(info!, "AssetUrl")!;
        var name = (string)GetProp(info, "AssetName")!;
        var sha = (string?)GetProp(info, "Sha256");
        var size = (long)GetProp(info, "AssetSize")!;
        Console.WriteLine($"      [诊断] 资产={name}，大小={size / 1024.0:0} KB，校验和={sha ?? "(无)"}");
        Console.WriteLine($"      [诊断] 地址={url}");

        Assert(url.Length > 0, "未定位到安装包下载地址");
        Assert(url.Contains(latestTag), $"下载地址应包含发布标签 {latestTag}（实际 {url}）");
        // 自动升级只用便携 ZIP：资产名与部署方式无关，安装态也是同一个便携包
        AssertEqual("Portable-FD.zip", name, "自动升级应定位到便携包");
        Assert(size > 0, "未取到便携包大小");

        // 发布页地址必须带 v 前缀的标签：历史上剥掉 v 后拼出的地址是 404，
        // 用户点「查看完整发布说明」就直接落到 GitHub 404 页面。
        var releaseUrl = (string)GetProp(info!, "ReleaseUrl")!;
        Console.WriteLine($"      [诊断] 发布页={releaseUrl}");
        Assert(releaseUrl.Contains($"/releases/tag/{latestTag}", StringComparison.OrdinalIgnoreCase),
            $"发布页地址必须指向带 v 的发布标签，否则会 404：{releaseUrl}");

        // 校验和必须能对上：没有校验和等于放弃了完整性保护
        Assert(!string.IsNullOrWhiteSpace(sha), "未取到 SHA-256 校验和");

        // 下载后必须能校验通过
        var download = await InvokeStaticAsync("DownloadAsync", info, null, CancellationToken.None);
        var path = (string)download!;
        Assert(File.Exists(path), "安装包未下载到本地");

        var verify = InvokeStatic("VerifySha256", path, sha!) as bool?;
        AssertEqual(true, verify, "下载文件的 SHA-256 校验");

        // 去除「来自互联网」标记：HttpClient 下载通常不会带该标记（浏览器下载才会），
        // 但保留这一步可防止将来改用其它下载方式时被 SmartScreen 拦截
        var hasZone = File.Exists(path + ":Zone.Identifier");
        InvokeStatic("UnblockFile", path);
        var stillZone = File.Exists(path + ":Zone.Identifier");
        Assert(!stillZone, "UnblockFile 后仍存在 Zone.Identifier 标记");
        Console.WriteLine($"      [诊断] 下载时自带 Zone.Identifier：{hasZone}");

        File.Delete(path);
    }

    /// <summary>
    /// 调用 UpdateService 内部取标签的方法（GetLatestTagAsync）。
    /// 这是应用真实使用的取标签路径，能覆盖“标签带不带 v 前缀”这类缺陷。
    /// </summary>
    static async Task<string?> GetLatestTagViaService()
    {
        var result = await InvokeStaticAsync("GetLatestTagAsync", CancellationToken.None);
        return result as string;
    }

    // ---------- T3 版本比较规则 ----------

    static async Task UpdateVersionCompare()
    {
        // 版本号规则：主.次.基准日天数.当日秒/2，必须单调递增
        var today = (int)(DateTime.Now - new DateTime(2000, 1, 1)).TotalDays;
        var v1 = new Version(1, 0, today, 100);
        var v2 = new Version(1, 0, today, 200);
        var v3 = new Version(1, 0, today + 1, 1);
        Assert(v2 > v1, "同一天内秒数递增应视为更新");
        Assert(v3 > v2, "跨天应视为更新");
        Assert(v1 == new Version(1, 0, today, 100), "版本解析应可往返");
        await Task.CompletedTask;
    }

    // ---------- T6 校验和清单作为资产存在性判据 ----------

    static async Task UpdateSumsAsExistenceProof()
    {
        // 清单里列出了资产，就说明资产确实发布过。
        // 这比 HEAD 探测可靠：HEAD 只是一次探测请求，网络抖动就会误判为「不存在」，
        // 进而连带丢失校验和、退化成「请手动下载」。
        var tag = await GetLatestTagViaService();
        Assert(tag is not null, "取不到最新发布标签");

        var sums = await InvokeStaticAsync("FetchSumsAsync", tag, CancellationToken.None);
        if (sums is null)
        {
            Console.WriteLine("      [诊断] 该发布没有校验和清单（旧版本发布），跳过该项");
            return;
        }

        var map = (System.Collections.IDictionary)sums!;
        Console.WriteLine($"      [诊断] 清单条目数={map.Count}");
        Assert(map.Count > 0, "校验和清单为空");

        // 清单里必须含两种安装包，且哈希是 64 位十六进制
        foreach (var name in new[] { "Setup-FD.exe", "Setup-SC.exe" })
        {
            var found = map.Contains(name);
            Console.WriteLine($"      [诊断] 清单含 {name}：{found}");
            Assert(found, $"校验和清单缺少 {name}");
            var hash = map[name] as string;
            Assert(!string.IsNullOrWhiteSpace(hash), $"{name} 的校验和为空");
            AssertEqual(64, hash!.Length, $"{name} 校验和长度");
            Assert(hash.All(c => "0123456789abcdef".Contains(c)), $"{name} 校验和含非十六进制字符");
        }

        // 便携包成对发布：出现一个就必须有另一个，否则用户只能升到一半
        var hasFdZip = map.Contains("Portable-FD.zip");
        var hasScZip = map.Contains("Portable-SC.zip");
        if (hasFdZip || hasScZip)
        {
            Console.WriteLine($"      [诊断] 清单含 Portable-FD.zip：{hasFdZip}，含 Portable-SC.zip：{hasScZip}");
            Assert(hasFdZip && hasScZip, "便携包必须成对发布（FD 与 SC）");
            foreach (var name in new[] { "Portable-FD.zip", "Portable-SC.zip" })
            {
                var hash = map[name] as string;
                Assert(!string.IsNullOrWhiteSpace(hash), $"{name} 的校验和为空");
                AssertEqual(64, hash!.Length, $"{name} 校验和长度");
            }
        }
    }

    // ---------- T7 发布说明来源 ----------

    static async Task UpdateReleaseNotesSource()
    {
        // 发布说明应能取到：优先走 releases.atom（不受 API 配额限制），
        // 取不到再退回 API。两条路都拿不到才算失败。
        var tag = await GetLatestTagViaService();
        Assert(tag is not null, "取不到最新发布标签");

        var notes = (await InvokeStaticAsync("FetchNotesFromAtomAsync", tag, CancellationToken.None)) as string ?? "";
        Console.WriteLine($"      [诊断] atom 发布说明长度={notes.Length}");
        if (notes.Length > 0)
        {
            // 说明里不该残留 HTML 标签
            Assert(!notes.Contains('<'), "发布说明中残留 HTML 标签");
            return;
        }

        // atom 没取到：确认 API 这条备选路径可用即可
        var api = await InvokeStaticAsync("QueryReleaseAsync", tag, CancellationToken.None);
        Assert(api is not null, "atom 与 API 都取不到发布详情");
    }

    // ---------- T8 安装包类型切换 ----------

    static async Task UpdateVariantSwitch()
    {
        // 切换安装包类型（不含运行时 / 自带运行时）应换到对应资产，
        // 且不丢发布说明
        var tag = await GetLatestTagViaService();
        Assert(tag is not null, "取不到最新发布标签");
        var versionText = tag!.TrimStart('v');
        Assert(Version.TryParse(versionText, out var version), $"无法解析版本号：{tag}");

        var fd = await InvokeStaticAsync("ResolveAsync", tag, version!, false, CancellationToken.None);
        Assert(fd is not null, "解析 FD 失败");
        var fdName = (string)GetProp(fd!, "AssetName")!;
        // 自动升级统一用便携包，与安装态/便携态无关
        AssertEqual("Portable-FD.zip", fdName, "FD 便携包名");

        // 用解析结果切到 SC：只换资产信息，发布说明应保留
        var sc = await InvokeStaticAsync("ResolveVariantAsync", fd!, true, CancellationToken.None);
        Assert(sc is not null, "切换 SC 失败");
        var scName = (string)GetProp(sc!, "AssetName")!;
        AssertEqual("Portable-SC.zip", scName, "SC 便携包名");
        var scUrl = (string)GetProp(sc!, "AssetUrl")!;
        Assert(scUrl.Contains("Portable-SC.zip", StringComparison.OrdinalIgnoreCase),
            $"SC 下载地址异常：{scUrl}");

        var fdNotes = (string)GetProp(fd!, "Notes")!;
        var scNotes = (string)GetProp(sc!, "Notes")!;
        AssertEqual(fdNotes, scNotes, "切换类型后发布说明应保持不变");
    }

    // ---------- T9 便携 ZIP 升级链路 ----------

    static async Task UpdateZipUpgradeChain()
    {
        // 便携部署靠「解压 → 覆盖程序目录」完成升级，全程不需要管理员权限。
        // 这是决定 ZIP 方案可用性的关键环节，必须真实跑一遍（含 Zip Slip 防护）。
        var exit = await ZipProbe.Run();
        if (exit != 0) Fail("update_zip_upgrade_chain", "便携 ZIP 升级链路验证失败");
    }

    // ---------- T10 升级助手端到端 ----------

    static async Task UpdateHelperUpgradeChain()
    {
        // 覆盖正在运行的程序目录必须靠「退出后由助手接管」来实现。
        // 这里真实启动一次助手进程，验证等待、重试、覆盖、退出码。
        var exit = await HelperProbe.Run();
        if (exit != 0) Fail("update_helper_upgrade_chain", "升级助手端到端验证失败");
    }

    // ---------- T11 自动升级只用 ZIP ----------

    static async Task UpdateAssetSelectionIsZipOnly()
    {
        // 自动升级只使用 ZIP：候选列表里不能出现任何安装包。
        // 否则某次发布缺 ZIP 时就会静默下载安装包并走 NSIS，违背需求。
        var fdNames = ((System.Collections.IEnumerable)InvokeStatic("AssetCandidates", false)!)
            .Cast<string>().ToList();
        Console.WriteLine($"      [诊断] FD 候选资产：{string.Join(", ", fdNames)}");
        AssertEqual(2, fdNames.Count, "候选资产数量");
        AssertEqual("Portable-FD.zip", fdNames[0], "FD 首选资产");
        Assert(fdNames.All(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)),
            "候选资产必须全是 ZIP");
        Assert(fdNames.All(n => n.StartsWith("Portable-", StringComparison.OrdinalIgnoreCase)),
            "候选资产必须是便携包");

        var scNames = ((System.Collections.IEnumerable)InvokeStatic("AssetCandidates", true)!)
            .Cast<string>().ToList();
        AssertEqual("Portable-SC.zip", scNames[0], "SC 首选资产");
        Assert(scNames.All(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)),
            "SC 候选资产必须全是 ZIP");

        // 安装态也必须解析到 ZIP：部署方式只决定覆盖时是否提权，不决定资产
        var current = Svc.GetProperty("CurrentUpgradeMethod")!.GetValue(null);
        Console.WriteLine($"      [诊断] 当前部署方式={current}");

        var tag = await GetLatestTagViaService();
        Assert(tag is not null, "取不到最新发布标签");
        var versionText = tag!.TrimStart('v');
        Assert(Version.TryParse(versionText, out var version), $"无法解析版本号：{tag}");
        var info = await InvokeStaticAsync("ResolveAsync", tag, version!, false, CancellationToken.None);
        Assert(info is not null, "解析结果为空");
        var name = (string)GetProp(info!, "AssetName")!;
        Console.WriteLine($"      [诊断] 当前环境解析到的资产={name}");
        Assert(name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
            $"自动升级应解析到便携包，实际是 {name}");
    }

    // ---------- T12 提权参数解析 ----------

    static async Task UpdateHelperElevationArg()
    {
        // 安装态助手带 --elevated 启动；解析不出来就会以普通权限
        // 去覆盖 Program Files，必然失败。
        var staging = Path.Combine(Path.GetTempPath(), "elevarg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            var args = new[] { "--apply-update", staging, "C:\\target", "1234", "--elevated" };
            var ok = UpdateHelper.TryGetArgs(args, out var gotStaging, out var target,
                out var pid, out var noLaunch, out var elevated);
            Assert(ok, "助手参数解析失败");
            Assert(elevated, "提权标记未被识别");
            AssertEqual(1234, pid, "主进程号");
            Assert(!noLaunch, "不应误判为只覆盖不启动");
            AssertEqual(staging, gotStaging, "暂存目录");
            AssertEqual("C:\\target", target, "目标目录");
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- T13 安装态助手必须提权、便携态不得提权 ----------

    static async Task UpdateHelperElevationStartInfo()
    {
        // 不用真的弹 UAC：检查助手的启动参数即可确定安装态会提权。
        var root = Path.Combine(Path.GetTempPath(), "elevpsi-" + Guid.NewGuid().ToString("N")[..8]);
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllText(Path.Combine(staging, "通用模拟器.exe"), "placeholder");
            var target = Path.Combine(root, "target");

            var installed = (System.Diagnostics.ProcessStartInfo)InvokeStatic(
                "BuildHelperStartInfo", staging, target, true)!;
            AssertEqual("runas", installed.Verb, "安装态助手必须请求提权");
            Assert(installed.UseShellExecute, "runas 必须走 ShellExecute");
            Assert(installed.Arguments.Contains(UpdateHelper.ElevatedArg),
                "提权标记必须传给助手，助手才知道要降权启动新版本");
            Console.WriteLine($"      [诊断] 安装态助手：Verb={installed.Verb}，UseShellExecute={installed.UseShellExecute}");
            Console.WriteLine($"      [诊断] 安装态助手参数：{installed.Arguments}");

            var portable = (System.Diagnostics.ProcessStartInfo)InvokeStatic(
                "BuildHelperStartInfo", staging, target, false)!;
            Assert(string.IsNullOrEmpty(portable.Verb), "便携态助手不应提权");
            Assert(!portable.UseShellExecute, "便携态无需 ShellExecute");
            Assert(!portable.Arguments.Contains(UpdateHelper.ElevatedArg), "便携态不应传提权标记");
            Console.WriteLine($"      [诊断] 便携态助手：Verb='{portable.Verb}'，UseShellExecute={portable.UseShellExecute}");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        await Task.CompletedTask;
    }

    // ---------- T5 发布标签归一化 ----------
    static async Task UpdateTagNormalization()
    {
        // 标签必须统一成带 v 的形式：下载地址、发布页、API 的 releases/tags/{tag} 都依赖它，
        // 历史上曾因剥掉 v 前缀导致拼出 404 地址、探测安装包恒失败
        var normalize = Svc.GetMethod("NormalizeTag", BindingFlags.NonPublic | BindingFlags.Static)!;
        var v1 = (string)normalize.Invoke(null, new object[] { "v1.0.9848.15564" })!;
        var v2 = (string)normalize.Invoke(null, new object[] { "1.0.9848.15564" })!;
        var v3 = (string)normalize.Invoke(null, new object[] { "V1.0.9848.15564" })!;
        AssertEqual("v1.0.9848.15564", v1, "带 v 的标签应保持不变");
        AssertEqual("v1.0.9848.15564", v2, "不带 v 的标签应补上 v");
        AssertEqual("v1.0.9848.15564", v3, "大写 V 应规范为小写 v");

        // 版本解析对两种形式都要成立
        var parse = Svc.GetMethod("ParseTagVersion", BindingFlags.NonPublic | BindingFlags.Static)!;
        var p1 = (Version?)parse.Invoke(null, new object[] { "v1.0.9848.15564" });
        var p2 = (Version?)parse.Invoke(null, new object[] { "1.0.9848.15564" });
        Assert(p1 is not null && p2 is not null, "版本解析失败");
        AssertEqual(p1!, p2!, "带不带 v 的标签应解析出同一版本号");

        // 拼出的下载地址必须是真实可访问的（HEAD 有响应即可）
        var url = $"https://github.com/xiapeng01/ModbusSlaveSimulator/releases/download/{v2}/Setup-FD.exe";
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        using var req = new HttpRequestMessage(HttpMethod.Head, url);
        req.Headers.UserAgent.ParseAdd("probe");
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        Console.WriteLine($"      [诊断] 下载地址探测：HTTP {(int)resp.StatusCode}");
        Assert(resp.IsSuccessStatusCode, $"按归一化标签拼出的下载地址不可用：HTTP {(int)resp.StatusCode}");
    }

    // ---------- T4 更新设置持久化 ----------

    static async Task UpdateSettingsRoundTrip()
    {
        var type = typeof(NetworkConfigModel).Assembly.GetType("通用模拟器.UpdateSettings")!;
        var settings = Activator.CreateInstance(type)!;
        type.GetProperty("AutoCheck")!.SetValue(settings, false);
        type.GetProperty("SkippedVersion")!.SetValue(settings, "1.0.9999.1");
        type.GetMethod("Save")!.Invoke(settings, null);

        var loaded = type.GetMethod("Load")!.Invoke(null, null)!;
        AssertEqual(false, (bool)type.GetProperty("AutoCheck")!.GetValue(loaded)!, "自动检查开关");
        AssertEqual("1.0.9999.1", (string?)type.GetProperty("SkippedVersion")!.GetValue(loaded), "跳过版本");

        // 复原，避免污染真实设置
        type.GetProperty("AutoCheck")!.SetValue(loaded, true);
        type.GetProperty("SkippedVersion")!.SetValue(loaded, null);
        type.GetMethod("Save")!.Invoke(loaded, null);
        await Task.CompletedTask;
    }
}
