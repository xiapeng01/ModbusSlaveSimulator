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
        /// <summary>给副本名称加后缀（重复复制不叠加）</summary>
        public static string WithCopySuffix(string name)
        {
            const string suffix = " 副本";
            return name.EndsWith(suffix, StringComparison.Ordinal) ? name : name + suffix;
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
