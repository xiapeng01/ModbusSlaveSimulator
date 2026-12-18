using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using STJ = System.Text.Json.JsonSerializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace 通用模拟器
{
    /// <summary>
    /// MCP Server：用 Core 包的 StreamableHttpServerTransport + HttpListener 自托管，
    /// 不引入 ASP.NET Core，避免给 framework-dependent 发布增加运行时依赖。
    /// 所有对应用对象的访问都切回 UI 线程；工具按分组与访问级别授权，运行中禁止改配置。
    /// </summary>
    public sealed class McpService : IDisposable
    {
        readonly MainWindowViewModel vm;
        readonly System.Windows.Threading.Dispatcher uiDispatcher;
        readonly ILoggerFactory logger = NullLoggerFactory.Instance;
        CancellationTokenSource? cts;
        HttpListener? listener;
        Task? serverTask;
        Task? httpTask;
        volatile bool running;
        string lastError = "";

        public bool IsRunning => running;
        public string LastError => lastError;
        public string Endpoint => Settings.Endpoint;

        McpSettings settings = new();
        public McpSettings Settings => settings;

        public McpService(MainWindowViewModel viewModel)
        {
            vm = viewModel;
            uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        }

        public void Start(McpSettings newSettings)
        {
            if (running) return;
            settings = newSettings.Clone();
            ValidateSettings(settings);

            cts = new CancellationTokenSource();
            var token = cts.Token;

            if (settings.Transport == McpTransport.Stdio)
            {
                // stdio：由客户端把本程序作为子进程启动，stdin/stdout 通信
                var stdioOptions = CreateOptions();
                var transport = new StdioServerTransport(stdioOptions, logger);
                var server = McpServer.Create(transport, stdioOptions, logger);
                serverTask = Task.Run(async () =>
                {
                    try { await server.RunAsync(token); }
                    catch (Exception ex) { Fail("MCP stdio 服务异常", ex); }
                });
                running = true;
                AppLogger.Info($"MCP Server 已启动（stdio，级别 {settings.AccessLevel}）", nameof(Start));
                return;
            }

            // HttpListener 前缀必须以 / 结尾
            var prefix = settings.Endpoint;
            listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            try { listener.Start(); }
            catch (Exception ex)
            {
                listener = null;
                cts.Dispose();
                cts = null;
                throw new InvalidOperationException(
                    $"无法监听 {prefix}：{ex.Message}。若改监听所有网卡，请以管理员身份运行或配置 URL ACL。", ex);
            }

            var httpTransport = new StreamableHttpServerTransport(logger) { Stateless = true };
            var httpServer = McpServer.Create(httpTransport, CreateOptions(), logger);

            serverTask = Task.Run(async () =>
            {
                try { await httpServer.RunAsync(token); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Fail("MCP 服务异常", ex); }
            });

            httpTask = Task.Run(async () => await HttpLoopAsync(httpTransport, token));
            running = true;
            lastError = "";
            AppLogger.Info($"MCP Server 已启动：{prefix}（级别 {settings.AccessLevel}）", nameof(Start));
        }

        public void Stop()
        {
            if (!running && cts is null) return;
            running = false;
            cts?.Cancel();
            try { listener?.Stop(); listener?.Close(); } catch { }
            try { httpTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { serverTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts?.Dispose();
            cts = null;
            listener = null;
            httpTask = null;
            serverTask = null;
            AppLogger.Info("MCP Server 已停止", nameof(Stop));
        }

        void Fail(string message, Exception ex)
        {
            lastError = $"{message}：{ex.Message}";
            running = false;
            AppLogger.Exception(message, ex, nameof(McpService));
        }

        static void ValidateSettings(McpSettings s)
        {
            if (s.Port < 1 || s.Port > 65535) throw new ArgumentOutOfRangeException(nameof(s.Port), "端口须在 1~65535 之间");
            if (string.IsNullOrWhiteSpace(s.Host)) throw new ArgumentException("监听地址不能为空");
        }

        async Task HttpLoopAsync(StreamableHttpServerTransport transport, CancellationToken token)
        {
            while (!token.IsCancellationRequested && listener is not null)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                if (!Authorized(ctx.Request))
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Close();
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (ctx.Request.HttpMethod == "GET")
                        {
                            // Stateless 模式不支持 GET SSE
                            ctx.Response.StatusCode = 405;
                            ctx.Response.Close();
                            return;
                        }
                        if (ctx.Request.HttpMethod == "DELETE")
                        {
                            ctx.Response.StatusCode = 204;
                            ctx.Response.Close();
                            return;
                        }
                        string body;
                        using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                            body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        var message = STJ.Deserialize<JsonRpcMessage>(body, McpJsonUtilities.ProtocolOptions);
                        if (message is null)
                        {
                            ctx.Response.StatusCode = 400;
                            ctx.Response.Close();
                            return;
                        }
                        bool wrote = await transport.HandlePostRequestAsync(
                            message,
                            ctx.Response.OutputStream,
                            onResponseStarting: first =>
                            {
                                ctx.Response.ContentType = first is JsonRpcResponse ? "application/json" : "text/event-stream";
                                return ValueTask.CompletedTask;
                            },
                            cancellationToken: token).ConfigureAwait(false);
                        if (!wrote) ctx.Response.StatusCode = 202; // 无应答的通知
                        ctx.Response.Close();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warning($"处理 MCP HTTP 请求失败：{ex.Message}", nameof(HttpLoopAsync));
                        try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                    }
                }, token);
            }
        }

        bool Authorized(HttpListenerRequest request)
        {
            if (string.IsNullOrWhiteSpace(settings.Token)) return true;
            var header = request.Headers["Authorization"];
            return header is not null &&
                   header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(header[7..].Trim(), settings.Token, StringComparison.Ordinal);
        }

        McpServerOptions CreateOptions() => new()
        {
            ServerInfo = new Implementation { Name = "通用模拟器 MCP Server", Version = "1.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                {
                    Tools = McpToolRegistry.All.Where(t => IsToolVisible(t.Group)).Select(t => t.ToProtocolTool()).ToList()
                }),
                CallToolHandler = (ctx, ct) => DispatchAsync(ctx.Params, ct)
            }
        };

        bool IsToolVisible(McpToolGroups group)
        {
            if (!settings.ToolGroups.HasFlag(group)) return false;
            return settings.AccessLevel switch
            {
                McpAccessLevel.ReadOnly => group is McpToolGroups.Read or McpToolGroups.Log,
                _ => true
            };
        }

        async ValueTask<CallToolResult> DispatchAsync(CallToolRequestParams? request, CancellationToken ct)
        {
            if (request is null) return Error("缺少请求参数");
            var tool = McpToolRegistry.All.FirstOrDefault(t => t.Name == request.Name);
            if (tool is null) return Error($"未知工具：{request.Name}");
            if (!settings.ToolGroups.HasFlag(tool.Group)) return Error($"工具「{tool.Name}」所属分组未启用");
            if (settings.AccessLevel == McpAccessLevel.ReadOnly && tool.Group != McpToolGroups.Read && tool.Group != McpToolGroups.Log)
                return Error("当前访问级别为只读，写操作不可用");

            // 运行中禁止改配置（完全级别除外，但仍需谨慎）
            if (tool.Group == McpToolGroups.ConfigWrite && vm.IsRunning && settings.AccessLevel != McpAccessLevel.Full)
                return Error("运行中禁止修改配置，请先停止");

            var args = request.Arguments is null ? new JsonElement() :
                STJ.Deserialize<JsonElement>(STJ.Serialize(request.Arguments, McpJsonUtilities.ProtocolOptions));

            try
            {
                // 所有应用操作切回 UI 线程执行，避免与后台/UI 集合竞争
                var json = await uiDispatcher.InvokeAsync(() => tool.Execute(vm, args)).Task.ConfigureAwait(false);
                return Ok(json);
            }
            catch (Exception ex)
            {
                AppLogger.Exception($"MCP 工具 {tool.Name} 执行失败", ex, nameof(DispatchAsync));
                return Error($"{tool.Name} 执行失败：{ex.Message}");
            }
        }

        static CallToolResult Ok(string json) => new()
        {
            Content = new List<ContentBlock> { new TextContentBlock { Text = json } }
        };

        static CallToolResult Error(string message) => new()
        {
            IsError = true,
            Content = new List<ContentBlock> { new TextContentBlock { Text = message } }
        };

        public void Dispose()
        {
            Stop();
            cts?.Dispose();
        }
    }
}
