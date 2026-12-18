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
    static async Task<int> Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            await Run("update_check_finds_release", UpdateCheckFindsRelease);
            await Run("update_asset_resolved", UpdateAssetResolved);
            await Run("update_version_compare", UpdateVersionCompare);
            await Run("update_settings_roundtrip", UpdateSettingsRoundTrip);
            await Run("update_tag_normalization", UpdateTagNormalization);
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
        Assert(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), $"资产名异常：{name}");
        Assert(size > 0, "未取到安装包大小");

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
