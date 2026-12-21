using System.IO;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NModbus;
using NModbus.Extensions;

namespace 通用模拟器
{
    /// <summary>一个 MCP 工具的定义、权限分组与执行体。</summary>
    internal sealed class McpTool
    {
        public required string Name { get; init; }
        public required string Description { get; init; }
        public required McpToolGroups Group { get; init; }
        public required string Schema { get; init; }
        /// <summary>是否无副作用（用于 readOnlyHint 注解）。clear_logs 会清空界面日志，属于状态修改，不能算只读。</summary>
        public bool ReadOnly => (Group is McpToolGroups.Read or McpToolGroups.Log) && Name != "clear_logs";
        /// <summary>
        /// 运行中是否仍允许执行。
        /// 默认 false：配置类工具在网络运行期改配置会与后台 DoWork 争用集合。
        /// save_config 例外——它只是把当前配置写盘，不改动运行期的站点/规则集合。
        /// </summary>
        public bool AllowWhileRunning { get; init; }
        public required Func<MainWindowViewModel, JsonElement, string> Execute { get; init; }
        /// <summary>需要等待异步操作完成的可选执行体；设置后优先于 Execute。</summary>
        public Func<MainWindowViewModel, JsonElement, Task<string>>? ExecuteAsync { get; init; }

        Tool? protocolTool;
        // 工具定义是静态的：解析一次后复用，避免每次 tools/list 都重复解析全部 JSON Schema
        public Tool ToProtocolTool() => protocolTool ??= new Tool
        {
            Name = Name,
            Description = Description,
            InputSchema = JsonDocument.Parse(Schema).RootElement.Clone(),
            Annotations = new ToolAnnotations { ReadOnlyHint = ReadOnly }
        };
    }

    internal static class McpToolRegistry
    {
        const string EmptySchema = "{\"type\":\"object\",\"properties\":{}}";

