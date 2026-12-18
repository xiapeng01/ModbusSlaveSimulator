using System.IO;
using Newtonsoft.Json;

namespace 通用模拟器
{
    /// <summary>MCP 传输方式。HTTP 为默认；stdio 供命令行客户端把程序作为子进程启动。</summary>
    public enum McpTransport { Http, Stdio }

    /// <summary>访问级别：只读 / 读写（运行中写自动禁用）/ 完全（含运行中写，需显式开启）。</summary>
    public enum McpAccessLevel { ReadOnly, ReadWrite, Full }

    /// <summary>工具分组，与设置窗口的勾选一一对应。</summary>
    [Flags]
    public enum McpToolGroups
    {
        None = 0,
        Read = 1,           // 网络/站点/规则读取、状态、日志读取、配置导出
        ConfigWrite = 2,    // 网络/站点/规则增删改、导入导出、参数名
        RuntimeControl = 4, // 启动/停止
        RegisterWrite = 8,  // 寄存器手动写入
        Log = 16,           // 日志读取/清空
        All = Read | ConfigWrite | RuntimeControl | RegisterWrite | Log
    }

    /// <summary>
    /// MCP Server 的持久化设置。单独存 McpSettings.json，不进 ParameterFile，
    /// 以免导出 .lsts 时把端口/令牌等一起带出去。
    /// </summary>
    public class McpSettings
    {
        public bool Enabled { get; set; }
        public McpTransport Transport { get; set; } = McpTransport.Http;

        /// <summary>HTTP 监听地址：127.0.0.1（仅本机）/ localhost / 0.0.0.0（所有网卡，需谨慎）。</summary>
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 3000;
        public string Path { get; set; } = "/mcp";

        /// <summary>可选访问令牌；非空时客户端需带 Authorization: Bearer &lt;token&gt;。</summary>
        public string Token { get; set; } = "";

        public McpAccessLevel AccessLevel { get; set; } = McpAccessLevel.ReadWrite;
        public McpToolGroups ToolGroups { get; set; } = McpToolGroups.All;

        public McpSettings Clone() => (McpSettings)MemberwiseClone();

        public string Endpoint
        {
            get
            {
                var path = string.IsNullOrWhiteSpace(Path) ? "/mcp" : Path.Trim();
                if (!path.StartsWith("/")) path = "/" + path;
                if (!path.EndsWith("/")) path += "/";
                return $"http://{Host}:{Port}{path}";
            }
        }

        static readonly string SettingsDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Modbus从站模拟器");
        static readonly string SettingsFilePath = System.IO.Path.Combine(SettingsDir, "McpSettings.json");
        static readonly string LegacySettingsFilePath = System.IO.Path.Combine(AppContext.BaseDirectory, "McpSettings.json");

        public static McpSettings Load()
        {
            try
            {
                // 旧版本放在程序目录的设置迁移到统一目录，避免升级后“设置丢失”
                if (!File.Exists(SettingsFilePath) && File.Exists(LegacySettingsFilePath))
                {
                    Directory.CreateDirectory(SettingsDir);
                    File.Copy(LegacySettingsFilePath, SettingsFilePath, overwrite: true);
                }
                if (!File.Exists(SettingsFilePath)) return new McpSettings();
                var settings = JsonConvert.DeserializeObject<McpSettings>(File.ReadAllText(SettingsFilePath));
                return settings ?? new McpSettings();
            }
            catch (Exception ex)
            {
                // 设置损坏时不能直接丢：先备份再回退默认值，否则下一次保存会覆盖用户原有设置
                AppLogger.Exception("加载 MCP 设置失败", ex);
                try
                {
                    if (File.Exists(SettingsFilePath))
                    {
                        var backup = System.IO.Path.Combine(SettingsDir,
                            $"McpSettings.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                        File.Copy(SettingsFilePath, backup, overwrite: true);
                        AppLogger.Warning($"原 MCP 设置已备份到：{backup}", nameof(Load));
                    }
                }
                catch (Exception backupEx)
                {
                    AppLogger.Exception("备份损坏的 MCP 设置失败", backupEx, nameof(Load));
                }
                return new McpSettings();
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(SettingsDir);
            AtomicFile.WriteAllText(SettingsFilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
        }
    }
}
