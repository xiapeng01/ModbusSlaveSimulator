using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using 通用模拟器;

namespace UpdateTests;

/// <summary>
/// 便携 ZIP 升级链路的本地验证（不依赖网络）：
/// 解压 → 覆盖程序目录 → 校验结果。
/// 这些步骤决定「便携部署能否免 UAC 完成升级」，必须真实跑一遍。
/// </summary>
static class ZipProbe
{
    public static async Task<int> Run()
    {
        var svc = typeof(NetworkConfigModel).Assembly.GetType("通用模拟器.UpdateService")!;
        var extract = svc.GetMethod("ExtractZip", BindingFlags.Public | BindingFlags.Static)!;
        var copyOver = svc.GetMethod("CopyOverDirectory", BindingFlags.Public | BindingFlags.Static)!;

        var root = Path.Combine(Path.GetTempPath(), "ziptest-" + Guid.NewGuid().ToString("N")[..8]);
        var staging = Path.Combine(root, "staging");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(Path.Combine(staging, "sub"));

        // 构造一个带中文名的 ZIP（与 CI 的打包方式一致）
        File.WriteAllText(Path.Combine(staging, "通用模拟器.exe"), "NEW-EXE");
        File.WriteAllText(Path.Combine(staging, "app.dll"), "NEW-DLL");
        File.WriteAllText(Path.Combine(staging, "sub", "deep.txt"), "NEW-DEEP");
        var zipPath = Path.Combine(root, "Portable-FD.zip");
        ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);

        // 目标目录里放旧文件（含一个待删除的陈旧文件）
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "通用模拟器.exe"), "OLD-EXE");
        File.WriteAllText(Path.Combine(target, "app.dll"), "OLD-DLL");
        File.WriteAllText(Path.Combine(target, "stale.dll"), "STALE");

        // 解压到另一个目录（模拟“解压到暂存目录”）
        var extracted = Path.Combine(root, "extracted");
        extract.Invoke(null, new object[] { zipPath, extracted });

        var ok = true;
        void Check(string what, bool cond)
        {
            Console.WriteLine($"{(cond ? "[OK]  " : "[FAIL]")} {what}");
            if (!cond) ok = false;
        }

        Check("解压后中文名文件存在", File.Exists(Path.Combine(extracted, "通用模拟器.exe")));
        Check("解压后子目录文件存在", File.Exists(Path.Combine(extracted, "sub", "deep.txt")));
        Check("解压内容正确",
            File.Exists(Path.Combine(extracted, "通用模拟器.exe")) &&
            File.ReadAllText(Path.Combine(extracted, "通用模拟器.exe")) == "NEW-EXE");

        // 覆盖目标目录
        var count = (int)copyOver.Invoke(null, new object[] { extracted, target })!;
        Console.WriteLine($"      [诊断] 覆盖文件数={count}");
        Check("覆盖后 exe 是新版本", File.ReadAllText(Path.Combine(target, "通用模拟器.exe")) == "NEW-EXE");
        Check("覆盖后 dll 是新版本", File.ReadAllText(Path.Combine(target, "app.dll")) == "NEW-DLL");
        Check("覆盖后子目录文件已写入", File.Exists(Path.Combine(target, "sub", "deep.txt")));

        // Zip Slip 防护：条目名带 .. 的不能写到目标目录外
        var evil = Path.Combine(root, "evil.zip");
        using (var fs = new FileStream(evil, FileMode.Create))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("../escaped.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("PWNED");
        }
        var outside = Path.Combine(root, "escaped.txt");
        var blocked = false;
        try { extract.Invoke(null, new object[] { evil, Path.Combine(root, "evilout") }); }
        catch (TargetInvocationException ex) { blocked = ex.InnerException is IOException; }
        Check("拒绝写出目标目录之外的路径（Zip Slip）", blocked && !File.Exists(outside));

        // 清理
        try { Directory.Delete(root, true); } catch { }

        return ok ? 0 : 1;
    }
}
