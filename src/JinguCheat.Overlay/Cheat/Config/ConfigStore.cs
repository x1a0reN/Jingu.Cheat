using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// JinguCheat.Cheats.json 持久化器。
    /// <para>
    /// 路径：<c>&lt;PluginPaths.PluginRoot&gt;/JinguCheat.Cheats.json</c>。
    /// 编码：UTF-8 无 BOM。写入策略：500ms debounce（R23.2）。
    /// 解析失败时回退默认配置并写日志，不阻塞启动（R1.9 / R23.3）。
    /// </para>
    /// <para>
    /// debounce 由调用方驱动：每帧调用一次 <see cref="Tick"/>，store 根据
    /// 注入的 <see cref="Func{Long}"/> 时钟判断是否到 flush 时机。这样可以
    /// 与 <c>CheatManager.Tick</c> 共用同一个 nowMs，避免再开 Timer 线程。
    /// </para>
    /// </summary>
    /// <remarks>
    /// API 与 design.md §12.3 一致：
    /// <list type="bullet">
    /// <item><see cref="Load"/> 启动时调用一次</item>
    /// <item><see cref="MarkDirty"/> 任意 module 状态变化后调用，500ms 内 flush</item>
    /// <item><see cref="Flush"/> 立即落盘</item>
    /// <item><see cref="Import"/> / <see cref="Export"/> 读写任意路径</item>
    /// <item><see cref="ResetAll"/> 重置为默认配置并标脏</item>
    /// </list>
    /// 本任务（5.2）只实现单文件持久化与导入导出；profile 切换、schema 迁移分别由
    /// 任务 5.3 / 5.4 在 <c>ProfileManager</c> / <c>ConfigMigrator</c> 中追加。
    /// </remarks>
    public sealed partial class ConfigStore : IDisposable
    {
        /// <summary>主配置文件名（位于 <c>PluginPaths.PluginRoot</c> 下）。</summary>
        public const string DefaultFileName = "JinguCheat.Cheats.json";

        /// <summary>默认 debounce 时长（毫秒），见 R23.2。</summary>
        public const int DefaultDebounceMs = 500;

        // ---- 依赖与状态 ----------------------------------------------------
        private readonly string _filePath;
        private readonly Bootstrap.TaggedLogger _log;
        private readonly Func<long> _now;
        private readonly int _debounceMs;
        private readonly object _sync = new object();

        private CheatConfig _config;
        private bool _isDirty;
        private long _dirtyAtMs;

        /// <summary>
        /// 构造函数。
        /// </summary>
        /// <param name="filePath">配置文件绝对路径，通常为 <c>PluginPaths.PluginRoot/JinguCheat.Cheats.json</c>。</param>
        /// <param name="log">日志器，可为 null（测试场景）。</param>
        /// <param name="nowProvider">
        /// 时钟回调，返回单调毫秒数。null 时默认使用 <see cref="Environment.TickCount"/>。
        /// 注入是为了让单元测试能精确控制 debounce 行为。
        /// </param>
        /// <param name="debounceMs">debounce 时长，默认 <see cref="DefaultDebounceMs"/>。</param>
        public ConfigStore(
            string filePath,
            Bootstrap.TaggedLogger log = null,
            Func<long> nowProvider = null,
            int debounceMs = DefaultDebounceMs)
        {
            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentNullException(nameof(filePath));

            _filePath = filePath;
            _log = log;
            _now = nowProvider ?? DefaultNowProvider;
            _debounceMs = debounceMs < 0 ? 0 : debounceMs;
            _config = new CheatConfig();
        }

        /// <summary>当前配置文件路径。</summary>
        public string FilePath => _filePath;

        /// <summary>当前生效的配置（始终非 null）。</summary>
        public CheatConfig Current
        {
            get { lock (_sync) return _config; }
        }

        /// <summary>是否有待落盘的变更（debounce 未到期）。</summary>
        public bool IsDirty
        {
            get { lock (_sync) return _isDirty; }
        }

        /// <summary>
        /// 从 <see cref="FilePath"/> 读取配置。
        /// <list type="bullet">
        /// <item>文件不存在 / 解析失败 / 校验失败：回退默认配置并写日志，不抛异常。</item>
        /// <item>UTF-8 BOM 自动剥离。</item>
        /// </list>
        /// </summary>
        public void Load()
        {
            CheatConfig loaded = null;
            try
            {
                if (!File.Exists(_filePath))
                {
                    loaded = new CheatConfig();
                }
                else
                {
                    byte[] bytes = File.ReadAllBytes(_filePath);
                    string json = DecodeUtf8WithoutBom(bytes);

                    object root;
                    try
                    {
                        root = MiniJson.Deserialize(json);
                    }
                    catch (Exception parseEx)
                    {
                        _log?.Exception("ConfigStore.Load 解析失败，回退默认配置: " + _filePath, parseEx);
                        ConfigMigrator.BackupCorruptFile(_filePath, _log);
                        loaded = new CheatConfig();
                        SetConfigUnsafe(loaded, markDirty: false);
                        return;
                    }

                    // schema 升级：MiniJson 解析得到的根节点必为 IDictionary<string, object>。
                    // 失败 → 备份 + 默认配置（R23.7）。
                    if (root is IDictionary<string, object> dict)
                    {
                        try
                        {
                            ConfigMigrator.Migrate(dict, _log);
                            root = dict;
                        }
                        catch (Exception migrateEx)
                        {
                            _log?.Exception("ConfigStore.Load schema 迁移失败，回退默认配置: " + _filePath, migrateEx);
                            ConfigMigrator.BackupCorruptFile(_filePath, _log);
                            loaded = new CheatConfig();
                            SetConfigUnsafe(loaded, markDirty: false);
                            return;
                        }
                    }

                    loaded = ConfigSerializer.FromObjectTree(root) ?? new CheatConfig();

                    var validation = loaded.Validate();
                    if (!validation.IsValid)
                    {
                        _log?.Warning("ConfigStore.Load schema 校验失败，回退默认配置: "
                                      + string.Join("; ", validation.Errors));
                        loaded = new CheatConfig();
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Exception("ConfigStore.Load 异常，回退默认配置: " + _filePath, ex);
                loaded = new CheatConfig();
            }

            SetConfigUnsafe(loaded ?? new CheatConfig(), markDirty: false);
        }

        /// <summary>
        /// 标记有变更，<see cref="DefaultDebounceMs"/> 之后由 <see cref="Tick"/> 调度 <see cref="Flush"/>。
        /// 多次 <see cref="MarkDirty"/> 会刷新计时器（典型 debounce 语义）。
        /// </summary>
        public void MarkDirty()
        {
            lock (_sync)
            {
                _isDirty = true;
                _dirtyAtMs = _now();
            }
        }

        /// <summary>
        /// 由调度器（典型为 <c>CheatManager.Tick</c>）每帧调用，驱动 debounce flush。
        /// </summary>
        /// <param name="nowMs">当前单调毫秒数，传 0 表示使用注入的时钟。</param>
        public void Tick(long nowMs = 0)
        {
            bool shouldFlush = false;
            lock (_sync)
            {
                if (_isDirty)
                {
                    long now = nowMs == 0 ? _now() : nowMs;
                    if (now - _dirtyAtMs >= _debounceMs)
                    {
                        shouldFlush = true;
                        _isDirty = false;
                    }
                }
            }
            if (shouldFlush) Flush();
        }

        /// <summary>
        /// 立即落盘。无论是否 dirty 都执行，使用 UTF-8 无 BOM、原子 rename。
        /// </summary>
        /// <returns>true 表示写入成功。</returns>
        public bool Flush()
        {
            CheatConfig snapshot;
            lock (_sync)
            {
                snapshot = _config?.Clone() ?? new CheatConfig();
                _isDirty = false;
            }

            try
            {
                byte[] bytes = EncodeJsonWithoutBom(snapshot);
                AtomicWrite(_filePath, bytes);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Exception("ConfigStore.Flush 失败: " + _filePath, ex);
                return false;
            }
        }

        /// <summary>
        /// 从外部路径导入配置。校验通过则覆盖当前配置并标脏（500ms 内自动 flush 到主文件）。
        /// </summary>
        /// <param name="path">外部 JSON 文件绝对路径。</param>
        /// <returns>true 表示导入成功。</returns>
        public bool Import(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                _log?.Warning("ConfigStore.Import 路径为空");
                return false;
            }

            try
            {
                if (!File.Exists(path))
                {
                    _log?.Warning("ConfigStore.Import 文件不存在: " + path);
                    return false;
                }

                byte[] bytes = File.ReadAllBytes(path);
                string json = DecodeUtf8WithoutBom(bytes);
                object root = MiniJson.Deserialize(json);
                var imported = ConfigSerializer.FromObjectTree(root);
                if (imported == null)
                {
                    _log?.Warning("ConfigStore.Import 反序列化得到空对象: " + path);
                    return false;
                }

                var validation = imported.Validate();
                if (!validation.IsValid)
                {
                    _log?.Warning("ConfigStore.Import schema 校验失败: "
                                  + string.Join("; ", validation.Errors));
                    return false;
                }

                SetConfigUnsafe(imported, markDirty: true);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Exception("ConfigStore.Import 异常: " + path, ex);
                return false;
            }
        }

        /// <summary>
        /// 把当前配置导出到外部路径（UTF-8 无 BOM、原子 rename，与主文件相同语义）。
        /// </summary>
        /// <param name="path">目标 JSON 文件绝对路径。</param>
        /// <returns>true 表示导出成功。</returns>
        public bool Export(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                _log?.Warning("ConfigStore.Export 路径为空");
                return false;
            }

            try
            {
                CheatConfig snapshot;
                lock (_sync) snapshot = _config?.Clone() ?? new CheatConfig();
                byte[] bytes = EncodeJsonWithoutBom(snapshot);
                AtomicWrite(path, bytes);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Exception("ConfigStore.Export 异常: " + path, ex);
                return false;
            }
        }

        /// <summary>
        /// 重置为默认配置并标脏。调用方（典型为 <c>ConfigStoreModule</c>）需自行做二次确认。
        /// </summary>
        public void ResetAll()
        {
            SetConfigUnsafe(new CheatConfig(), markDirty: true);
        }

        /// <summary>
        /// 释放：若有未 flush 的变更则强制写一次，避免重启后丢失最近一次操作。
        /// </summary>
        public void Dispose()
        {
            bool needFlush;
            lock (_sync)
            {
                needFlush = _isDirty;
                _isDirty = false;
            }
            if (needFlush)
            {
                try { Flush(); }
                catch (Exception ex) { _log?.Exception("ConfigStore.Dispose flush 异常", ex); }
            }
        }

        // ---- 内部辅助 -----------------------------------------------------

        private void SetConfigUnsafe(CheatConfig config, bool markDirty)
        {
            lock (_sync)
            {
                _config = config ?? new CheatConfig();
                if (markDirty)
                {
                    _isDirty = true;
                    _dirtyAtMs = _now();
                }
            }
        }

        private static string DecodeUtf8WithoutBom(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            int start = 0;
            // UTF-8 BOM = 0xEF 0xBB 0xBF
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                start = 3;
            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }

        private static byte[] EncodeJsonWithoutBom(CheatConfig cfg)
        {
            object tree = ConfigSerializer.ToObjectTree(cfg);
            string json = MiniJson.Serialize(tree);
            // Encoding.UTF8.GetBytes 默认不写 BOM；BOM 仅在使用 UTF8Encoding(true) 或
            // StreamWriter 默认 ctor 时才会写入，这里直接用静态实例确保无 BOM。
            return Encoding.UTF8.GetBytes(json);
        }

        /// <summary>
        /// 原子写：<c>.tmp</c> → 删旧 → rename 到目标。
        /// 单步失败直接抛出由调用方捕获。
        /// </summary>
        private static void AtomicWrite(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string tempPath = path + ".tmp";

            // 1. 写 tmp
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
            }

            // 2. 删旧 + rename：File.Move 在目标存在时会抛 IOException，先清理。
            //    Unity China 精简 mscorlib 中 File.Replace 不一定可用，这里走 delete + move。
            try
            {
                if (File.Exists(path)) File.Delete(path);
                File.Move(tempPath, path);
            }
            catch
            {
                // 兜底：尝试直接覆盖（极端情况下 .tmp 已生成但 rename 失败）。
                // 这里采用 FileMode.Create 替换主文件；最坏情况 .tmp 残留，等待下次启动覆盖。
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private static long DefaultNowProvider()
        {
            // 使用 DateTime.UtcNow.Ticks / TicksPerMillisecond 而不是 Environment.TickCount，
            // 后者 32 位会回绕；前者单调 64 位毫秒，足以承担 debounce 比较。
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }
    }
}
