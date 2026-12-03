namespace 通用模拟器
{
    /// <summary>
    /// 列表项的内存剪贴板：复制时保存深拷贝快照（支持单选/多选），粘贴时再从快照克隆新对象。
    /// 复制不修改原对象与列表；一次复制可多次粘贴，各副本互不共享引用。
    /// 按类型隔离：只有全部内容类型匹配的列表才能粘贴。
    /// </summary>
    static class ModelClipboard
    {
        static IReadOnlyList<object> contents = Array.Empty<object>();

        /// <summary>剪贴板内容发生变更（复制或清空）后通知命令刷新可用状态</summary>
        public static event EventHandler? Changed;

        public static bool IsEmpty => contents.Count == 0;

        /// <summary>复制项数量</summary>
        public static int Count => contents.Count;

        /// <summary>复制：仅深拷贝一份快照存入剪贴板，不触碰原对象与任何列表</summary>
        public static void Copy<T>(T source) where T : class
        {
            if (source is null) return;
            CopyMany(new[] { source });
        }

        /// <summary>批量复制：逐个深拷贝快照，一次性替换剪贴板内容</summary>
        public static void CopyMany<T>(IEnumerable<T> sources) where T : class
        {
            if (sources is null) return;
            var list = new List<object>();
            foreach (var source in sources)
            {
                if (source is null) continue;
                list.Add(ModelCloner.Clone(source));
            }
            if (list.Count == 0) return;
            contents = list;
            Changed?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>当前剪贴板内容是否全部为指定类型（用于粘贴前的类型校验）</summary>
        public static bool CanPaste<T>() where T : class
        {
            if (contents.Count == 0) return false;
            foreach (var item in contents)
                if (item is not T) return false;
            return true;
        }

        /// <summary>粘贴：从快照再克隆一份新对象返回；不消耗剪贴板，可重复调用</summary>
        public static T? CreatePasteCopy<T>() where T : class
        {
            var list = CreatePasteCopies<T>();
            return list.Count > 0 ? list[0] : null;
        }

        /// <summary>批量粘贴：按剪贴板顺序克隆出全部副本；不消耗剪贴板，可重复调用</summary>
        public static List<T> CreatePasteCopies<T>() where T : class
        {
            var result = new List<T>();
            foreach (var item in contents)
                if (item is T typed) result.Add(ModelCloner.Clone(typed));
            return result;
        }

        public static void Clear()
        {
            if (contents.Count == 0) return;
            contents = Array.Empty<object>();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }
}
