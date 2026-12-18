using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Data;

namespace 通用模拟器
{
    public class HexStringToIntConverter : ConverterBase
    {
        public override object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is int n)
                return n.ToString("X");
            return string.Empty;
        }

        public override object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var text = value?.ToString()?.Trim();
            if (string.IsNullOrEmpty(text))
                return DependencyProperty.UnsetValue;

            if (int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n))
                return n;

            // 不能抛异常：转换异常会沿绑定链向上传播，直接打到输入事件处理里，
            // 轻则整次按键失败、重则变成未处理异常。
            // 返回 UnsetValue 会让 WPF 记录一条验证错误，输入框据此显示红框与提示，
            // 源值保持不变（非法输入不会被当成有效地址）
            return DependencyProperty.UnsetValue;
        }
    }
}
