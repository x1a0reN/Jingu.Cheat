using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace JinguCheat.Overlay.Cheat.Config
{
    /// <summary>
    /// JinguCheat.Cheats.json 的 schema 升级器。
    /// <para>
    /// 设计参考 design.md §12.4：
    /// <list type="number">
    /// <item>读取根 dict 中的 <c>schemaVersion</c> 字段（缺失或非数字视为 v0）。</item>
    /// <item>循环调用 <c>MigrateVnToVn1</c>，逐版本递增直到达到 <see cref="CheatConfig.CurrentSchemaVersion"/>。</item>
    /// <item>缺少对应迁移步骤、或来源版本高于当前版本时抛 <see cref="InvalidOperationException"/>。</item>
    /// <item>调用方（<see cref="ConfigStore.Load"/>）捕获到异常后用 <see cref="BackupCorruptFile"/>
    /// 把原文件备份为 <c>JinguCheat.Cheats.&lt;yyyyMMdd_HHmmss&gt;.bak.json</c>，
    /// 然后用默认配置启动（R23.7）。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 由于项目使用自研的 <see cref="JinguCheat.Overlay.Cheat.Ipc.MiniJson"/> 而非 Newtonsoft，
    /// 所有"对象树"都以 <see cref="IDictionary{TKey,TValue}"/>（key=<see cref="string"/>，
    /// value=<see cref="object"/>）形式表达，与 design 中伪代码用的 <c>JObject</c> 等价。
    /// </para>
    /// </summary>
    internal static class ConfigMigrator
    {
        /// <summary>备份文件的时间戳格式，与 design.md §12.4 对齐（<c>yyyyMMdd_HHmmss</c>）。</summary>
        public const string BackupTimestampFormat = "yyyyMMdd_HHmmss";

        /// <summary>schemaVersion 字段在 JSON 树中的键名。</summary>
        private const string SchemaVersionKey = "schemaVersion";

        /// <summary>
        /// 把原始 JSON 对象树升级到 <see cref="CheatConfig.CurrentSchemaVersion"/>。
        /// </summary>
        /// <param name="raw">
        /// MiniJson 反序列化得到的对象树根节点（<see cref="Dictionary{TKey,TValue}"/>），
        /// 直接在原 dict 上原地修改并返回同一引用，方便链式调用。
        /// </param>
        /// <param name="log">可选日志器；为 null 时静默。</param>
        /// <returns>同一 <paramref name="raw"/> 引用，<c>schemaVersion</c> 已被刷新到当前版本。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="raw"/> 为 null。</exception>
        /// <exception cref="InvalidOperationException">
        /// 来源版本高于当前版本（前向不兼容），或缺少某一档位的迁移步骤。
        /// </exception>
        public static IDictionary<string, object> Migrate(
            IDictionary<string, object> raw,
            Bootstrap.TaggedLogger log = null)
        {
            if (raw == null) throw new ArgumentNullException(nameof(raw));

            int currentVersion = ReadSchemaVersion(raw);
            int target = CheatConfig.CurrentSchemaVersion;

            if (currentVersion > target)
            {
                throw new InvalidOperationException(
                    "schemaVersion " + currentVersion + " 高于当前修改器支持的版本 " + target +
                    "，疑似来自更新版本的修改器，无法降级。");
            }

            while (currentVersion < target)
            {
                switch (currentVersion)
                {
                    case 0:
                        MigrateV0ToV1(raw, log);
                        break;
                    default:
                        throw new InvalidOperationException(
                            "ConfigMigrator: 缺少 v" + currentVersion +
                            " → v" + (currentVersion + 1) + " 的迁移步骤。");
                }
                currentVersion++;
            }

            // 终态强制写入当前版本号，避免迁移函数忘记自己更新。
            raw[SchemaVersionKey] = (long)target;
            return raw;
        }

        /// <summary>
        /// 把 <paramref name="filePath"/> 复制为同目录下的 <c>&lt;原名&gt;.&lt;时间戳&gt;.bak.json</c>。
        /// 用于迁移 / 解析失败时保留现场，方便用户事后捞回数据。
        /// </summary>
        /// <param name="filePath">原配置文件绝对路径，可不存在（不存在时直接返回 null）。</param>
        /// <param name="log">可选日志器。</param>
        /// <returns>备份文件路径；备份失败或源文件不存在时返回 null。</returns>
        public static string BackupCorruptFile(string filePath, Bootstrap.TaggedLogger log = null)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                log?.Warning("ConfigMigrator.BackupCorruptFile 路径为空，跳过。");
                return null;
            }
            if (!File.Exists(filePath))
            {
                log?.Info("ConfigMigrator.BackupCorruptFile 源文件不存在，跳过: " + filePath);
                return null;
            }

            string dir = Path.GetDirectoryName(filePath);
            // 文件名形如 JinguCheat.Cheats.json → 取出"主名"（不含 .json 扩展）。
            // 注意 Path.GetFileNameWithoutExtension 只剥最后一个扩展，得到 "JinguCheat.Cheats"。
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string timestamp = DateTime.Now.ToString(BackupTimestampFormat, CultureInfo.InvariantCulture);
            string backupName = baseName + "." + timestamp + ".bak.json";
            string backupPath = string.IsNullOrEmpty(dir) ? backupName : Path.Combine(dir, backupName);

            try
            {
                // 同一秒内多次备份可能撞名，附加序号兜底。
                int suffix = 1;
                string finalPath = backupPath;
                while (File.Exists(finalPath) && suffix < 1000)
                {
                    string altName = baseName + "." + timestamp + "_" + suffix + ".bak.json";
                    finalPath = string.IsNullOrEmpty(dir) ? altName : Path.Combine(dir, altName);
                    suffix++;
                }

                File.Copy(filePath, finalPath, overwrite: false);
                log?.Warning("ConfigMigrator: 已把损坏配置备份到 " + finalPath);
                return finalPath;
            }
            catch (Exception ex)
            {
                log?.Exception("ConfigMigrator.BackupCorruptFile 失败: " + backupPath, ex);
                return null;
            }
        }

        // ---- 迁移步骤 -------------------------------------------------------

        /// <summary>
        /// v0 → v1：把无版本字段或 <c>schemaVersion = 0</c> 的旧配置升级为当前 v1 schema。
        /// <para>
        /// 当前 v1 是首版正式 schema，所有缺省字段在 <see cref="ConfigSerializer.FromObjectTree"/>
        /// 内部已有兜底（自动补 default profile、夹断 active profile 等），
        /// 因此 v0 → v1 仅需把版本号刷成 1，其余结构修复留给序列化器即可。
        /// </para>
        /// <para>
        /// 占位实现：未来 schema 演进引入新字段时，应把 v0 → v1 的语义固化到这里
        /// （例如把旧字段名改写、补齐枚举默认值），之后再追加 v1 → v2 等新分支。
        /// </para>
        /// </summary>
        private static void MigrateV0ToV1(IDictionary<string, object> raw, Bootstrap.TaggedLogger log)
        {
            raw[SchemaVersionKey] = 1L;
            log?.Info("ConfigMigrator: 配置 schema v0 → v1（占位升级，无字段重写）。");
        }

        // ---- 私有辅助 -------------------------------------------------------

        /// <summary>
        /// 容忍多种数字类型读取 <c>schemaVersion</c>。
        /// 缺失、null、解析失败均返回 0（视为 v0）。
        /// </summary>
        private static int ReadSchemaVersion(IDictionary<string, object> raw)
        {
            if (!raw.TryGetValue(SchemaVersionKey, out var v) || v == null) return 0;
            switch (v)
            {
                case long l: return l > int.MaxValue ? int.MaxValue : (l < int.MinValue ? int.MinValue : (int)l);
                case int i: return i;
                case double d: return (int)d;
                case float f: return (int)f;
                case string s:
                    return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
                default:
                    try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
                    catch { return 0; }
            }
        }
    }
}
