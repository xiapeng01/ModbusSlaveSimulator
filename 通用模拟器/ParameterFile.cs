using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.ComponentModel;
using System.IO;

namespace 通用模拟器
{
    /// <summary>
    /// 配置文件写入工具：先写同目录临时文件再原子替换目标文件。
    /// 直接 File.WriteAllText 会先截断原文件，写入中断（磁盘满、进程被杀）会留下半截 JSON，
    /// 下次启动解析失败——原配置也就此丢失。
    /// </summary>
    internal static class AtomicFile
    {
        public static void WriteAllText(string path, string content)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 唯一临时名：并发写入或上次残留的 .tmp 不会互相覆盖
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, content);
                try
                {
                    // 同卷内 Move(overwrite) 是原子替换，不会出现“目标已被截断但内容未写完”的中间态
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception moveError)
                {
                    // 兜底：目标可能被其它程序占用（如记事本打开）。
                    // 绝不能先 Delete(path) 再 Move——替换失败时原配置已被删掉，直接丢失用户数据。
                    // 这里退化为复制覆盖，失败时原文件仍然存在，异常照常抛出给调用方。
                    try
                    {
                        File.Copy(tmp, path, overwrite: true);
                    }
                    catch
                    {
                        throw new IOException($"替换配置文件失败：{moveError.Message}", moveError);
                    }
                }
            }
            finally
            {
                // 临时文件必须清理：残留会在配置目录里堆积
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    /// <summary>
    /// 参数文件的可序列化结构：参数名称 + 网络列表。
    /// 用于本地设置与导出文件，使名称随配置一起保存/携带。
    /// </summary>
    public class ParameterFile
    {
        public string? Name { get; set; }
        public BindingList<NetworkConfigModel>? NetworkList { get; set; }

        /// <summary>
        /// 兼容旧格式：旧版本文件是纯网络列表数组（没有名称），
        /// 读取时按数组解析并保留默认名称。
        /// </summary>
        public static ParameterFile Parse(string json)
        {
            var token = JToken.Parse(json);
            if (token is JArray array)
                return new ParameterFile { NetworkList = array.ToObject<BindingList<NetworkConfigModel>>() };

            var file = token.ToObject<ParameterFile>();
            if (file is null) throw new Exception("文件内容不是有效的参数配置");
            return file;
        }

        public string ToJson(Formatting formatting = Formatting.None)
            => JsonConvert.SerializeObject(this, formatting);
    }
}
