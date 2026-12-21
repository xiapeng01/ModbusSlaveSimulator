using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace 通用模拟器
{
    /// <summary>
    /// 列表项深拷贝：复制后立即在选中项后插入副本，无需剪贴板状态。
    /// 借助 Json.NET（与导入/导出/保存同一机制）：[JsonIgnore] 的运行期字段
    /// 如 SlaveNetwork、Slave、CanEdit、Tick、SelectedXxx、PortNameValues 均不会被复制，
    /// 子集合（站点/规则）也整棵复制，因此副本与原对象互不共享引用，不产生孤儿对象。
    /// </summary>
    static class ModelCloner
    {
        // 匹配末尾的 "(数字)"：剥离已有序号后再递增，避免 "未命名(1)(2)" 叠加。
        // 用 long 承接序号：用户要求数字递增且不限长度，int 溢出后会出现负数后缀。
        static readonly Regex NumberSuffix = new(@"^(.*?)\((\d+)\)$", RegexOptions.Compiled);

        /// <summary>
        /// 生成不与 existing 重名的名称：未占用则原样返回；占用则追加 (数字)，
        /// 数字取同基名下已用序号的最大值 + 1，递增且不限位数（如 (9) → (10) → (100)）。
        /// 已有 (数字) 后缀先剥离，故对 "未命名(1)" 再生成得到 "未命名(2)" 而非 "未命名(1)(2)"。
        /// 名称比较不区分大小写。
        /// </summary>
        public static string NextName(string desired, IEnumerable<string> existing)
        {
            var taken = new HashSet<string>(existing.Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.OrdinalIgnoreCase);
            var name = desired ?? "";
            if (!taken.Contains(name)) return name;

            // 剥离末尾序号，得到基名；无序号时基名就是原名
            var match = NumberSuffix.Match(name);
            var baseName = match.Success ? match.Groups[1].Value : name;
            // 扫描同基名下已用的最大序号；只看严格 "基名(数字)" 形式，避免误认其它名称
            long max = 0;
            foreach (var other in taken)
            {
                var m = NumberSuffix.Match(other);
                if (!m.Success) continue;
                if (!string.Equals(m.Groups[1].Value, baseName, StringComparison.OrdinalIgnoreCase)) continue;
                if (long.TryParse(m.Groups[2].Value, out var n) && n > max) max = n;
            }
            // 从最大序号 +1 起找空位；冲突时继续递增，直到不重名
            for (long n = max + 1; ; n++)
            {
                var candidate = $"{baseName}({n})";
                if (!taken.Contains(candidate)) return candidate;
            }
        }

        /// <summary>
        /// 检查配置里是否已存在重名（网络名、同一网络内站名、同一站点内规则名），
        /// 返回可读描述（每项一行）；无重名返回空串。
        /// 只做检测不改名——已有重名由用户手动处理，避免自动改名破坏引用或用户预期。
        /// </summary>
        public static string FindDuplicateNames(IEnumerable<NetworkConfigModel> networks)
        {
            var result = new List<string>();
            var all = networks.Where(n => n is not null).ToList();

            var dupNetworks = all.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
            if (dupNetworks.Length > 0)
                result.Add($"网络名：{string.Join("、", dupNetworks)}");

            foreach (var network in all)
            {
                var stations = network.StationList.Where(s => s is not null).ToList();
                var dupStations = stations.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
                if (dupStations.Length > 0)
                    result.Add($"网络「{network.Name}」的站点名：{string.Join("、", dupStations)}");

                foreach (var station in stations)
                {
                    var rulers = station.RulerList.Where(r => r is not null).ToList();
                    var dupRulers = rulers.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                        .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
                    if (dupRulers.Length > 0)
                        result.Add($"站点「{station.Name}」的规则名：{string.Join("、", dupRulers)}");
                }
            }
            return string.Join(Environment.NewLine, result);
        }

        public static T Clone<T>(T source)
        {
            string json = JsonConvert.SerializeObject(source);
            T copy = JsonConvert.DeserializeObject<T>(json)!;

            // 稳定 ID 属于对象身份，副本必须重新生成，否则 MCP 按 GUID 定位会命中原对象
            if (copy is NetworkConfigModel network && source is NetworkConfigModel sourceNetwork)
            {
                var oldNetworkId = sourceNetwork.Id;
                var newNetworkId = Guid.NewGuid();
                // 记录本网络内站点 Id 的新旧映射：副本规则对“本网络其它从站”的引用应指向副本站点
                var stationMap = new Dictionary<Guid, Guid>();
                for (int i = 0; i < network.StationList.Count; i++)
                {
                    var station = network.StationList[i];
                    var oldId = sourceNetwork.StationList[i].Id;
                    var newId = Guid.NewGuid();
                    stationMap[oldId] = newId;
                    station.Id = newId;
                    foreach (var ruler in station.RulerList) ruler.Id = Guid.NewGuid();
                }
                network.Id = newNetworkId;
                foreach (var station in network.StationList)
                    foreach (var ruler in station.RulerList)
                        RemapInternalRefs(ruler, oldNetworkId, newNetworkId, stationMap);
            }
            else if (copy is StationInformationModel station)
            {
                // 站点副本：全新 Id，但跨站引用保留——它们指向的其它网络/站点并未被复制，仍然有效
                station.Id = Guid.NewGuid();
                foreach (var ruler in station.RulerList) ruler.Id = Guid.NewGuid();
            }
            else if (copy is RulerModel ruler)
            {
                // 规则原地复制：Id 唯一，引用保留
                ruler.Id = Guid.NewGuid();
            }

            return copy;
        }

        /// <summary>
        /// 复制网络时重映射规则引用：指向“原网络内站点”的改为副本网络/副本站点；
        /// 指向外部网络的引用保持不变（外部对象未被复制）。
        /// </summary>
        static void RemapInternalRefs(RulerModel r, Guid oldNetId, Guid newNetId, Dictionary<Guid, Guid> stationMap)
        {
            if (r.TargetNetworkId == oldNetId)
            {
                r.TargetNetworkId = newNetId;
                if (stationMap.TryGetValue(r.TargetStationId, out var tsId)) r.TargetStationId = tsId;
            }
            if (r.InputNetworkId == oldNetId)
            {
                r.InputNetworkId = newNetId;
                if (stationMap.TryGetValue(r.InputStationId, out var isId)) r.InputStationId = isId;
            }
        }

        /// <summary>
        /// 批量复制/粘贴站点时重映射引用：副本规则里“指向同批被复制站点”的引用改指副本，
        /// 并把网络改写为副本所在网络——跨网络粘贴时原引用仍指向源网络，
        /// 只改站点 Id 会造成“网络 A + 站点 B 副本”的错配，规则运行时解析不到目标。
        /// 不在同批里的引用保持不变（外部对象未被复制，引用依然有效）。
        /// </summary>
        public static void RemapBatchStationRefs(IEnumerable<StationInformationModel> copies,
            Guid networkId, IReadOnlyDictionary<Guid, Guid> stationIdMap)
        {
            foreach (var copy in copies)
            {
                if (copy is null) continue;
                foreach (var ruler in copy.RulerList)
                {
                    if (ruler is null) continue;
                    if (stationIdMap.TryGetValue(ruler.TargetStationId, out var tNew))
                    {
                        ruler.TargetStationId = tNew;
                        ruler.TargetNetworkId = networkId;
                    }
                    if (stationIdMap.TryGetValue(ruler.InputStationId, out var iNew))
                    {
                        ruler.InputStationId = iNew;
                        ruler.InputNetworkId = networkId;
                    }
                }
            }
        }
    }
}
