using NModbus;
using NModbus.Extensions;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace 通用模拟器
{
    /// <summary>
    /// Window1.xaml 的交互逻辑
    /// </summary>
    public partial class Window1 : Window
    {
        StationInformationModel? station;
        public Window1(StationInformationModel _station)
        {
            station = _station;
            InitializeComponent();
            DataContext = station;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void cbRuler_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cbRuler.SelectedItem is not RulerModel ruler) return;

            rbReadOnly.IsChecked = ruler.RegisterType == EnumRegisterType.ReadOnly;
            rbReadWrite.IsChecked = ruler.RegisterType == EnumRegisterType.ReadWrite;

            rbBool.IsChecked = ruler.DataType == EnumDataType.Bool;
            rbInt16.IsChecked = ruler.DataType == EnumDataType.Int16;
            rbUInt16.IsChecked = ruler.DataType == EnumDataType.UInt16;
            rbInt32.IsChecked = ruler.DataType == EnumDataType.Int32;
            rbUInt32.IsChecked = ruler.DataType == EnumDataType.UInt32;
            rbFloat.IsChecked = ruler.DataType == EnumDataType.Float;
            rbString.IsChecked = ruler.DataType == EnumDataType.String;

            tbAddress.Text = ruler.StartAddress.ToString(CultureInfo.InvariantCulture);
            // 仅在用户尚未填写内容时预填，避免覆盖已输入的数据
            if (string.IsNullOrWhiteSpace(tbSendContent.Text))
            {
                tbSendContent.Text = string.Join(",", Enumerable.Repeat("0", Math.Max(1, ruler.Length)));
            }
        }

        private void Send_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (station?.Slave is null)
                {
                    MessageBox.Show("站点尚未运行，请先启动网络，并确认该站点已启用。", "提示");
                    return;
                }

                // 地址：用不变文化解析，避免区域设置影响；并做范围校验
                if (!int.TryParse((tbAddress.Text ?? "").Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var adr))
                {
                    MessageBox.Show("起始地址必须是整数。", "提示");
                    return;
                }
                if (adr < 0 || adr > 65535)
                {
                    MessageBox.Show($"起始地址 {adr} 超出 0~65535 范围。", "提示");
                    return;
                }

                bool isString = rbString.IsChecked is true;
                bool isBool = rbBool.IsChecked is true;
                string raw = tbSendContent.Text ?? "";

                // 字符串：整段内容就是字符串，不能按逗号/分号拆分，也不能 Trim 掉首尾字符
                // 数值：允许用户从列表里复制 [1,2,3] 这种形式，剥掉最外层成对方括号即可
                string str = isString ? raw : raw.Trim();
                if (!isString && str.Length >= 2 && str[0] == '[' && str[^1] == ']')
                    str = str.Substring(1, str.Length - 2);

                if (isString && str.Length == 0)
                {
                    MessageBox.Show("字符串内容不能为空。", "提示");
                    return;
                }

                string[] sections;
                if (isString) sections = new[] { str };
                else if (str.Contains(',')) sections = str.Split(',');
                else if (str.Contains(';')) sections = str.Split(';');
                else sections = new[] { str };

                // 写入范围校验：32 位/浮点占 2 个寄存器，越界会被底层拒绝且信息含糊；
                // 字符串按 UTF8 字节数折算寄存器（每寄存器 2 字节）
                int words = isString
                    ? (int)((Encoding.UTF8.GetByteCount(str) + 1) / 2)
                    : (rbInt32.IsChecked is true || rbUInt32.IsChecked is true || rbFloat.IsChecked is true ? 2 : 1);
                if (adr + words > 65536)
                {
                    MessageBox.Show($"写入范围超出 65535：起始地址 {adr}，需要 {words} 个寄存器。", "提示");
                    return;
                }

                // 模态提示不能在锁内弹出（会开嵌套消息循环并阻塞后台写入），提前校验
                if (isBool)
                {
                    foreach (var a in sections)
                    {
                        var s = a.Trim();
                        if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)
                            || s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase)) continue;
                        MessageBox.Show($"无法解析为布尔值：{s}", "提示");
                        return;
                    }
                }
                else if (!isString)
                {
                    foreach (var a in sections)
                    {
                        if (!TryParseNumber(a, out _))
                        {
                            MessageBox.Show($"无法解析为数值：{a.Trim()}", "提示");
                            return;
                        }
                    }
                }

                // 与后台 DoWork 及 MCP write_register 共用全局锁，避免并发写同一 DataStore 丢更新
                var slave = station.Slave;
                lock (RuleRuntime.DataStoreLock)
                {
                    if (isBool)
                    {
                        bool[] values = sections.Select(a =>
                        {
                            var s = a.Trim();
                            if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                            if (s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                            throw new FormatException($"无法解析为布尔值：{s}");
                        }).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteBoolR(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteBoolRW(adr, values);
                    }
                    else if (rbInt16.IsChecked is true)
                    {
                        // 饱和转换：越界值不能回绕（40000 → -25536 会写入错误数据）
                        Int16[] values = sections.Select(a => ToInt16(ParseNumber(a))).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteInt16R(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteInt16RW(adr, values);
                    }
                    else if (rbUInt16.IsChecked is true)
                    {
                        UInt16[] values = sections.Select(a => ToUInt16(ParseNumber(a))).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteUInt16R(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteUInt16RW(adr, values);
                    }
                    else if (rbInt32.IsChecked is true)
                    {
                        Int32[] values = sections.Select(a => ToInt32(ParseNumber(a))).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteInt32R(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteInt32RW(adr, values);
                    }
                    else if (rbUInt32.IsChecked is true)
                    {
                        UInt32[] values = sections.Select(a => ToUInt32(ParseNumber(a))).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteUInt32R(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteUInt32RW(adr, values);
                    }
                    else if (rbFloat.IsChecked is true)
                    {
                        float[] values = sections.Select(a => ToFloat(ParseNumber(a))).ToArray();
                        if (rbReadOnly.IsChecked is true) slave?.WriteFloatR(adr, values);
                        if (rbReadWrite.IsChecked is true) slave?.WriteFloatRW(adr, values);
                    }
                    else if (isString)
                    {
                        if (rbReadOnly.IsChecked is true) slave?.WriteStringR(adr, str);
                        if (rbReadWrite.IsChecked is true) slave?.WriteStringRW(adr, str);
                    }
                } // lock (RuleRuntime.DataStoreLock)
                MessageBox.Show("成功");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "错误");
            }
        }

        /// <summary>
        /// 解析数值：先按不变文化（保证 "1.5" 永远是 1.5，不受区域设置的小数点影响），
        /// 再退回当前文化（兼容本地习惯用逗号作小数点的用户）。
        /// </summary>
        static bool TryParseNumber(string? text, out double value)
        {
            var s = (text ?? "").Trim();
            value = 0;
            if (s.Length == 0) return false;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        }

        static double ParseNumber(string text)
        {
            if (!TryParseNumber(text, out var value))
                throw new FormatException($"无法解析为数值：{text.Trim()}");
            return value;
        }

        // 浮点→整型统一饱和截断：unchecked 转换会让 40000 变成 -25536
        static short ToInt16(double v) => double.IsNaN(v) ? (short)0
            : v <= short.MinValue ? short.MinValue
            : v >= short.MaxValue ? short.MaxValue : (short)v;
        static ushort ToUInt16(double v) => double.IsNaN(v) ? (ushort)0
            : v <= 0 ? (ushort)0
            : v >= ushort.MaxValue ? ushort.MaxValue : (ushort)v;
        static int ToInt32(double v) => double.IsNaN(v) ? 0
            : v <= int.MinValue ? int.MinValue
            : v >= int.MaxValue ? int.MaxValue : (int)v;
        static uint ToUInt32(double v) => double.IsNaN(v) ? 0u
            : v <= 0 ? 0u
            : v >= uint.MaxValue ? uint.MaxValue : (uint)v;
        static float ToFloat(double v) => double.IsNaN(v) ? 0f
            : v >= float.MaxValue ? float.MaxValue
            : v <= float.MinValue ? float.MinValue : (float)v;
    }
}
