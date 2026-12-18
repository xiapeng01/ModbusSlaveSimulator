using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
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
        // 工具执行串行化 + 低优先级：避免大量 MCP 请求把 UI 调度队列塞满导致界面卡顿
        readonly SemaphoreSlim toolGate = new(1, 1);
        readonly object lifecycleLock = new(); // Start/Stop/Fail 互斥，避免并发改生命周期字段
        CancellationTokenSource? cts;
        HttpListener? listener;
        Task? serverTask;
        Task? httpTask;
        volatile bool running;
        string lastError = "";

        public bool IsRunning => running;
        public string LastError => lastError;
        public string Endpoint => Settings.Endpoint;

        /// <summary>
        /// 服务状态变化（启动 / 停止 / 异常退出）时触发。
        /// 异常退出发生在后台线程，不触发的话状态栏会一直显示“运行中”。
        /// </summary>
        public event EventHandler? StateChanged;

        McpSettings settings = new();
        public McpSettings Settings => settings;

        public McpService(MainWindowViewModel viewModel)
        {
            vm = viewModel;
            uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        }

        public void Start(McpSettings newSettings)
        {
            lock (lifecycleLock) StartCore(newSettings);
        }

        /// <summary>必须在 lifecycleLock 内调用。</summary>
        void StartCore(McpSettings newSettings)
        {
            if (running) return;
            // 上次异常退出可能残留监听/令牌；先完整清理，避免占着端口无法重启
            if (cts is not null || listener is not null) StopCore();
            // 先校验再替换：校验失败时保持原有设置不变
            ValidateSettings(newSettings);
            settings = newSettings.Clone();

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
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            // HttpListener 前缀必须以 / 结尾
            var prefix = settings.Endpoint;
            var newListener = new HttpListener();
            try
            {
                // 前缀格式非法（如 Host 里带了端口）会在 Add 时抛异常，必须一并纳入清理
                newListener.Prefixes.Add(prefix);
                newListener.Start();
            }
            catch (Exception ex)
            {
                try { newListener.Close(); } catch { }
                listener = null;
                cts.Dispose();
                cts = null;
                throw new InvalidOperationException(
                    $"无法监听 {prefix}：{ex.Message}。若改监听所有网卡，请以管理员身份运行或配置 URL ACL。", ex);
            }
            listener = newListener;

            var httpTransport = new StreamableHttpServerTransport(logger) { Stateless = true };
            var httpServer = McpServer.Create(httpTransport, CreateOptions(), logger);

            serverTask = Task.Run(async () =>
            {
                try { await httpServer.RunAsync(token); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Fail("MCP 服务异常", ex); }
            });

            var activeListener = listener;
            httpTask = Task.Run(async () => await HttpLoopAsync(activeListener, httpTransport, token));
            running = true;
            lastError = "";
            AppLogger.Info($"MCP Server 已启动：{prefix}（级别 {settings.AccessLevel}）", nameof(Start));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Stop()
        {
            lock (lifecycleLock) StopCore();
        }

        /// <summary>必须在 lifecycleLock 内调用：非阻塞清理监听/令牌/任务。</summary>
        void StopCore()
        {
            if (!running && cts is null && listener is null) return;
            running = false;
            // 只做非阻塞的取消与关闭；不在调用线程（可能是 UI 线程）上 Wait 后台任务，
            // 否则等待超时（最多 4 秒）会直接表现为界面卡顿。
            var source = cts;
            var oldHttp = httpTask;
            var oldServer = serverTask;
            source?.Cancel();
            try { listener?.Stop(); listener?.Close(); } catch { }

            // 后台任务在取消后自行退出，随后在线程池上回收资源（含 CTS），UI 不等待。
            if (source is not null || oldHttp is not null || oldServer is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (oldHttp is not null) await oldHttp.ConfigureAwait(false);
                    }
                    catch { }
                    try
                    {
                        if (oldServer is not null) await oldServer.ConfigureAwait(false);
                    }
                    catch { }
                    try { source?.Dispose(); } catch { }
                });
            }
            cts = null;
            listener = null;
            httpTask = null;
            serverTask = null;
            AppLogger.Info("MCP Server 已停止", nameof(Stop));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        void Fail(string message, Exception ex)
        {
            lastError = $"{message}：{ex.Message}";
            AppLogger.Exception(message, ex, nameof(McpService));
            // 异常后完整清理，否则 running=false 但监听/令牌仍在，导致无法重启且端口泄漏
            lock (lifecycleLock) StopCore();
        }

        static void ValidateSettings(McpSettings s)
        {
            if (s.Port < 1 || s.Port > 65535) throw new ArgumentOutOfRangeException(nameof(s.Port), "端口须在 1~65535 之间");
            if (string.IsNullOrWhiteSpace(s.Host)) throw new ArgumentException("监听地址不能为空");
        }

        async Task HttpLoopAsync(HttpListener activeListener, StreamableHttpServerTransport transport, CancellationToken token)
        {
            while (!token.IsCancellationRequested && activeListener is not null)
            {
                HttpListenerContext ctx;
                try { ctx = await activeListener.GetContextAsync().ConfigureAwait(false); }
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
                    Tools = McpToolRegistry.All.Where(t => IsToolVisible(t)).Select(t => t.ToProtocolTool()).ToList()
                }),
                CallToolHandler = (ctx, ct) => DispatchAsync(ctx.Params, ct)
            }
        };

        bool IsToolVisible(McpTool tool)
        {
            if (!settings.ToolGroups.HasFlag(tool.Group)) return false;
            if (settings.AccessLevel != McpAccessLevel.ReadOnly) return true;
            // 只读级别：只有真正无副作用的工具可用（clear_logs 会清空界面日志）
            return tool.ReadOnly;
        }

        async ValueTask<CallToolResult> DispatchAsync(CallToolRequestParams? request, CancellationToken ct)
        {
            if (request is null) return Error("缺少请求参数");
            var tool = McpToolRegistry.All.FirstOrDefault(t => t.Name == request.Name);
            if (tool is null) return Error($"未知工具：{request.Name}");
            if (!settings.ToolGroups.HasFlag(tool.Group)) return Error($"工具「{tool.Name}」所属分组未启用");
            if (settings.AccessLevel == McpAccessLevel.ReadOnly && !tool.ReadOnly)
                return Error("当前访问级别为只读，写操作不可用");

            // 运行中禁止改配置：配置里的站点/规则集合正被后台 DoWork 遍历并持有从站引用，
            // 此时增删改会导致“集合已修改”异常或写入已释放的从站
            // （save_config 只写盘，不触碰运行期集合，单独放行）
            if (tool.Group == McpToolGroups.ConfigWrite && vm.IsRunning && !tool.AllowWhileRunning)
                return Error("运行中禁止修改配置，请先调用 stop_all 停止所有网络");

            var args = request.Arguments is null ? new JsonElement() :
                STJ.Deserialize<JsonElement>(STJ.Serialize(request.Arguments, McpJsonUtilities.ProtocolOptions));

            // 工具在 UI 线程上串行、低优先级执行：既不并发竞争集合，也不抢占界面输入/渲染。
            // 大量 MCP 请求只会排队，不会把高优先级的 UI 操作挤出调度队列造成卡顿。
            await toolGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string json;
                if (tool.ExecuteAsync is not null)
                {
                    // 异步工具：在 UI 线程启动，等待其 Task 完成后再取结果（如 stop_all 等网络退出）
                    var pending = await uiDispatcher.InvokeAsync(
                        () => tool.ExecuteAsync(vm, args), DispatcherPriority.Background).Task.ConfigureAwait(false);
                    json = await pending.ConfigureAwait(false);
                }
                else
                {
                    json = await uiDispatcher.InvokeAsync(
                        () =>
                        {
                            // 在 UI 线程上、真正执行前再检查一次：
                            // 前面的检查发生在等待 toolGate 之前，期间用户可能已经启动了网络，
                            // 那时“运行中禁止改配置”的约束就被绕过了
                            if (tool.Group == McpToolGroups.ConfigWrite && vm.IsRunning && !tool.AllowWhileRunning)
                                throw new InvalidOperationException("运行中禁止修改配置，请先调用 stop_all 停止所有网络");
                            return tool.Execute(vm, args);
                        }, DispatcherPriority.Background).Task.ConfigureAwait(false);
                }
                return Ok(json);
            }
            catch (Exception ex)
            {
                AppLogger.Exception($"MCP 工具 {tool.Name} 执行失败", ex, nameof(DispatchAsync));
                return Error($"{tool.Name} 执行失败：{ex.Message}");
            }
            finally { toolGate.Release(); }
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
            // 不释放 toolGate：关闭时可能仍有在途请求在 WaitAsync/Release，
            // 释放会导致 ObjectDisposedException；进程退出时由 GC 回收即可。
        }
    }
}