        public static readonly IReadOnlyList<McpTool> All = new List<McpTool>
        {
            // ===== 读取类 =====
            new()
            {
                Name = "get_status", Group = McpToolGroups.Read, Schema = EmptySchema,
                Description = "获取应用状态：是否运行、参数名称、网络/站点/规则数量、MCP 服务状态。",
                Execute = (vm, _) => Json(new
                {
                    running = vm.IsRunning,
                    configName = vm.ConfigName,
                    networkCount = vm.NetworkList.Count,
                    stationCount = vm.NetworkList.Sum(n => n.StationList.Count),
                    ruleCount = vm.NetworkList.Sum(n => n.StationList.Sum(s => s.RulerList.Count)),
                    mcp = new { port = vm.McpService?.Settings.Port, access = vm.McpService?.Settings.AccessLevel.ToString() }
                })
            },
            new()
            {
                Name = "list_networks", Group = McpToolGroups.Read, Schema = EmptySchema,
                Description = "列出所有网络的摘要（公开 GUID、名称、协议、端口、站号数、错误信息）。",
                Execute = (vm, _) => Json(vm.NetworkList.Select(n => new
                {
                    id = n.Id.ToString(), name = n.Name, enabled = n.IsEnable,
                    protocol = n.ProtocolType.ToString(), port = n.Port, portName = n.PortName,
                    ip = n.IP, interval = n.Interval, stationCount = n.StationList.Count, lastError = n.LastError
                }).ToList())
            },
            new()
            {
                Name = "get_network", Group = McpToolGroups.Read,
                Description = "按公开 GUID 或名称获取网络详情（含站点摘要）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\",\"description\":\"网络公开 GUID\"},\"name\":{\"type\":\"string\",\"description\":\"网络名称\"}}}",
                Execute = (vm, a) =>
                {
                    var n = FindNetwork(vm, a);
                    if (n is null) throw new KeyNotFoundException("未找到网络");
                    return Json(new
                    {
                        id = n.Id.ToString(), name = n.Name, enabled = n.IsEnable,
                        protocol = n.ProtocolType.ToString(), port = n.Port, portName = n.PortName,
                        ip = n.IP, baudRate = n.BaudRate, dataBits = n.DataBits, interval = n.Interval,
                        stations = n.StationList.Select(s => new { id = s.Id.ToString(), stationNo = s.StationNo, name = s.Name, enabled = s.IsEnable, ruleCount = s.RulerList.Count }).ToList()
                    });
                }
            },
            new()
            {
                Name = "list_stations", Group = McpToolGroups.Read,
                Description = "列出指定网络的站点。参数 id/name 二选一。",
                Schema = "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"}}}",
                Execute = (vm, a) =>
                {
                    var n = FindNetwork(vm, a) ?? throw new KeyNotFoundException("未找到网络");
                    return Json(n.StationList.Select(s => new
                    {
                        id = s.Id.ToString(), stationNo = s.StationNo, name = s.Name,
                        displayName = s.DisplayName, enabled = s.IsEnable, interval = s.Interval,
                        endian = s.Endian.ToString(), tick = s.Tick, ruleCount = s.RulerList.Count
                    }).ToList());
                }
            },
            new()
            {
                Name = "get_station", Group = McpToolGroups.Read,
                Description = "按 GUID 获取站点详情（含规则摘要）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"networkId\":{\"type\":\"string\"},\"stationId\":{\"type\":\"string\"}},\"required\":[\"networkId\",\"stationId\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStation(vm, a) ?? throw new KeyNotFoundException("未找到站点");
                    return Json(new
                    {
                        id = s.Id.ToString(), stationNo = s.StationNo, name = s.Name, enabled = s.IsEnable,
                        interval = s.Interval, endian = s.Endian.ToString(), tick = s.Tick,
                        rules = s.RulerList.Select(r => new { id = r.Id.ToString(), name = r.Name, enabled = r.IsEnable, type = r.RulerType.ToString(), address = r.StartAddress, length = r.Length }).ToList()
                    });
                }
            },
            new()
            {
                Name = "list_rules", Group = McpToolGroups.Read,
                Description = "列出指定站点的规则。",
                Schema = "{\"type\":\"object\",\"properties\":{\"networkId\":{\"type\":\"string\"},\"stationId\":{\"type\":\"string\"}},\"required\":[\"networkId\",\"stationId\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStation(vm, a) ?? throw new KeyNotFoundException("未找到站点");
                    return Json(s.RulerList.Select(r => new
                    {
                        id = r.Id.ToString(), name = r.Name, enabled = r.IsEnable, type = r.RulerType.ToString(),
                        dataType = r.DataType.ToString(), registerType = r.RegisterType.ToString(),
                        address = r.StartAddress, length = r.Length, scale = r.Scale, offset = r.Offset, tick = r.Tick
                    }).ToList());
                }
            },
            new()
            {
                Name = "export_config", Group = McpToolGroups.Read, Schema = EmptySchema,
                Description = "导出当前全部配置为 JSON（不含运行时状态）。字段名为 camelCase，import_config 可直接回传。",
                // MCP 客户端普遍按 camelCase 约定读写字段；Json.NET 反序列化默认支持大小写不敏感匹配，
                // 因此 import_config 仍能读回本工具导出的内容（.lsts 文件格式不受影响，仍由界面导出保持 PascalCase）
                Execute = (vm, _) => JsonConvert.SerializeObject(
                    new ParameterFile { Name = vm.ConfigName, NetworkList = vm.NetworkList },
                    Formatting.Indented,
                    new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver() })
            },
            new()
            {
                Name = "get_logs", Group = McpToolGroups.Log,
                Description = "读取最近的日志条目。",
                Schema = "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"description\":\"条数，默认 50，最多 500\"}}}",
                Execute = (_, a) =>
                {
                    int count = GetInt(a, "count", 50);
                    count = Math.Clamp(count, 1, 500);
                    var entries = AppLogger.Entries.Skip(Math.Max(0, AppLogger.Entries.Count - count))
                        .Select(e => new { time = e.Time.ToString("HH:mm:ss.fff"), level = e.LevelText, source = e.Source, message = e.Message }).ToList();
                    return Json(entries);
                }
            },

            // ===== 启停控制 =====
            new()
            {
                Name = "start_all", Group = McpToolGroups.RuntimeControl, Schema = EmptySchema,
                Description = "启动所有网络。等待各网络完成初始化后返回；端口被占用等启动失败会如实返回错误。",
                // 同步入口（不等待初始化结果）：仅作兜底，实际调度优先使用下面的异步执行体
                Execute = (vm, _) =>
                {
                    var error = vm.TryStartForMcp();
                    if (error is not null) throw new InvalidOperationException(error);
                    return Json(new { started = vm.IsRunning });
                },
                ExecuteAsync = async (vm, _) =>
                {
                    // 使用不弹窗的 MCP 专用路径：配置校验失败返回错误文本，而非 modal MessageBox 卡住 UI
                    // 并等待首轮初始化结果：端口占用等失败发生在后台 DoWork 里，不等待会误报“已启动”
                    var error = await vm.TryStartForMcpAsync().ConfigureAwait(true);
                    if (error is not null) throw new InvalidOperationException(error);
                    return Json(new { started = vm.IsRunning });
                }
            },
            new()
            {
                Name = "stop_all", Group = McpToolGroups.RuntimeControl, Schema = EmptySchema,
                Description = "停止所有网络，等待网络任务退出后返回最终运行状态。",
                Execute = (vm, _) => Json(new { running = vm.IsRunning }),
                ExecuteAsync = async (vm, _) =>
                {
                    var completion = vm.RequestStopForMcp();
                    if (completion is not null)
                    {
                        try { await completion.ConfigureAwait(true); } catch { }
                    }
                    // 停止过程中的异常不再静默吞掉：通过 error 字段如实反馈
                    var error = vm.LastStopError;
                    return error is null
                        ? Json(new { running = vm.IsRunning })
                        : Json(new { running = vm.IsRunning, error });
                }
            },

            // ===== 寄存器写入 =====
            new()
            {
                Name = "write_register", Group = McpToolGroups.RegisterWrite,
                Description = "向运行中的站点寄存器写入值（等价于手动写入窗口）。仅站点已运行时可用。",
                Schema = "{\"type\":\"object\",\"properties\":{\"networkId\":{\"type\":\"string\"},\"stationId\":{\"type\":\"string\"},\"dataType\":{\"type\":\"string\",\"enum\":[\"Bool\",\"Int16\",\"UInt16\",\"Int32\",\"UInt32\",\"Float\",\"String\"]},\"registerType\":{\"type\":\"string\",\"enum\":[\"ReadOnly\",\"ReadWrite\"]},\"address\":{\"type\":\"integer\"},\"values\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"networkId\",\"stationId\",\"dataType\",\"address\",\"values\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStation(vm, a) ?? throw new KeyNotFoundException("未找到站点");
                    if (!Has(a, "address")) throw new ArgumentException("缺少 address");
                    int address = GetAddress(a, "address", 0);
                    if (!Has(a, "dataType")) throw new ArgumentException("缺少 dataType");
                    var dataType = GetEnum(a, "dataType", EnumDataType.UInt16);
                    var registerType = GetEnum(a, "registerType", EnumRegisterType.ReadWrite);
                    bool readOnly = registerType == EnumRegisterType.ReadOnly;
                    var values = GetStringArray(a, "values");
                    if (values.Count == 0) throw new ArgumentException("values 不能为空");
                    if (dataType == EnumDataType.String && values.Count != 1)
                        throw new ArgumentException("String 类型只支持单个字符串");
                    // 校验写入范围：Int32/UInt32/Float 占 2 个寄存器，String 按字节数折算
                    EnsureWriteRange(dataType, address, values);

                    // 与后台 DoWork 共用同一把全局锁：既保证 Slave 引用一致，也避免 DataStore 并发写
                    lock (RuleRuntime.DataStoreLock)
                    {
                        var slave = s.Slave ?? throw new InvalidOperationException("站点尚未运行，请先启动网络并确认站点已启用");
                        switch (dataType)
                        {
                            case EnumDataType.Bool:
                                var vals = values.Select(ParseBoolValue).ToArray();
                                if (readOnly) slave.WriteBoolR(address, vals); else slave.WriteBoolRW(address, vals);
                                break;
                            case EnumDataType.String:
                                if (readOnly) slave.WriteStringR(address, values[0]); else slave.WriteStringRW(address, values[0]);
                                break;
                            case EnumDataType.Int16:
                                var v16 = values.Select(v => (short)ParseNumberInRange(v, short.MinValue, short.MaxValue, "Int16")).ToArray();
                                if (readOnly) slave.WriteInt16R(address, v16); else slave.WriteInt16RW(address, v16);
                                break;
                            case EnumDataType.UInt16:
                                var vu16 = values.Select(v => (ushort)ParseNumberInRange(v, ushort.MinValue, ushort.MaxValue, "UInt16")).ToArray();
                                if (readOnly) slave.WriteUInt16R(address, vu16); else slave.WriteUInt16RW(address, vu16);
                                break;
                            case EnumDataType.Int32:
                                var v32 = values.Select(v => (int)ParseNumberInRange(v, int.MinValue, int.MaxValue, "Int32")).ToArray();
                                if (readOnly) slave.WriteInt32R(address, v32); else slave.WriteInt32RW(address, v32);
                                break;
                            case EnumDataType.UInt32:
                                var vu32 = values.Select(v => (uint)ParseNumberInRange(v, uint.MinValue, uint.MaxValue, "UInt32")).ToArray();
                                if (readOnly) slave.WriteUInt32R(address, vu32); else slave.WriteUInt32RW(address, vu32);
                                break;
                            case EnumDataType.Float:
                                var vf = values.Select(v => (float)ParseNumberInRange(v, float.MinValue, float.MaxValue, "Float")).ToArray();
                                if (readOnly) slave.WriteFloatR(address, vf); else slave.WriteFloatRW(address, vf);
                                break;
                        }
                    }
                    return Json(new { written = values.Count, address, dataType = dataType.ToString(), stationId = s.Id.ToString() });
                }
            },

            // ===== 日志 =====
            new()
            {
                Name = "clear_logs", Group = McpToolGroups.Log, Schema = EmptySchema,
                Description = "清空界面日志（不影响日志文件）。",
                Execute = (_, _) => { AppLogger.Clear(); return Json(new { cleared = true }); }
            },

            // ===== 配置写入 =====
            new()
            {
                Name = "set_config_name", Group = McpToolGroups.ConfigWrite,
                Description = "设置参数名称。",
                Schema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}},\"required\":[\"name\"]}",
                Execute = (vm, a) =>
                {
                    var name = GetString(a, "name", "");
                    if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name 不能为空");
                    vm.ConfigName = name;
                    return Json(new { name });
                }
            },
            new()
            {
                Name = "add_network", Group = McpToolGroups.ConfigWrite,
                Description = "新增网络，可按名称/协议/端口等设置初始值。返回新网络 GUID。",
                Schema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"protocol\":{\"type\":\"string\",\"enum\":[\"ModbusRtu\",\"ModbusTcp\",\"ModbusRtuOverTcp\"]},\"port\":{\"type\":\"integer\"},\"ip\":{\"type\":\"string\"},\"portName\":{\"type\":\"string\"},\"interval\":{\"type\":\"integer\"}}}",
                Execute = (vm, a) =>
                {
                    var n = new NetworkConfigModel();
                    if (Has(a, "name")) n.Name = GetString(a, "name", n.Name);
                    // 与界面新增一致：同名时追加 (数字)，返回的名称即实际落库名称
                    n.Name = ModelCloner.NextName(n.Name, vm.NetworkList.Select(x => x.Name));
                    n.ProtocolType = GetEnum(a, "protocol", n.ProtocolType);
                    n.Port = GetPort(a, "port", n.Port);
                    if (Has(a, "ip")) n.IP = GetString(a, "ip", n.IP);
                    if (Has(a, "portName")) n.PortName = GetString(a, "portName", n.PortName);
                    n.Interval = GetInterval(a, "interval", n.Interval, 10);
                    vm.NetworkList.Add(n);
                    vm.SelectedNetwork = n;
                    return Json(new { id = n.Id.ToString(), name = n.Name });
                }
            },
            new()
            {
                Name = "update_network", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 修改网络的可配置字段（name/enabled/protocol/port/ip/portName/baudRate/dataBits/interval）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"enabled\":{\"type\":\"boolean\"},\"protocol\":{\"type\":\"string\"},\"port\":{\"type\":\"integer\"},\"ip\":{\"type\":\"string\"},\"portName\":{\"type\":\"string\"},\"baudRate\":{\"type\":\"integer\"},\"dataBits\":{\"type\":\"integer\"},\"interval\":{\"type\":\"integer\"}},\"required\":[\"id\"]}",
                Execute = (vm, a) =>
                {
                    var n = ById(vm.NetworkList, GetString(a, "id", "")) ?? throw new KeyNotFoundException("未找到网络");
                    // 先算出全部新值并完成校验，确认无误后再一次性写回：
                    // 否则校验失败时前面的字段已经改掉，返回“失败”却留下半更新状态
                    var name = Has(a, "name") ? GetString(a, "name", n.Name) : n.Name;
                    var enabled = GetBool(a, "enabled", n.IsEnable);
                    var protocol = GetEnum(a, "protocol", n.ProtocolType);
                    var port = GetPort(a, "port", n.Port);
                    var ip = Has(a, "ip") ? GetString(a, "ip", n.IP) : n.IP;
                    var portName = Has(a, "portName") ? GetString(a, "portName", n.PortName) : n.PortName;
                    var baudRate = n.BaudRate;
                    if (Has(a, "baudRate"))
                    {
                        baudRate = GetInt(a, "baudRate", n.BaudRate);
                        if (baudRate < 300 || baudRate > 921600) throw new ArgumentException("baudRate 必须在 300~921600 之间");
                    }
                    var dataBits = n.DataBits;
                    if (Has(a, "dataBits"))
                    {
                        dataBits = GetInt(a, "dataBits", n.DataBits);
                        if (dataBits < 5 || dataBits > 8) throw new ArgumentException("dataBits 必须在 5~8 之间");
                    }
                    var interval = GetInterval(a, "interval", n.Interval, 10);

                    n.Name = name;
                    n.IsEnable = enabled;
                    n.ProtocolType = protocol;
                    n.Port = port;
                    n.IP = ip;
                    n.PortName = portName;
                    n.BaudRate = baudRate;
                    n.DataBits = dataBits;
                    n.Interval = interval;
                    return Json(new { id = n.Id.ToString(), name = n.Name });
                }
            },
            new()
            {
                Name = "remove_network", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 删除网络（会释放资源）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"}},\"required\":[\"id\"]}",
                Execute = (vm, a) =>
                {
                    var n = ById(vm.NetworkList, GetString(a, "id", "")) ?? throw new KeyNotFoundException("未找到网络");
                    vm.NetworkList.Remove(n);
                    n.Dispose();
                    if (vm.SelectedNetwork == n) vm.SelectedNetwork = vm.NetworkList.FirstOrDefault();
                    return Json(new { removed = true });
                }
            },
            new()
            {
                Name = "add_station", Group = McpToolGroups.ConfigWrite,
                Description = "向网络新增站点，站号自动取空闲值。",
                Schema = "{\"type\":\"object\",\"properties\":{\"networkId\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"stationNo\":{\"type\":\"integer\"},\"interval\":{\"type\":\"integer\"}},\"required\":[\"networkId\"]}",
                Execute = (vm, a) =>
                {
                    var n = ById(vm.NetworkList, GetString(a, "networkId", "")) ?? throw new KeyNotFoundException("未找到网络");
                    var s = new StationInformationModel();
                    int no = Has(a, "stationNo") ? GetInt(a, "stationNo", 1) : Enumerable.Range(1, 247).FirstOrDefault(x => !n.StationList.Any(y => y.StationNo == x), 0);
                    if (no < 1 || no > 247 || n.StationList.Any(y => y.StationNo == no)) throw new ArgumentException("站号无效或已被占用");
                    s.StationNo = no;
                    if (Has(a, "name")) s.Name = GetString(a, "name", s.Name);
                    s.Name = ModelCloner.NextName(s.Name, n.StationList.Select(x => x.Name));
                    s.Interval = GetInterval(a, "interval", s.Interval, 1);
                    n.StationList.Add(s);
                    n.SelectedStation = s;
                    return Json(new { id = s.Id.ToString(), stationNo = s.StationNo, name = s.Name });
                }
            },
            new()
            {
                Name = "update_station", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 修改站点字段（name/stationNo/enabled/interval/endian）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"stationId\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"stationNo\":{\"type\":\"integer\"},\"enabled\":{\"type\":\"boolean\"},\"interval\":{\"type\":\"integer\"},\"endian\":{\"type\":\"string\"}},\"required\":[\"stationId\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStationById(vm, GetString(a, "stationId", ""), out var n) ?? throw new KeyNotFoundException("未找到站点");
                    // 先算新值再写回：校验失败时不留下半更新状态
                    var stationNo = s.StationNo;
                    if (Has(a, "stationNo"))
                    {
                        stationNo = GetInt(a, "stationNo", s.StationNo);
                        if (stationNo < 1 || stationNo > 247 || n!.StationList.Any(x => x != s && x.StationNo == stationNo))
                            throw new ArgumentException("站号无效或已被占用");
                    }
                    var name = Has(a, "name") ? GetString(a, "name", s.Name) : s.Name;
                    var enabled = GetBool(a, "enabled", s.IsEnable);
                    var interval = GetInterval(a, "interval", s.Interval, 1);
                    var endian = GetEnum(a, "endian", s.Endian);

                    s.StationNo = stationNo;
                    s.Name = name;
                    s.IsEnable = enabled;
                    s.Interval = interval;
                    s.Endian = endian;
                    return Json(new { id = s.Id.ToString(), stationNo = s.StationNo, name = s.Name });
                }
            },
            new()
            {
                Name = "remove_station", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 删除站点。",
                Schema = "{\"type\":\"object\",\"properties\":{\"stationId\":{\"type\":\"string\"}},\"required\":[\"stationId\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStationById(vm, GetString(a, "stationId", ""), out var n) ?? throw new KeyNotFoundException("未找到站点");
                    n!.StationList.Remove(s);
                    s.Dispose();
                    if (n.SelectedStation == s) n.SelectedStation = n.StationList.FirstOrDefault();
                    return Json(new { removed = true });
                }
            },
            new()
            {
                Name = "add_rule", Group = McpToolGroups.ConfigWrite,
                Description = "向站点新增规则（默认随机数类型）。",
                Schema = "{\"type\":\"object\",\"properties\":{\"stationId\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"ruleType\":{\"type\":\"string\"},\"dataType\":{\"type\":\"string\"},\"address\":{\"type\":\"integer\"},\"length\":{\"type\":\"integer\"}},\"required\":[\"stationId\"]}",
                Execute = (vm, a) =>
                {
                    var s = FindStationById(vm, GetString(a, "stationId", ""), out _) ?? throw new KeyNotFoundException("未找到站点");
                    var r = new RulerModel { CanEdit = s.CanEdit, Name = $"规则{s.RulerList.Count + 1}" };
                    if (Has(a, "name")) r.Name = GetString(a, "name", r.Name);
                    r.Name = ModelCloner.NextName(r.Name, s.RulerList.Select(x => x.Name));
                    r.RulerType = GetEnum(a, "ruleType", r.RulerType);
                    r.DataType = GetEnum(a, "dataType", r.DataType);
                    r.StartAddress = GetAddress(a, "address", r.StartAddress);
                    r.Length = GetLength(a, "length", r.Length);
                    // 与界面一致的业务校验：避免“创建成功、但规则在运行期永远不工作”
                    var error = r.Validate();
                    if (error is not null) throw new ArgumentException(error);
                    s.RulerList.Add(r);
                    s.SelectedRuler = r;
                    return Json(new { id = r.Id.ToString(), name = r.Name });
                }
            },
            new()
            {
                Name = "update_rule", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 修改规则字段（name/enabled/ruleType/dataType/registerType/address/length/scale/offset）。跨站引用请用 GUID 字段。",
                Schema = "{\"type\":\"object\",\"properties\":{\"ruleId\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"enabled\":{\"type\":\"boolean\"},\"ruleType\":{\"type\":\"string\"},\"dataType\":{\"type\":\"string\"},\"registerType\":{\"type\":\"string\"},\"address\":{\"type\":\"integer\"},\"length\":{\"type\":\"integer\"},\"scale\":{\"type\":\"number\"},\"offset\":{\"type\":\"number\"},\"pumpInputSource\":{\"type\":\"string\"},\"inputNetworkId\":{\"type\":\"string\"},\"inputStationId\":{\"type\":\"string\"},\"pumpOutputTarget\":{\"type\":\"string\"},\"targetNetworkId\":{\"type\":\"string\"},\"targetStationId\":{\"type\":\"string\"}},\"required\":[\"ruleId\"]}",
                Execute = (vm, a) =>
                {
                    var r = FindRule(vm, GetString(a, "ruleId", "")) ?? throw new KeyNotFoundException("未找到规则");
                    // 快照将被修改的字段：任何一步失败都原样还原，避免返回“失败”却留下半更新状态
                    var oldName = r.Name;
                    var oldEnable = r.IsEnable;
                    var oldType = r.RulerType;
                    var oldDataType = r.DataType;
                    var oldRegisterType = r.RegisterType;
                    var oldAddress = r.StartAddress;
                    var oldLength = r.Length;
                    var oldScale = r.Scale;
                    var oldOffset = r.Offset;
                    var oldPumpInput = r.PumpInputSource;
                    var oldPumpOutput = r.PumpOutputTarget;
                    var oldInputNet = r.InputNetworkId;
                    var oldInputSta = r.InputStationId;
                    var oldTargetNet = r.TargetNetworkId;
                    var oldTargetSta = r.TargetStationId;

                    try
                    {
                        if (Has(a, "name")) r.Name = GetString(a, "name", r.Name);
                        if (Has(a, "enabled")) r.IsEnable = GetBool(a, "enabled", r.IsEnable);
                        r.RulerType = GetEnum(a, "ruleType", r.RulerType);
                        r.DataType = GetEnum(a, "dataType", r.DataType);
                        r.RegisterType = GetEnum(a, "registerType", r.RegisterType);
                        r.StartAddress = GetAddress(a, "address", r.StartAddress);
                        r.Length = GetLength(a, "length", r.Length);
                        r.Scale = GetFinite(a, "scale", r.Scale);
                        r.Offset = GetFinite(a, "offset", r.Offset);
                        r.PumpInputSource = GetEnum(a, "pumpInputSource", r.PumpInputSource);
                        r.PumpOutputTarget = GetEnum(a, "pumpOutputTarget", r.PumpOutputTarget);
                        // GUID 参数：空字符串表示清除引用，非法格式直接报错（原来会被静默忽略）
                        r.InputNetworkId = GetGuid(a, "inputNetworkId", r.InputNetworkId);
                        r.InputStationId = GetGuid(a, "inputStationId", r.InputStationId);
                        r.TargetNetworkId = GetGuid(a, "targetNetworkId", r.TargetNetworkId);
                        r.TargetStationId = GetGuid(a, "targetStationId", r.TargetStationId);

                        // 跨站引用必须指向实际存在的（网络, 站点），否则运行期静默失效
                        if (r.PumpInputSource == EnumPumpInputSource.OtherStation)
                            EnsureStationRef(vm, r.InputNetworkId, r.InputStationId, "输入源");
                        if (r.PumpOutputTarget == EnumPumpOutputTarget.OtherStation)
                            EnsureStationRef(vm, r.TargetNetworkId, r.TargetStationId, "输出目标");
                        // 与界面一致的业务校验：长度、地址范围、规则类型组合
                        var error = r.Validate();
                        if (error is not null) throw new ArgumentException(error);
                    }
                    catch
                    {
                        r.Name = oldName;
                        r.IsEnable = oldEnable;
                        r.RulerType = oldType;
                        r.DataType = oldDataType;
                        r.RegisterType = oldRegisterType;
                        r.StartAddress = oldAddress;
                        r.Length = oldLength;
                        r.Scale = oldScale;
                        r.Offset = oldOffset;
                        r.PumpInputSource = oldPumpInput;
                        r.PumpOutputTarget = oldPumpOutput;
                        r.InputNetworkId = oldInputNet;
                        r.InputStationId = oldInputSta;
                        r.TargetNetworkId = oldTargetNet;
                        r.TargetStationId = oldTargetSta;
                        throw;
                    }
                    return Json(new { id = r.Id.ToString(), name = r.Name });
                }
            },
            new()
            {
                Name = "remove_rule", Group = McpToolGroups.ConfigWrite,
                Description = "按 GUID 删除规则。",
                Schema = "{\"type\":\"object\",\"properties\":{\"ruleId\":{\"type\":\"string\"}},\"required\":[\"ruleId\"]}",
                Execute = (vm, a) =>
                {
                    var r = FindRule(vm, GetString(a, "ruleId", ""), out var s) ?? throw new KeyNotFoundException("未找到规则");
                    s!.RulerList.Remove(r);
                    if (s!.SelectedRuler == r) s.SelectedRuler = s!.RulerList.FirstOrDefault();
                    return Json(new { removed = true });
                }
            },
            new()
            {
                Name = "import_config", Group = McpToolGroups.ConfigWrite,
                Description = "用 JSON 整体替换当前配置（与导出格式一致）。会先补齐 GUID 再替换。",
                Schema = "{\"type\":\"object\",\"properties\":{\"json\":{\"type\":\"string\",\"description\":\"ParameterFile 格式的 JSON\"}},\"required\":[\"json\"]}",
                Execute = (vm, a) =>
                {
                    var json = GetString(a, "json", "");
                    if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("json 不能为空");
                    // 整体替换配置会丢弃正在运行的从站，必须先停止：
                    // 否则后台 DoWork 仍在遍历旧集合并持有已释放的从站
                    if (vm.IsRunning)
                        throw new InvalidOperationException("网络运行中，禁止导入配置，请先调用 stop_all");
                    var file = ParameterFile.Parse(json);
                    var list = file.NetworkList ?? throw new ArgumentException("配置中没有 NetworkList");
                    // 与 UI 导入走同一套补齐/去重逻辑（含规则 Id），避免空/重复 GUID 破坏按 GUID 定位
                    vm.EnsureImportedIds(list);
                    // 已有重名只提示、不自动改名：保持原样由用户手动处理，避免破坏引用关系
                    var duplicates = ModelCloner.FindDuplicateNames(list);
                    if (duplicates.Length > 0)
                        AppLogger.Warning($"import_config 导入的配置存在同名项目，请手动修改：{Environment.NewLine}{duplicates}");
                    var old = vm.NetworkList.ToArray();
                    vm.NetworkList.Clear();
                    foreach (var n in list) vm.NetworkList.Add(n);
                    vm.RefreshStationTargets();
                    if (!string.IsNullOrWhiteSpace(file.Name)) vm.ConfigName = file.Name;
                    vm.SelectedNetwork = vm.NetworkList.FirstOrDefault();
                    foreach (var n in old) n.Dispose();
                    return Json(new
                    {
                        networks = vm.NetworkList.Count,
                        warnings = duplicates.Length > 0 ? $"配置中存在同名项目，请手动修改：{Environment.NewLine}{duplicates}" : ""
                    });
                }
            },
            new()
            {
                Name = "save_config", Group = McpToolGroups.ConfigWrite, Schema = EmptySchema,
                Description = "把当前配置保存到本地设置文件。运行中也可调用（只写盘，不改动运行期配置对象）。",
                AllowWhileRunning = true,
                Execute = (vm, _) =>
                {
                    try { vm.SaveSetting(); return Json(new { saved = true }); }
                    catch (Exception ex) { throw new IOException($"保存配置失败：{ex.Message}", ex); }
                }
            }
        };

        // ===== 查找辅助 =====
        static NetworkConfigModel? FindNetwork(MainWindowViewModel vm, JsonElement a)
        {
            var id = GetString(a, "id", "");
            if (Guid.TryParse(id, out var g))
            {
                var found = ById(vm.NetworkList, g);
                if (found is not null) return found;
            }
            var name = GetString(a, "name", "");
            return vm.NetworkList.FirstOrDefault(n => n.Name == name) ?? vm.SelectedNetwork;
        }

        static NetworkConfigModel? ById(IEnumerable<NetworkConfigModel> list, Guid id)
            => list.FirstOrDefault(n => n.Id == id);

        static NetworkConfigModel? ById(IEnumerable<NetworkConfigModel> list, string id)
            => Guid.TryParse(id, out var g) ? ById(list, g) : null;

        static StationInformationModel? FindStation(MainWindowViewModel vm, JsonElement a)
        {
            var n = ById(vm.NetworkList, GetString(a, "networkId", ""));
            if (n is null) return null;
            return ById(n.StationList, GetString(a, "stationId", ""));
        }

        static StationInformationModel? FindStationById(MainWindowViewModel vm, string id, out NetworkConfigModel? network)
        {
            network = null;
            if (!Guid.TryParse(id, out var g)) return null;
            foreach (var n in vm.NetworkList)
            {
                var s = ById(n.StationList, g);
                if (s is not null) { network = n; return s; }
            }
            return null;
        }

        static RulerModel? FindRule(MainWindowViewModel vm, string id)
            => FindRule(vm, id, out _);

        static RulerModel? FindRule(MainWindowViewModel vm, string id, out StationInformationModel? station)
        {
            station = null;
            if (!Guid.TryParse(id, out var g)) return null;
            foreach (var n in vm.NetworkList)
                foreach (var s in n.StationList)
                {
                    var r = ById(s.RulerList, g);
                    if (r is not null) { station = s; return r; }
                }
            return null;
        }

        static T? ById<T>(IEnumerable<T> list, Guid id) where T : class
        {
            var prop = typeof(T).GetProperty("Id");
            return list.FirstOrDefault(x => prop?.GetValue(x) is Guid g && g == id);
        }

        static T? ById<T>(IEnumerable<T> list, string id) where T : class
            => Guid.TryParse(id, out var g) ? ById(list, g) : null;

        // ===== 参数读取 =====
        static bool Has(JsonElement a, string name)
            => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out _);

        static string GetString(JsonElement a, string name, string fallback)
        {
            if (!Has(a, name)) return fallback;
            var el = a.GetProperty(name);
            if (el.ValueKind == JsonValueKind.Null) return fallback;
            if (el.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                throw new ArgumentException($"{name} 必须是字符串");
            return el.ToString();
        }

        /// <summary>读取整数：类型不符时直接报错，不再静默回退默认值（否则 port:"abc" 会被悄悄当成 502）</summary>
        static int GetInt(JsonElement a, string name, int fallback)
        {
            if (!Has(a, name)) return fallback;
            var el = a.GetProperty(name);
            if (el.ValueKind == JsonValueKind.Null) return fallback;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num)) return num;
            if (el.ValueKind == JsonValueKind.String &&
                int.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
            throw new ArgumentException($"{name} 必须是整数");
        }

        static double GetDouble(JsonElement a, string name, double fallback)
        {
            if (!Has(a, name)) return fallback;
            var el = a.GetProperty(name);
            if (el.ValueKind == JsonValueKind.Null) return fallback;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var num)) return num;
            if (el.ValueKind == JsonValueKind.String &&
                double.TryParse(el.GetString(), System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
            throw new ArgumentException($"{name} 必须是数值");
        }

        static bool GetBool(JsonElement a, string name, bool fallback)
        {
            if (!Has(a, name)) return fallback;
            var el = a.GetProperty(name);
            if (el.ValueKind == JsonValueKind.Null) return fallback;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var parsed)) return parsed;
            throw new ArgumentException($"{name} 必须是布尔值");
        }

        /// <summary>
        /// 读取枚举：非法文本或未定义的值直接报错。
        /// Enum.TryParse 会接受 "2" 这类数字串并写入未定义的枚举值（协议 2 已废弃），必须显式拦掉
        /// </summary>
        static T GetEnum<T>(JsonElement a, string name, T fallback) where T : struct, Enum
        {
            if (!Has(a, name)) return fallback;
            var raw = GetString(a, name, "").Trim();
            if (raw.Length == 0) throw new ArgumentException($"{name} 不能为空");
            if (!Enum.TryParse<T>(raw, true, out var value) || !Enum.IsDefined(value))
                throw new ArgumentException($"{name} 取值无效：{raw}（可选：{string.Join("、", Enum.GetNames<T>())}）");
            return value;
        }

        /// <summary>读取 GUID：空字符串表示清除引用，非法格式直接报错</summary>
        static Guid GetGuid(JsonElement a, string name, Guid fallback)
        {
            if (!Has(a, name)) return fallback;
            var raw = GetString(a, name, "").Trim();
            if (raw.Length == 0) return Guid.Empty;   // 显式清空引用
            if (!Guid.TryParse(raw, out var g)) throw new ArgumentException($"{name} 必须是合法 GUID");
            return g;
        }

        // ===== 带范围校验的参数读取，避免非法值写入配置并持久化 =====
        static int GetPort(JsonElement a, string name, int fallback)
        {
            if (!Has(a, name)) return fallback;
            var v = GetInt(a, name, fallback);
            if (v < 1 || v > 65535) throw new ArgumentException($"{name} 必须在 1~65535 之间");
            return v;
        }
        static int GetInterval(JsonElement a, string name, int fallback, int min)
        {
            if (!Has(a, name)) return fallback;
            var v = GetInt(a, name, fallback);
            if (v < min) throw new ArgumentException($"{name} 不能小于 {min}");
            return v;
        }
        static int GetAddress(JsonElement a, string name, int fallback)
        {
            if (!Has(a, name)) return fallback;
            var v = GetInt(a, name, fallback);
            if (v < 0 || v > 65535) throw new ArgumentException($"{name} 必须在 0~65535 之间");
            return v;
        }
        static int GetLength(JsonElement a, string name, int fallback)
        {
            if (!Has(a, name)) return fallback;
            var v = GetInt(a, name, fallback);
            // 0 合法：值拷贝规则中“目标数量=0”表示不拷贝（见 RulerModel.Validate）
            if (v < 0 || v > 2000) throw new ArgumentException($"{name} 必须在 0~2000 之间");
            return v;
        }
        static double GetFinite(JsonElement a, string name, double fallback)
        {
            if (!Has(a, name)) return fallback;
            var v = GetDouble(a, name, fallback);
            if (double.IsNaN(v) || double.IsInfinity(v)) throw new ArgumentException($"{name} 必须是有限数值");
            return v;
        }

        static List<string> GetStringArray(JsonElement a, string name)
        {
            if (!Has(a, name)) return new List<string>();
            var el = a.GetProperty(name);
            if (el.ValueKind == JsonValueKind.Array) return el.EnumerateArray().Select(x => x.ToString()).ToList();
            return new List<string> { el.ToString() };
        }

        // ===== 写入值解析与范围校验 =====
        static bool ParseBoolValue(string raw)
        {
            var t = raw.Trim();
            if (t is "1" or "true" or "True" or "TRUE") return true;
            if (t is "0" or "false" or "False" or "FALSE") return false;
            if (bool.TryParse(t, out var b)) return b;
            throw new ArgumentException($"布尔值无效：{raw}（可用 1/0/true/false）");
        }

        static double ParseNumber(string raw)
        {
            if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v)
                || double.IsNaN(v) || double.IsInfinity(v))
                throw new ArgumentException($"数值无效：{raw}");
            return v;
        }

        static double ParseNumberInRange(string raw, double min, double max, string typeName)
        {
            var v = ParseNumber(raw);
            if (v < min || v > max)
                throw new ArgumentException($"{typeName} 数值超出范围：{raw}（允许 {min}~{max}）");
            return v;
        }

        /// <summary>
        /// 校验写入范围不越界：Int32/UInt32/Float 每值占 2 个寄存器，Bool/Int16/UInt16 每值 1 个，
        /// String 按 UTF8 字节数折算寄存器。规则侧同样要求 StartAddress + Length*字长 ≤ 65536
        /// </summary>
        static void EnsureWriteRange(EnumDataType dataType, int address, IReadOnlyList<string> values)
        {
            int words = dataType switch
            {
                EnumDataType.Int32 or EnumDataType.UInt32 or EnumDataType.Float => 2,
                EnumDataType.Bool or EnumDataType.Int16 or EnumDataType.UInt16 => 1,
                _ => 0,
            };
            if (words > 0)
            {
                long span = (long)address + (long)words * values.Count;
                if (span > 65536)
                    throw new ArgumentException($"写入范围越界：address {address} + {words * values.Count} 个寄存器超过 65536");
                return;
            }
            // String：每寄存器 2 字节
            long bytes = values.Sum(v => Encoding.UTF8.GetByteCount(v));
            long regs = (bytes + 1) / 2;
            if (address + regs > 65536)
                throw new ArgumentException($"写入范围越界：address {address} + {regs} 个寄存器超过 65536");
        }

        /// <summary>跨站引用必须指向实际存在的（网络, 站点）组合，避免写入悬空引用</summary>
        static void EnsureStationRef(MainWindowViewModel vm, Guid networkId, Guid stationId, string label)
        {
            if (networkId == Guid.Empty && stationId == Guid.Empty) return;
            if (networkId == Guid.Empty || stationId == Guid.Empty)
                throw new ArgumentException($"{label} 的 networkId 与 stationId 必须同时提供");
            foreach (var n in vm.NetworkList)
            {
                if (n.Id != networkId) continue;
                if (n.StationList.Any(s => s.Id == stationId)) return;
                throw new ArgumentException($"{label} 的站点不存在于指定网络中");
            }
            throw new ArgumentException($"{label} 的网络不存在");
        }

        static string Json(object value) => JsonConvert.SerializeObject(value, Formatting.Indented);
    }
}
