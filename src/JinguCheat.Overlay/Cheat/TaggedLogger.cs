using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 按日期切分的标签日志，路径 <c>&lt;PluginPaths.PluginRoot&gt;/Logs/JinguCheat.Cheats.&lt;yyyyMMdd&gt;.log</c>。
    /// 详见 design.md §"日志切分与清理" 与 R24.5。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description>启动期 <see cref="Initialize"/> 扫描日志目录，删除 mtime 早于 7 天前的文件（含 <c>.N</c> 滚动后缀）。</description></item>
    /// <item><description>单文件超过 <see cref="MaxFileSizeBytes"/>（默认 50MB）时按 <c>.1</c> <c>.2</c> 顺位滚动。</description></item>
    /// <item><description>若未调用 <see cref="Initialize"/> 或目录创建失败，所有方法静默丢弃 —— 与 xUnit 等无 Unity 程序集的环境兼容。</description></item>
    /// <item><description>本类的多个实例（按 tag 区分）共享同一份输出目录与互斥锁，与游戏内"一个 Logs 目录"语义一致。</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    public sealed partial class TaggedLogger
    {
        // ---- 可调常量（internal 供测试覆盖，生产路径不写）----------------------

        /// <summary>单文件滚动阈值，默认 50MB。测试可改成更小值以避免真写 50MB。</summary>
        internal static long MaxFileSizeBytes = 50L * 1024 * 1024;

        /// <summary>保留天数，默认 7 天。早于该天数的日志在 <see cref="Initialize"/> 时删除。</summary>
        internal static int RetentionDays = 7;

        /// <summary>滚动后缀的最大编号（<c>.1</c> .. <c>.MaxRollIndex</c>）；超过后最老的滚动文件会被覆盖式丢弃。</summary>
        internal static int MaxRollIndex = 9;

        // ---- 状态 ---------------------------------------------------------

        // 全部为静态：本类的多个实例（按 tag 区分）共享同一份输出目录与互斥锁。
        private static readonly object _writeSync = new object();
        private static string _logDir;
        private static bool _initialized;

        // 实例字段：来源标签，写入每行的 `[tag]` 段。
        private readonly string _tag;

        // 文件名前缀，与清理 / 滚动逻辑共享，便于单元测试用 file_search 风格匹配。
        private const string FileNamePrefix = "JinguCheat.Cheats.";
        private const string FileNameSuffix = ".log";

        // ---- 构造 ---------------------------------------------------------

        /// <summary>构造默认实例（来源标签为 <c>JinguCheat.Cheats</c>）。</summary>
        public TaggedLogger() : this("JinguCheat.Cheats") { }

        /// <summary>构造自定义来源标签的日志器。</summary>
        public TaggedLogger(string tag)
        {
            _tag = string.IsNullOrEmpty(tag) ? "JinguCheat.Cheats" : tag;
        }

        // ---- 初始化 -------------------------------------------------------

        /// <summary>
        /// 设置日志输出目录（通常为 <c>&lt;PluginPaths.PluginRoot&gt;/Logs</c>），并执行启动期清理。
        /// 之后所有 <see cref="Info"/> / <see cref="Warning"/> / <see cref="Error"/> /
        /// <see cref="Exception"/> 调用按日期写入 <c>JinguCheat.Cheats.&lt;yyyyMMdd&gt;.log</c>。
        /// 在调用本方法之前，所有日志方法会静默丢弃。
        /// </summary>
        public static void Initialize(string logDir)
        {
            if (string.IsNullOrEmpty(logDir)) return;
            try
            {
                if (!Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }
                _logDir = logDir;
                _initialized = true;
            }
            catch
            {
                // 目录创建失败不阻塞业务路径，保持未初始化状态即可
                return;
            }

            // 启动期清理 7 天前的日志（含滚动后缀）。失败静默：清理失败不应阻塞业务。
            try
            {
                CleanupOldLogs(_logDir, DateTime.Now);
            }
            catch
            {
                // ignore
            }
        }

        // ---- 公开 API -----------------------------------------------------

        /// <summary>记录信息日志。</summary>
        public void Info(string message) => Write("INFO ", message, null);

        /// <summary>记录警告日志。</summary>
        public void Warning(string message) => Write("WARN ", message, null);

        /// <summary>记录错误日志。</summary>
        public void Error(string message) => Write("ERROR", message, null);

        /// <summary>记录异常日志，带堆栈。</summary>
        public void Exception(string message, Exception ex) => Write("ERROR", message, ex);

        // ---- 内部：写入 + 滚动 -------------------------------------------

        private void Write(string level, string message, Exception ex)
        {
            // 未初始化即静默丢弃：避免触发 PluginLog 的 Unity 依赖。
            if (!_initialized || _logDir == null) return;

            string line;
            try
            {
                var sb = new StringBuilder(128);
                sb.Append('[').Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("] [");
                sb.Append(level).Append("] [").Append(_tag).Append("] ");
                sb.Append(message ?? string.Empty);
                if (ex != null)
                {
                    sb.Append(" [").Append(ex.GetType().Name).Append("] ").Append(ex.Message);
                    if (!string.IsNullOrEmpty(ex.StackTrace))
                    {
                        sb.Append("\r\n").Append(ex.StackTrace);
                    }
                }
                sb.Append("\r\n");
                line = sb.ToString();
            }
            catch
            {
                return;
            }

            byte[] bytes;
            try { bytes = Encoding.UTF8.GetBytes(line); }
            catch { return; }

            string path;
            try { path = Path.Combine(_logDir, FileNamePrefix + DateTime.Now.ToString("yyyyMMdd") + FileNameSuffix); }
            catch { return; }

            lock (_writeSync)
            {
                try
                {
                    // 滚动：写入前判断当前文件加上本次写入是否会越过阈值。
                    // 选择"先滚后写"避免极端情况单条日志后导致下次写入再触发滚动产生跨文件半行。
                    long currentSize = 0;
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists) currentSize = fi.Length;
                    }
                    catch { currentSize = 0; }

                    if (currentSize > 0 && currentSize + bytes.Length > MaxFileSizeBytes)
                    {
                        try { RollOver(path); }
                        catch { /* 滚动失败仍尝试追加写入 */ }
                    }

                    using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                }
                catch
                {
                    // 落盘失败静默：不让日志反咬业务路径
                }
            }
        }

        /// <summary>
        /// 按 <c>.1 .. .MaxRollIndex</c> 顺位滚动：
        /// <c>foo.log.(N-1) → foo.log.N</c>，最后 <c>foo.log → foo.log.1</c>。
        /// 超过 <see cref="MaxRollIndex"/> 的最老文件会被覆盖丢弃。
        /// </summary>
        private static void RollOver(string activePath)
        {
            // 从最大编号往下推，留出 .1 给当前文件。
            for (int i = MaxRollIndex; i >= 1; i--)
            {
                string from = activePath + "." + (i - 1).ToString();
                string to = activePath + "." + i.ToString();

                // i==1 时 from == activePath + ".0" 不存在，特殊处理：
                if (i == 1)
                {
                    from = activePath;
                }

                if (!File.Exists(from)) continue;

                try
                {
                    if (File.Exists(to)) File.Delete(to);
                    File.Move(from, to);
                }
                catch
                {
                    // 单步失败不影响后续步骤
                }
            }
        }

        // ---- 内部：启动期清理 -------------------------------------------

        // 文件名匹配：JinguCheat.Cheats.<yyyyMMdd>.log 或 JinguCheat.Cheats.<yyyyMMdd>.log.<N>
        private static readonly Regex LogFileRegex = new Regex(
            @"^JinguCheat\.Cheats\.\d{8}\.log(?:\.\d+)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// 删除 <paramref name="logDir"/> 下 mtime 早于 <c>now - <see cref="RetentionDays"/></c> 的日志文件。
        /// 只匹配本插件命名格式（<c>JinguCheat.Cheats.YYYYMMDD.log[.N]</c>），其他文件不动。
        /// </summary>
        internal static void CleanupOldLogs(string logDir, DateTime now)
        {
            if (string.IsNullOrEmpty(logDir) || !Directory.Exists(logDir)) return;

            DateTime threshold = now.AddDays(-RetentionDays);

            string[] files;
            try { files = Directory.GetFiles(logDir, FileNamePrefix + "*"); }
            catch { return; }

            foreach (var file in files)
            {
                try
                {
                    string name = Path.GetFileName(file);
                    if (!LogFileRegex.IsMatch(name)) continue;

                    DateTime mtime = File.GetLastWriteTime(file);
                    if (mtime < threshold)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 单文件失败不影响其他
                }
            }
        }

        // ---- 内部：测试钩子 ---------------------------------------------

        /// <summary>仅供测试：重置静态状态，让多个 test 之间互不污染。</summary>
        internal static void ResetForTests()
        {
            lock (_writeSync)
            {
                _logDir = null;
                _initialized = false;
                MaxFileSizeBytes = 50L * 1024 * 1024;
                RetentionDays = 7;
                MaxRollIndex = 9;
            }
        }

        /// <summary>仅供测试：返回当前激活的日志目录。</summary>
        internal static string LogDirectoryForTests => _logDir;
    }
}
