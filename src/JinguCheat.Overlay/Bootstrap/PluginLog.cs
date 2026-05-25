using System;
using System.IO;
using System.Text;
using System.Threading;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 极简文件日志器，替代 BepInEx ManualLogSource。
    /// <para>
    /// 仅依赖 <see cref="FileStream"/> + <see cref="Encoding.UTF8.GetBytes(string)"/>，
    /// 这两个 API 在 Unity China 精简版 mscorlib 中均可用，
    /// 不依赖 <c>File.WriteAllText / File.AppendAllText / StreamWriter</c> 等
    /// 已确认被 strip 的入口（参见根目录 DeploymentIssues.md）。
    /// </para>
    /// <para>
    /// 线程安全：内部使用 <see cref="object"/> 锁串行化写入。
    /// 异常吞噬：任何写入失败均不会向调用方抛出，避免影响游戏进程。
    /// </para>
    /// </summary>
    public static class PluginLog
    {
        public enum Level
        {
            Debug = 0,
            Info = 1,
            Warning = 2,
            Error = 3
        }

        private static readonly object _sync = new object();
        private static string _logPath;
        private static Level _minLevel = Level.Info;
        private static bool _initialized;

        /// <summary>初始化日志，指定输出文件路径与最低记录级别。</summary>
        public static void Initialize(string logPath, Level minLevel = Level.Info)
        {
            lock (_sync)
            {
                _logPath = logPath;
                _minLevel = minLevel;
                _initialized = true;

                try
                {
                    var dir = Path.GetDirectoryName(logPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    // 启动时清空旧日志（保留单次会话内容即可，便于排错）
                    using (var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        var header = Encoding.UTF8.GetBytes($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] JinguCheat log session start\r\n");
                        fs.Write(header, 0, header.Length);
                    }
                }
                catch
                {
                    // 日志初始化失败不阻塞插件加载
                }
            }
        }

        public static void Debug(string source, string message) => Write(Level.Debug, source, message);
        public static void Info(string source, string message) => Write(Level.Info, source, message);
        public static void Warning(string source, string message) => Write(Level.Warning, source, message);
        public static void Error(string source, string message) => Write(Level.Error, source, message);

        public static void Exception(string source, string message, Exception ex)
        {
            if (ex == null)
            {
                Write(Level.Error, source, message);
                return;
            }

            var sb = new StringBuilder();
            sb.Append(message);
            sb.Append(" [").Append(ex.GetType().Name).Append("] ").Append(ex.Message);
            if (!string.IsNullOrEmpty(ex.StackTrace))
            {
                sb.Append("\r\n").Append(ex.StackTrace);
            }
            Write(Level.Error, source, sb.ToString());
        }

        private static void Write(Level level, string source, string message)
        {
            if (!_initialized || level < _minLevel)
                return;

            string line;
            try
            {
                line = string.Format(
                    "[{0:HH:mm:ss.fff}] [{1,-5}] [{2}] {3}\r\n",
                    DateTime.Now,
                    level.ToString().ToUpperInvariant(),
                    source ?? "JinguCheat",
                    message ?? string.Empty);
            }
            catch
            {
                return;
            }

            byte[] bytes;
            try { bytes = Encoding.UTF8.GetBytes(line); }
            catch { return; }

            // 同时写一份到 UnityEngine.Debug，方便用 Player.log 排错
            try
            {
                switch (level)
                {
                    case Level.Warning: UnityEngine.Debug.LogWarning("[JinguCheat] " + line); break;
                    case Level.Error:   UnityEngine.Debug.LogError("[JinguCheat] " + line); break;
                    default:            UnityEngine.Debug.Log("[JinguCheat] " + line); break;
                }
            }
            catch
            {
                // Unity Debug 不可用（极早期注入阶段）也不影响落盘
            }

            lock (_sync)
            {
                try
                {
                    using (var fs = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                }
                catch
                {
                    // 落盘失败静默
                }
            }
        }
    }

    /// <summary>带固定来源标签的日志包装。复用于全局静态字段。</summary>
    public sealed class TaggedLogger
    {
        private readonly string _source;
        public TaggedLogger(string source) { _source = source; }
        public void Debug(string message) => PluginLog.Debug(_source, message);
        public void Info(string message) => PluginLog.Info(_source, message);
        public void Warning(string message) => PluginLog.Warning(_source, message);
        public void Error(string message) => PluginLog.Error(_source, message);
        public void Exception(string message, Exception ex) => PluginLog.Exception(_source, message, ex);

        // 兼容旧 BepInEx ManualLogSource 命名，避免大面积改动调用点
        public void LogDebug(object message) => PluginLog.Debug(_source, message?.ToString() ?? string.Empty);
        public void LogInfo(object message) => PluginLog.Info(_source, message?.ToString() ?? string.Empty);
        public void LogWarning(object message) => PluginLog.Warning(_source, message?.ToString() ?? string.Empty);
        public void LogError(object message) => PluginLog.Error(_source, message?.ToString() ?? string.Empty);
    }
}
