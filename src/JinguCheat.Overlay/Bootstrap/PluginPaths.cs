using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 插件运行时路径工具。
    /// <para>
    /// 仅依赖 mscorlib 中已确认存在于 Unity China 精简运行时的 API：
    /// <c>Assembly.Location</c>、<c>Assembly.CodeBase</c>、<c>Path.GetDirectoryName</c>、
    /// <c>AppDomain.CurrentDomain.BaseDirectory</c>。<b>不使用</b>
    /// <c>UriBuilder</c> / <c>Uri.UnescapeDataString</c>（已确认在 China 版被 strip）。
    /// </para>
    /// </summary>
    public static class PluginPaths
    {
        private static string _pluginRoot;
        private static string _gameRoot;

        /// <summary>当前插件 DLL 所在目录。</summary>
        public static string PluginRoot
        {
            get
            {
                if (_pluginRoot == null)
                {
                    string asmPath = null;
                    try
                    {
                        var asm = typeof(PluginPaths).Assembly;
                        asmPath = asm.Location;
                        if (string.IsNullOrEmpty(asmPath))
                        {
                            // Mono 嵌入加载的程序集 Location 偶尔为空，回退到 CodeBase
                            var codeBase = asm.CodeBase;
                            if (!string.IsNullOrEmpty(codeBase))
                                asmPath = FileUriToLocalPath(codeBase);
                        }
                    }
                    catch
                    {
                        asmPath = null;
                    }

                    try
                    {
                        _pluginRoot = string.IsNullOrEmpty(asmPath)
                            ? AppDomain.CurrentDomain.BaseDirectory
                            : Path.GetDirectoryName(asmPath);
                    }
                    catch
                    {
                        _pluginRoot = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
                    }
                }
                return _pluginRoot;
            }
        }

        /// <summary>游戏根目录（JinGu.exe 所在目录）。</summary>
        public static string GameRoot
        {
            get
            {
                if (_gameRoot == null)
                {
                    try { _gameRoot = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory; }
                    catch { _gameRoot = Environment.CurrentDirectory; }
                }
                return _gameRoot;
            }
        }

        public static string ConfigFile => Path.Combine(PluginRoot, "JinguCheat.cfg");
        public static string LogFile    => Path.Combine(PluginRoot, "JinguCheat.log");
        public static string WebUIDirectory => Path.Combine(PluginRoot, "WebUI");

        /// <summary>
        /// 把 <c>file:///D:/Games/JinGu/JinguCheat/JinguCheat.Overlay.dll</c> 之类的
        /// codeBase URI 转换为本地路径，不依赖 <see cref="UriBuilder"/>。
        /// </summary>
        internal static string FileUriToLocalPath(string codeBase)
        {
            if (string.IsNullOrEmpty(codeBase)) return string.Empty;

            string s = codeBase;
            // 剥离 "file://" 前缀（兼容 file:/// 和 file://host/）
            if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
            else if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("file:/", StringComparison.OrdinalIgnoreCase))  s = s.Substring(6);

            s = PercentDecode(s);
            // 统一斜杠
            s = s.Replace('/', '\\');
            return s;
        }

        /// <summary>
        /// 极简 percent-decode，避开被 strip 的 Uri.UnescapeDataString。
        /// 仅处理 ASCII 范围 + UTF-8 多字节序列。
        /// </summary>
        private static string PercentDecode(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('%') < 0) return s;

            var bytes = new byte[s.Length];
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '%' && i + 2 < s.Length)
                {
                    int hi = HexVal(s[i + 1]);
                    int lo = HexVal(s[i + 2]);
                    if (hi >= 0 && lo >= 0)
                    {
                        bytes[n++] = (byte)((hi << 4) | lo);
                        i += 2;
                        continue;
                    }
                }
                // 非 % 字符：直接按 char 写入（ASCII 安全；非 ASCII 走 UTF-8 编码）
                if (c < 0x80) bytes[n++] = (byte)c;
                else
                {
                    var enc = Encoding.UTF8.GetBytes(new[] { c });
                    foreach (var b in enc) bytes[n++] = b;
                }
            }
            return Encoding.UTF8.GetString(bytes, 0, n);
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }
}
