using System.IO;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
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
        public bool ReadOnly => Group is McpToolGroups.Read or McpToolGroups.Log;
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
                Description = "导出当前全部配置为 JSON（不含运行时状态）。",
                Execute = (vm, _) => new ParameterFile { Name = vm.ConfigName, NetworkList = vm.NetworkList }.ToJson(Formatting.Indented)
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
                Description = "启动所有网络。运行中或配置校验失败时返回错误。",
                Execute = (vm, _) =>
                {
                    // 使用不弹窗的 MCP 专用路径：配置校验失败返回错误文本，而非 modal MessageBox 卡住 UI
                    var error = vm.TryStartForMcp();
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
                    return Json(new { running = vm.IsRunning });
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
                    int address = GetInt(a, "address", -1);
                    if (address < 0 || address > 65535) throw new ArgumentException("address 必须在 0~65535 之间");
                    var dataType = GetString(a, "dataType", "UInt16");
                    bool readOnly = string.Equals(GetString(a, "registerType", "ReadWrite"), "ReadOnly", StringComparison.OrdinalIgnoreCase);
                    var values = GetStringArray(a, "values");
                    if (values.Count == 0) throw new ArgumentException("values 不能为空");

                    // 与后台 DoWork 共用同一把全局锁：既保证 Slave 引用一致，也避免 DataStore 并发写
                    lock (RuleRuntime.DataStoreLock)
                    {
                        var slave = s.Slave ?? throw new InvalidOperationException("站点尚未运行，请先启动网络并确认站点已启用");
                        if (dataType.Equals("Bool", StringComparison.OrdinalIgnoreCase))
                        {
                            var vals = values.Select(v => v.Trim() is "1" or "true" or "True" || bool.TryParse(v, out var b) && b).ToArray();
                            if (readOnly) slave.WriteBoolR(address, vals); else slave.WriteBoolRW(address, vals);
                        }
                        else if (dataType.Equals("String", StringComparison.OrdinalIgnoreCase))
                        {
                            if (readOnly) slave.WriteStringR(address, values[0]); else slave.WriteStringRW(address, values[0]);
                        }
                        else
                        {
                            var nums = values.Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                            switch (dataType.ToLowerInvariant())
                            {
                                case "int16":
                                    var v16 = nums.Select(x => (short)x).ToArray();
                                    if (readOnly) slave.WriteInt16R(address, v16); else slave.WriteInt16RW(address, v16); break;
                                case "uint16":
                                    var vu16 = nums.Select(x => (ushort)x).ToArray();
                                    if (readOnly) slave.WriteUInt16R(address, vu16); else slave.WriteUInt16RW(address, vu16); break;
                                case "int32":
                                    var v32 = nums.Select(x => (int)x).ToArray();
                                    if (readOnly) slave.WriteInt32R(address, v32); else slave.WriteInt32RW(address, v32); break;
                                case "uint32":
                                    var vu32 = nums.Select(x => (uint)x).ToArray();
                                    if (readOnly) slave.WriteUInt32R(address, vu32); else slave.WriteUInt32RW(address, vu32); break;
                                case "float":
                                    var vf = nums.Select(x => (float)x).ToArray();
                                    if (readOnly) slave.WriteFloatR(address, vf); else slave.WriteFloatRW(address, vf); break;
                                default: throw new ArgumentException($"不支持的数据类型：{dataType}");
                            }
                        }
                    }
                    return Json(new { written = values.Count, address, dataType, stationId = s.Id.ToString() });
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
                    if (Has(a, "protocol") && Enum.TryParse<EnumProtocolType>(GetString(a, "protocol", ""), true, out var p)) n.ProtocolType = p;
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
                    if (Has(a, "name")) n.Name = GetString(a, "name", n.Name);
                    if (Has(a, "enabled")) n.IsEnable = GetBool(a, "enabled", n.IsEnable);
                    if (Has(a, "protocol") && Enum.TryParse<EnumProtocolType>(GetString(a, "protocol", ""), true, out var p)) n.ProtocolType = p;
                    n.Port = GetPort(a, "port", n.Port);
                    if (Has(a, "ip")) n.IP = GetString(a, "ip", n.IP);
                    if (Has(a, "portName")) n.PortName = GetString(a, "portName", n.PortName);
                    if (Has(a, "baudRate"))
                    {
                        var br = GetInt(a, "baudRate", n.BaudRate);
                        if (br < 300 || br > 921600) throw new ArgumentException("baudRate 必须在 300~921600 之间");
                        n.BaudRate = br;
                    }
                    if (Has(a, "dataBits"))
                    {
                        var db = GetInt(a, "dataBits", n.DataBits);
                        if (db < 5 || db > 8) throw new ArgumentException("dataBits 必须在 5~8 之间");
                        n.DataBits = db;
                    }
                    n.Interval = GetInterval(a, "interval", n.Interval, 10);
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
                    if (Has(a, "stationNo"))
                    {
                        int no = GetInt(a, "stationNo", s.StationNo);
                        if (no < 1 || no > 247 || n!.StationList.Any(x => x != s && x.StationNo == no)) throw new ArgumentException("站号无效或已被占用");
                        s.StationNo = no;
                    }
                    if (Has(a, "name")) s.Name = GetString(a, "name", s.Name);
                    if (Has(a, "enabled")) s.IsEnable = GetBool(a, "enabled", s.IsEnable);
                    s.Interval = GetInterval(a, "interval", s.Interval, 1);
                    if (Has(a, "endian") && Enum.TryParse<EnumEndian>(GetString(a, "endian", ""), true, out var e)) s.Endian = e;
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
                    if (Has(a, "ruleType") && Enum.TryParse<EnumRulerType>(GetString(a, "ruleType", ""), true, out var rt)) r.RulerType = rt;
                    if (Has(a, "dataType") && Enum.TryParse<EnumDataType>(GetString(a, "dataType", ""), true, out var dt)) r.DataType = dt;
                    r.StartAddress = GetAddress(a, "address", r.StartAddress);
                    r.Length = GetLength(a, "length", r.Length);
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
                    if (Has(a, "name")) r.Name = GetString(a, "name", r.Name);
                    if (Has(a, "enabled")) r.IsEnable = GetBool(a, "enabled", r.IsEnable);
                    if (Has(a, "ruleType") && Enum.TryParse<EnumRulerType>(GetString(a, "ruleType", ""), true, out var rt)) r.RulerType = rt;
                    if (Has(a, "dataType") && Enum.TryParse<EnumDataType>(GetString(a, "dataType", ""), true, out var dt)) r.DataType = dt;
                    if (Has(a, "registerType") && Enum.TryParse<EnumRegisterType>(GetString(a, "registerType", ""), true, out var reg)) r.RegisterType = reg;
                    r.StartAddress = GetAddress(a, "address", r.StartAddress);
                    r.Length = GetLength(a, "length", r.Length);
                    r.Scale = GetFinite(a, "scale", r.Scale);
                    r.Offset = GetFinite(a, "offset", r.Offset);
                    if (Has(a, "pumpInputSource") && Enum.TryParse<EnumPumpInputSource>(GetString(a, "pumpInputSource", ""), true, out var pis)) r.PumpInputSource = pis;
                    if (Has(a, "inputNetworkId") && Guid.TryParse(GetString(a, "inputNetworkId", ""), out var ing)) r.InputNetworkId = ing;
                    if (Has(a, "inputStationId") && Guid.TryParse(GetString(a, "inputStationId", ""), out var ins)) r.InputStationId = ins;
                    if (Has(a, "pumpOutputTarget") && Enum.TryParse<EnumPumpOutputTarget>(GetString(a, "pumpOutputTarget", ""), true, out var pot)) r.PumpOutputTarget = pot;
                    if (Has(a, "targetNetworkId") && Guid.TryParse(GetString(a, "targetNetworkId", ""), out var tng)) r.TargetNetworkId = tng;
                    if (Has(a, "targetStationId") && Guid.TryParse(GetString(a, "targetStationId", ""), out var tst)) r.TargetStationId = tst;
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
                    var file = ParameterFile.Parse(json);
                    var list = file.NetworkList ?? throw new ArgumentException("配置中没有 NetworkList");
                    // 与 UI 导入走同一套补齐/去重逻辑（含规则 Id），避免空/重复 GUID 破坏按 GUID 定位
                    vm.EnsureImportedIds(list);
                    var old = vm.NetworkList.ToArray();
                    vm.NetworkList.Clear();
                    foreach (var n in list) vm.NetworkList.Add(n);
                    vm.RefreshStationTargets();
                    if (!string.IsNullOrWhiteSpace(file.Name)) vm.ConfigName = file.Name;
                    vm.SelectedNetwork = vm.NetworkList.FirstOrDefault();
                    foreach (var n in old) n.Dispose();
                    return Json(new { networks = vm.NetworkList.Count });
                }
            },
            new()
            {
                Name = "save_config", Group = McpToolGroups.ConfigWrite, Schema = EmptySchema,
                Description = "把当前配置保存到本地设置文件。",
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
            => Has(a, name) ? a.GetProperty(name).ToString() : fallback;

        static int GetInt(JsonElement a, string name, int fallback)
            => Has(a, name) && int.TryParse(a.GetProperty(name).ToString(), out var v) ? v : fallback;

        static double GetDouble(JsonElement a, string name, double fallback)
            => Has(a, name) && double.TryParse(a.GetProperty(name).ToString(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

        static bool GetBool(JsonElement a, string name, bool fallback)
            => Has(a, name) && bool.TryParse(a.GetProperty(name).ToString(), out var v) ? v : fallback;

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

        static string Json(object value) => JsonConvert.SerializeObject(value, Formatting.Indented);
    }
}
