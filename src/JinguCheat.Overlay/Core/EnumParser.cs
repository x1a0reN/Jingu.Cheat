using System;

namespace JinguCheat.Overlay.Core
{
    /// <summary>
    /// 枚举解析工具类。
    /// 提供通用的枚举名称解析功能，支持大小写不敏感匹配和默认值回退。
    /// </summary>
    public static class EnumParser
    {
        /// <summary>
        /// 通用枚举解析方法。
        /// 有效的枚举名称（大小写不敏感）返回对应枚举值，无效名称回退为指定默认值。
        /// </summary>
        /// <typeparam name="T">枚举类型</typeparam>
        /// <param name="name">枚举名称字符串</param>
        /// <param name="defaultValue">解析失败时的默认值</param>
        /// <returns>解析后的枚举值</returns>
        public static T Parse<T>(string name, T defaultValue) where T : struct, Enum
        {
            if (string.IsNullOrEmpty(name))
            {
                return defaultValue;
            }

            // 不能用 Enum.TryParse —— Unity China 精简 mscorlib 把它 strip 掉了。
            // Enum.Parse(typeof(T), string, bool) 还在，自己包一层。
            T result;
            try
            {
                var boxed = Enum.Parse(typeof(T), name, true);
                if (boxed == null) return defaultValue;
                result = (T)boxed;
            }
            catch
            {
                return defaultValue;
            }

            // 验证解析结果确实对应一个已定义的枚举名称，
            // 且输入不是纯数字（排除数字到枚举值的隐式转换）
            if (Enum.IsDefined(typeof(T), result) && !IsNumericString(name))
            {
                return result;
            }

            return defaultValue;
        }

        /// <summary>
        /// 判断字符串是否为纯数字（可能带正负号）。
        /// 会先 Trim 空白与控制字符，因为 <see cref="Enum.Parse(Type, string, bool)"/> 自身会忽略
        /// 首尾空白（含 \n / \r / \t 等），导致 "  0\n  " 实际被当作 "0" 解析为枚举的数值，
        /// 这种情况也属于"输入是数字"，应当回退到默认值。
        /// </summary>
        private static bool IsNumericString(string s)
        {
            if (string.IsNullOrEmpty(s))
                return false;

            // 与 Enum.Parse 的行为对齐：先 Trim,使 " 0\n " 也判为 numeric。
            s = s.Trim();
            if (s.Length == 0) return false;

            int start = 0;
            if (s[0] == '-' || s[0] == '+')
                start = 1;

            if (start >= s.Length)
                return false;

            for (int i = start; i < s.Length; i++)
            {
                if (!char.IsDigit(s[i]))
                    return false;
            }

            return true;
        }
    }
}
