using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 存档管理模块 <c>save-manager</c>。详见 design.md §M21 与 requirements.md R21.1–R21.9 / R1.6 / R1.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>AvailableIn = All ∪ Menu</b>：Menu 状态下也允许列存档 / 备份 / 编辑，
    ///     这样玩家在主菜单不进入存档也能管理。Boot 阶段（SaveManager 单例尚未就绪）排除。</description></item>
    /// <item><description><b>文件操作不依赖单例</b>：备份 / 导入 / 导出 / 编辑 leader 全部走 <see cref="System.IO"/>，
    ///     即使 <c>SaveManager.Instance == null</c> 也能跑通；只有 <c>quick-save</c> /
    ///     <c>fixed-save</c> / <c>list-saves</c> / <c>delete</c> 需要游戏单例就位。</description></item>
    /// <item><description><b>导入校验</b>（R21.6）：拒绝大小不在 [<see cref="MinImportSizeBytes"/>,
    ///     <see cref="MaxImportSizeBytes"/>] 区间或前 <see cref="ImportMagicLength"/> 字节非
    ///     <see cref="ImportMagicBytes"/>（默认 <c>{"m</c>，明文 JSON 起始）的文件。</description></item>
    /// <item><description><b>编辑 leader</b>（R21.8）：只支持明文 JSON。<see cref="MiniJson"/> 解析失败 →
    ///     视为加密存档 → 返回只读结果并 toast 提示，不抛异常。</description></item>
    /// <item><description><b>备份目录大小预警</b>（R21.9）：每次备份后扫描 <see cref="GetBackupDirectory"/>，
    ///     大小超过 <see cref="BackupSizeWarnBytes"/>（500MB）通过 toast 提示用户清理；
    ///     提示节流到 1 分钟一次，避免连续多次备份淹没事件流。</description></item>
    /// <item><description><b>自动备份 hook</b>（R1.6）：实现 <see cref="IMenuToFieldHook"/>，由
    ///     <see cref="CheatManager.TransitionTo"/> 在 Menu→Field 边沿调用，把当前 m_path
    ///     指向的存档复制一份到 SaveBackup 目录；备份失败仅写日志 + toast 警告，不阻塞读档流程。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// 测试友好性：所有外部接触点（<c>GameRoot</c> 路径、当前时间）都通过 internal 钩子注入，
    /// 单元测试可在临时目录走完整链路而不污染真实游戏目录。
    /// </para>
    /// </remarks>
    public sealed class SaveManagerWrapperModule : CheatModuleBase, IMenuToFieldHook
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>模块稳定 Id，用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "save-manager";

        /// <summary>备份子目录名（位于 GameRoot 之下）。</summary>
        public const string BackupSubDir = "JinguCheat/SaveBackup";

        /// <summary>导入文件大小下限：1KB。低于此值视为损坏 / 截断。</summary>
        public const long MinImportSizeBytes = 1L * 1024L;

        /// <summary>导入文件大小上限：50MB。高于此值多半不是存档文件。</summary>
        public const long MaxImportSizeBytes = 50L * 1024L * 1024L;

        /// <summary>magic 校验长度：前 4 字节。</summary>
        public const int ImportMagicLength = 4;

        /// <summary>
        /// 默认 magic 字节序列：<c>{ '"', 'm', }</c> ASCII <c>{"m</c>。
        /// 与 design.md §M21 一致：游戏明文存档 JSON 大概率以 <c>{"m_diffucultEnum":...</c> 开头。
        /// 注意：design 原文写"<c>7B 22 6D</c>"是三字节，本实现按 4 字节对齐补一字节 <c>0x22</c>（'"'），
        /// 即 <c>{"m"</c>。少数游戏更新可能改首键名，遇到错配应通过 UI 调整，不纳入硬编码假设。
        /// </summary>
        public static readonly byte[] ImportMagicBytes = new byte[] { 0x7B, 0x22, 0x6D, 0x5F };

        /// <summary>备份目录大小警戒线：500MB。</summary>
        public const long BackupSizeWarnBytes = 500L * 1024L * 1024L;

        /// <summary>同一警戒提示的最小间隔：60 秒。避免连续备份时多次弹同一条 toast。</summary>
        public const int BackupSizeWarnMinIntervalMs = 60_000;

        // ---- 测试钩子（internal） ------------------------------------------

        /// <summary>
        /// 提供 GameRoot 路径的钩子；默认走 <see cref="Bootstrap.PluginPaths.GameRoot"/>，
        /// 单元测试可注入临时目录避免触碰真实游戏目录。
        /// </summary>
        internal Func<string> GameRootProvider { get; set; } = () =>
        {
            try { return Bootstrap.PluginPaths.GameRoot; }
            catch { return null; }
        };

        /// <summary>
        /// 当前时间戳提供器：默认 <see cref="DateTime.Now"/>。
        /// 单元测试注入定值时间，使备份文件名可断言。
        /// </summary>
        internal Func<DateTime> NowProvider { get; set; } = () => DateTime.Now;

        /// <summary>
        /// monotonic 毫秒时钟提供器：默认走 <see cref="Environment.TickCount"/>（强转 long 后取绝对值，
        /// 单调上升即可）。仅用于"备份目录预警节流"。
        /// </summary>
        internal Func<long> MonotonicMsProvider { get; set; } =
            () => unchecked((uint)Environment.TickCount);

        // ---- 私有状态 -----------------------------------------------------

        /// <summary>上一次推送"备份目录过大" toast 的 monotonic 毫秒；<see cref="long.MinValue"/> 表示从未推送。</summary>
        private long _lastBackupSizeWarnMs = long.MinValue;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "存档管理";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.All"/> ∪ <see cref="SessionMask.Menu"/>。
        /// </summary>
        /// <remarks>
        /// 其中 <see cref="SessionMask.All"/> 已经包含 <see cref="SessionMask.Menu"/>，所以这里写
        /// <c>All | Menu</c> 在位运算上等价于 <c>All</c>，但仍然按 design.md §5 / §M21 表的字面表达写出来，
        /// 便于阅读时对照原文档。
        /// </remarks>
        public override SessionMask AvailableIn => SessionMask.All | SessionMask.Menu;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveManager",
            "SaveManager.QuickSave()",
            "SaveManager.FiexedSave(System.String,System.Int32)",
            "SaveManager.GetSaves(1)",
            "SaveManager.Del(1)",
            "SaveEnum",
            "SaveData.m_path",
            "SaveData.m_name",
            "SaveData.m_saveTime",
            "SaveData.m_diffucultEnum",
            "SaveData.m_scene",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list-saves": return HandleListSaves(req);
                case "quick-save": return HandleQuickSave();
                case "fixed-save": return HandleFixedSave(req);
                case "quick-backup": return HandleQuickBackup(req);
                case "export": return HandleExport(req);
                case "import": return HandleImport(req);
                case "delete": return HandleDelete(req);
                case "edit-leader": return HandleEditLeader(req);
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- IMenuToFieldHook（自动备份）-----------------------------------

        /// <inheritdoc />
        /// <remarks>
        /// R1.6：Menu→Field 时把当前存档备份到 SaveBackup。失败仅记录日志 + toast，不抛。
        /// </remarks>
        void IMenuToFieldHook.OnMenuToField()
        {
            try
            {
                AutoBackupOnMenuToField();
            }
            catch (Exception ex)
            {
                // 自动备份失败不应阻塞读档流程（R1.6），仅记录上下文。
                Ctx?.Log?.Exception(ModuleId + ".AutoBackup", ex);
            }
        }

        private void AutoBackupOnMenuToField()
        {
            string srcPath = ReadCurrentSavePath();
            if (string.IsNullOrEmpty(srcPath))
            {
                // SaveData 还没就绪 / m_path 字段缺失 —— 静默跳过（R1.6 不阻塞）
                return;
            }

            var backupResult = TryBackupFile(srcPath, "Menu→Field");
            if (backupResult.Ok)
            {
                Ctx?.Log?.Info(ModuleId + " 自动备份成功 → " + backupResult.BackupPath);
                CheckBackupDirSize();
            }
            else
            {
                // toast 警告但不阻塞
                Ctx?.Events?.PushToast(
                    "存档自动备份失败：" + backupResult.Error,
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + " 自动备份失败：" + backupResult.Error);
            }
        }

        // ---- op: list-saves -----------------------------------------------

        private CheatResponse HandleListSaves(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null) return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "Save wrapper unavailable");

            // R21.1: 三类存档列表（Normal / Auto / Fixed）。SaveEnum 缺失或调用失败 → 返回空列表，
            // 让 UI 仍能渲染面板而不抛错（典型场景：Boot 早期）。
            var result = new Dictionary<string, object>(3)
            {
                { "normal", DescribeSaves(save, "Normal") },
                { "auto", DescribeSaves(save, "Auto") },
                { "fixed", DescribeSaves(save, "Fixed") },
            };
            return CheatResponse.Ok(result);
        }

        private static IList<object> DescribeSaves(SaveManagerWrapper save, string saveEnumName)
        {
            var list = new List<object>();
            IList raw;
            try { raw = save.GetSaves(saveEnumName); }
            catch { return list; }
            if (raw == null) return list;

            foreach (var item in raw)
            {
                if (item == null) continue;
                var entry = new Dictionary<string, object>(5)
                {
                    { "path", ReadStringField(item, "m_path") },
                    { "name", ReadStringField(item, "m_name") },
                    { "saveTime", ReadInt64Field(item, "m_saveTime") },
                    { "difficult", ReadEnumNameField(item, "m_diffucultEnum") },
                    { "scene", ReadEnumNameField(item, "m_scene") },
                };
                list.Add(entry);
            }
            return list;
        }

        // ---- op: quick-save / fixed-save -----------------------------------

        private CheatResponse HandleQuickSave()
        {
            // R21.3: 直接调 SaveManager.Instance.QuickSave()
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveManager 未就绪");
            }
            try { save.QuickSave(); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            return CheatResponse.Ok(new Dictionary<string, object> { { "ok", true } });
        }

        private CheatResponse HandleFixedSave(CheatRequest req)
        {
            // R21.4: SaveManager.Instance.FiexedSave(name, slot)。slot 默认 1 与 design 一致。
            string name = req.GetString("name");
            int slot = req.GetInt("slot", 1);
            if (string.IsNullOrEmpty(name))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "name 不能为空");
            }
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveManager 未就绪");
            }
            try { save.FixedSave(name, slot); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "name", name },
                { "slot", slot },
            });
        }

        // ---- op: quick-backup ---------------------------------------------

        private CheatResponse HandleQuickBackup(CheatRequest req)
        {
            // R21.2: 把指定存档原始文件复制到 SaveBackup
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                // 未传 path 时尝试用当前 SaveData.m_path —— 适合 UI 简化"备份当前存档"按钮
                path = ReadCurrentSavePath();
            }
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 缺失，且当前无活跃存档");
            }

            var result = TryBackupFile(path, "quick-backup");
            if (!result.Ok)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, result.Error);
            }
            CheckBackupDirSize();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "source", path },
                { "backup", result.BackupPath },
            });
        }

        // ---- op: export ---------------------------------------------------

        private CheatResponse HandleExport(CheatRequest req)
        {
            // R21.5: 把存档原始文件复制到用户选定的本地目录
            string path = req.GetString("path");
            string targetDir = req.GetString("targetDir");
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "源文件不存在: " + (path ?? "<null>"));
            }
            if (string.IsNullOrEmpty(targetDir))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "targetDir 不能为空");
            }
            try
            {
                if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                string dst = Path.Combine(targetDir, Path.GetFileName(path));
                File.Copy(path, dst, overwrite: true);
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "source", path },
                    { "target", dst },
                });
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }
        }

        // ---- op: import ---------------------------------------------------

        private CheatResponse HandleImport(CheatRequest req)
        {
            // R21.6: 把用户选定文件复制到存档目录，前置校验大小 + magic
            string sourcePath = req.GetString("sourcePath");
            string targetDir = req.GetString("targetDir");
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "源文件不存在: " + (sourcePath ?? "<null>"));
            }
            if (string.IsNullOrEmpty(targetDir))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "targetDir 不能为空");
            }

            // 大小校验：1KB ~ 50MB
            long size;
            try { size = new FileInfo(sourcePath).Length; }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            if (size < MinImportSizeBytes)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "文件过小（" + size + " B），疑似损坏");
            }
            if (size > MaxImportSizeBytes)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "文件过大（" + size + " B），超过 " + MaxImportSizeBytes + " 上限");
            }

            // magic 校验：前 4 字节
            byte[] head;
            try { head = ReadFirstBytes(sourcePath, ImportMagicLength); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }
            if (!HeadMatchesMagic(head))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "文件 magic 校验失败：期望 " + FormatHex(ImportMagicBytes) +
                    "，实际 " + FormatHex(head));
            }

            try
            {
                if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                string dst = Path.Combine(targetDir, Path.GetFileName(sourcePath));
                File.Copy(sourcePath, dst, overwrite: true);
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "source", sourcePath },
                    { "target", dst },
                });
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }
        }

        // ---- op: delete ---------------------------------------------------

        private CheatResponse HandleDelete(CheatRequest req)
        {
            // R21.7: 二次确认由 UI 负责（args.confirm = true）。后端要求 confirm = true 才执行。
            // 步骤：1) 自动备份原文件到 SaveBackup；2) 调 SaveManager.Instance.Del(saveData)。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "confirm 必须为 true");
            }
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }

            // 1) 备份原文件（即使后续 Del 失败也保留一份备份让用户可恢复）
            BackupResult backupResult = default;
            if (File.Exists(path))
            {
                backupResult = TryBackupFile(path, "delete");
                if (backupResult.Ok) CheckBackupDirSize();
            }

            // 2) 反射调用 SaveManager.Del(SaveData) —— 需要先在 GetSaves 列表中找到 m_path 匹配的条目
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveManager 未就绪");
            }

            object target = FindSaveDataByPath(save, path);
            if (target == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "未找到 m_path=" + path + " 的存档");
            }

            try
            {
                Ctx.Bridge.Invoke(save.SaveManagerObj, "Del", target);
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            var data = new Dictionary<string, object>(2)
            {
                { "path", path },
                { "backup", backupResult.Ok ? backupResult.BackupPath : null },
            };
            return CheatResponse.Ok(data);
        }

        // ---- op: edit-leader ----------------------------------------------

        private CheatResponse HandleEditLeader(CheatRequest req)
        {
            // R21.8: 不进入游戏直接编辑存档文件 m_leaderName / m_leaderFamily / m_diffucultEnum
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "源文件不存在: " + (path ?? "<null>"));
            }

            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            // 明文 JSON 解析失败 → 视为加密 → 只读返回 + toast 提示
            object root;
            try { root = MiniJson.Deserialize(text); }
            catch
            {
                Ctx?.Events?.PushToast("存档已加密，仅支持文件级备份与还原", ToastLevel.Warning);
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "encrypted", true },
                    { "writable", false },
                    { "leaderName", null },
                    { "leaderFamily", null },
                    { "difficult", null },
                });
            }
            if (!(root is IDictionary<string, object> dict))
            {
                Ctx?.Events?.PushToast("存档格式异常，无法编辑", ToastLevel.Warning);
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "encrypted", true },
                    { "writable", false },
                });
            }

            // 是否要写入：args.writable = true 时执行写回；否则仅返回当前值（"读取"模式）
            bool writeBack = req.GetBool("writable");

            if (writeBack)
            {
                // 写之前先备份原文件，避免编辑出错丢档
                var backup = TryBackupFile(path, "edit-leader");
                if (backup.Ok) CheckBackupDirSize();

                if (req.Args != null && req.Args.TryGetValue("leaderName", out var ln) && ln is string lns)
                {
                    dict["m_leaderName"] = lns;
                }
                if (req.Args != null && req.Args.TryGetValue("leaderFamily", out var lf) && lf is string lfs)
                {
                    dict["m_leaderFamily"] = lfs;
                }
                if (req.Args != null && req.Args.TryGetValue("difficult", out var df))
                {
                    // 接受 string（enum 名）或整数；序列化时按整数写入更接近游戏存档原始格式。
                    long? boxed = TryReadIntegerLike(df);
                    if (boxed.HasValue) dict["m_diffucultEnum"] = boxed.Value;
                }

                string newText;
                try { newText = MiniJson.Serialize(dict); }
                catch (Exception ex) { return CheatResponse.FromException(ex); }

                // 用 UTF-8 无 BOM 写回，与游戏存档保持一致
                try { File.WriteAllText(path, newText, new UTF8Encoding(false)); }
                catch (Exception ex) { return CheatResponse.FromException(ex); }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "encrypted", false },
                { "writable", true },
                { "leaderName", dict.TryGetValue("m_leaderName", out var nv) ? nv : null },
                { "leaderFamily", dict.TryGetValue("m_leaderFamily", out var fv) ? fv : null },
                { "difficult", dict.TryGetValue("m_diffucultEnum", out var dv) ? dv : null },
            });
        }

        // ---- 文件 / 反射辅助 ------------------------------------------------

        /// <summary>
        /// 备份操作结果：成功记录 BackupPath，失败记录 Error 文案。
        /// 用 struct 避免每次操作多分配一个堆对象（备份在自动 hook 路径上每次切场景都会走一次）。
        /// </summary>
        internal readonly struct BackupResult
        {
            public readonly bool Ok;
            public readonly string BackupPath;
            public readonly string Error;

            private BackupResult(bool ok, string path, string error)
            {
                Ok = ok;
                BackupPath = path;
                Error = error;
            }

            public static BackupResult Success(string path) => new BackupResult(true, path, null);
            public static BackupResult Failure(string error) => new BackupResult(false, null, error);
        }

        /// <summary>
        /// 把 <paramref name="sourcePath"/> 复制到 SaveBackup 目录，命名 <c>&lt;原名&gt;_&lt;yyyyMMdd_HHmmss&gt;.bak</c>。
        /// </summary>
        /// <param name="sourcePath">存档原始文件绝对路径。</param>
        /// <param name="reason">备份触发原因（仅写日志，方便排障）。</param>
        internal BackupResult TryBackupFile(string sourcePath, string reason)
        {
            if (string.IsNullOrEmpty(sourcePath)) return BackupResult.Failure("path 为空");
            if (!File.Exists(sourcePath)) return BackupResult.Failure("文件不存在: " + sourcePath);

            string dir = GetBackupDirectory();
            if (string.IsNullOrEmpty(dir)) return BackupResult.Failure("无法解析 GameRoot");

            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string stamp = NowProvider().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string fileName = Path.GetFileName(sourcePath) + "_" + stamp + ".bak";
                string dst = Path.Combine(dir, fileName);
                File.Copy(sourcePath, dst, overwrite: true);
                return BackupResult.Success(dst);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryBackupFile (" + reason + ")", ex);
                return BackupResult.Failure(ex.Message);
            }
        }

        /// <summary>解析 <c>&lt;GameRoot&gt;/JinguCheat/SaveBackup</c>。GameRoot 不可解析时返回 null。</summary>
        internal string GetBackupDirectory()
        {
            string root = GameRootProvider?.Invoke();
            if (string.IsNullOrEmpty(root)) return null;
            return Path.Combine(root, BackupSubDir);
        }

        /// <summary>
        /// 扫描备份目录大小，超过 <see cref="BackupSizeWarnBytes"/> 且距上次提示已超
        /// <see cref="BackupSizeWarnMinIntervalMs"/> 时推送一条 <see cref="ToastLevel.Info"/>。
        /// 任何异常都被吞掉：备份目录大小检查不应反咬业务路径。
        /// </summary>
        internal void CheckBackupDirSize()
        {
            try
            {
                string dir = GetBackupDirectory();
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

                long total = 0;
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; }
                    catch { /* skip unreadable */ }
                }
                if (total < BackupSizeWarnBytes) return;

                long now = MonotonicMsProvider();
                if (_lastBackupSizeWarnMs != long.MinValue &&
                    now - _lastBackupSizeWarnMs < BackupSizeWarnMinIntervalMs)
                {
                    return;
                }
                _lastBackupSizeWarnMs = now;

                Ctx?.Events?.PushToast(
                    "存档备份目录已超过 500MB（" + (total / (1024L * 1024L)) + "MB），建议清理",
                    ToastLevel.Info);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".CheckBackupDirSize", ex);
            }
        }

        /// <summary>读 <c>SaveData.m_path</c> 字段。SaveData 未就绪 / 字段缺失 → null。</summary>
        private string ReadCurrentSavePath()
        {
            var save = Ctx?.Save;
            if (save == null) return null;
            var sd = save.SaveDataObj;
            if (sd == null) return null;
            try { return Ctx.Bridge.ReadField<string>(sd, "m_path"); }
            catch { return null; }
        }

        /// <summary>
        /// 在 GetSaves 三类清单中按 m_path 寻找 SaveData 实例。仅用于 <c>delete</c>。
        /// </summary>
        private object FindSaveDataByPath(SaveManagerWrapper save, string path)
        {
            foreach (var which in new[] { "Normal", "Auto", "Fixed" })
            {
                IList list;
                try { list = save.GetSaves(which); }
                catch { continue; }
                if (list == null) continue;
                foreach (var item in list)
                {
                    if (item == null) continue;
                    string itemPath = ReadStringField(item, "m_path");
                    if (string.Equals(itemPath, path, StringComparison.Ordinal))
                    {
                        return item;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 直接通过 <see cref="FieldInfo"/> 读取字符串字段。
        /// 不走 <see cref="GameBridge.GameBridge.ReadField{T}"/>：该方法依赖 ReflectionCache 的类型缓存，
        /// 而 SaveData 列表里的元素来自游戏 GetSaves 返回的列表（具体类型在 xUnit 测试里是 fake），
        /// 用本地反射更直接、对 fake 类型也更稳。
        /// </summary>
        private static string ReadStringField(object instance, string field)
        {
            if (instance == null) return null;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return null;
            try { return fi.GetValue(instance) as string; }
            catch { return null; }
        }

        private static long ReadInt64Field(object instance, string field)
        {
            if (instance == null) return 0L;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return 0L;
            try
            {
                var raw = fi.GetValue(instance);
                if (raw == null) return 0L;
                return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }
            catch { return 0L; }
        }

        private static string ReadEnumNameField(object instance, string field)
        {
            if (instance == null) return null;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return null;
            try
            {
                var raw = fi.GetValue(instance);
                return raw?.ToString();
            }
            catch { return null; }
        }

        private static byte[] ReadFirstBytes(string path, int n)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buf = new byte[n];
                int read = 0;
                while (read < n)
                {
                    int got = fs.Read(buf, read, n - read);
                    if (got <= 0) break;
                    read += got;
                }
                if (read < n)
                {
                    var truncated = new byte[read];
                    Buffer.BlockCopy(buf, 0, truncated, 0, read);
                    return truncated;
                }
                return buf;
            }
        }

        private static bool HeadMatchesMagic(byte[] head)
        {
            if (head == null || head.Length < ImportMagicBytes.Length) return false;
            for (int i = 0; i < ImportMagicBytes.Length; i++)
            {
                if (head[i] != ImportMagicBytes[i]) return false;
            }
            return true;
        }

        private static string FormatHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "<empty>";
            var sb = new StringBuilder(bytes.Length * 3);
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static long? TryReadIntegerLike(object v)
        {
            switch (v)
            {
                case null: return null;
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case bool b: return b ? 1L : 0L;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x):
                    return x;
                default: return null;
            }
        }
    }
}
