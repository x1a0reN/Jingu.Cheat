using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using JinguCheat.Overlay.Cheat.Modules;
using Xunit;

// 命名空间 GameBridge 与类型 GameBridge 同名，使用别名避开 CS0426。
using GameBridgeImpl = JinguCheat.Overlay.Cheat.GameBridge.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // =========================================================================
    // SaveManagerWrapperModule 单元测试（任务 9.1，覆盖 R1.6 / R1.8 / R21.1–R21.9）
    //
    // 设计取舍：
    //   1) 全部用 fake 类型（FakeSaveManagerForModule / FakeSaveDataForModule …）做反射目标，
    //      不依赖 Assembly-CSharp.dll，可在 xUnit 进程内跑通端到端链路。
    //   2) 文件操作走 Path.GetTempPath() 下的随机临时目录；GameRoot 钩子注入到模块的
    //      GameRootProvider，备份产物全部落到 _tmpRoot/JinguCheat/SaveBackup，避免污染游戏目录。
    //   3) NowProvider 注入定值时间，让 "*_<yyyyMMdd_HHmmss>.bak" 文件名可断言；
    //      MonotonicMsProvider 注入定值毫秒，让 "备份目录大小预警节流" 可控。
    //   4) 与 SaveManagerWrapperTests 共享 FakeSaveManager 等类型会导致测试串扰
    //      （静态 Instance 字段相互覆盖），所以本文件用独立命名前缀 ForModule 的 fake。
    // =========================================================================

    /// <summary>
    /// 模拟 <c>SaveManager</c> 单例。GetSaves 返回带 <c>m_path</c> 等字段的 fake SaveItem。
    /// </summary>
    public sealed class FakeSaveManagerForModule
    {
        public static FakeSaveManagerForModule Instance;

        public FakeSaveDataForModule m_saveData;
        public object m_globalData;

        // Get 调用记录，便于断言"代码通过本字段触达单例"
        public int QuickSaveCount;
        public string LastFixedName;
        public int LastFixedSlot;
        public List<FakeSaveDataForModule> DelCalls = new List<FakeSaveDataForModule>();

        // GetSaves(SaveEnum) 三类清单。测试通过 ArmGetSaves 注入。
        public Dictionary<FakeSaveEnumForModule, IList> SaveLists = new Dictionary<FakeSaveEnumForModule, IList>();

        public void QuickSave() => QuickSaveCount++;

        // 游戏内方法名为 FiexedSave（typo），与 SaveManagerWrapper.FixedSave 内的 fallback 一致。
        public bool FiexedSave(string name, int slot)
        {
            LastFixedName = name;
            LastFixedSlot = slot;
            return true;
        }

        public IList GetSaves(FakeSaveEnumForModule saveEnum)
        {
            return SaveLists.TryGetValue(saveEnum, out var list) ? list : new List<FakeSaveDataForModule>();
        }

        public void Del(FakeSaveDataForModule data) => DelCalls.Add(data);
    }

    /// <summary>模拟 <c>SaveData</c>，仅暴露 module 测试要用到的字段。</summary>
    public sealed class FakeSaveDataForModule
    {
        public string m_path;
        public string m_name;
        public long m_saveTime;
        public FakeDifficultEnumForModule m_diffucultEnum;
        public FakeSceneEnumForModule m_scene;
    }

    public enum FakeSaveEnumForModule { Normal, Auto, Fixed }
    public enum FakeDifficultEnumForModule { Easy, Normal, Hard }
    public enum FakeSceneEnumForModule { None, Login, HangZhou }

    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class SaveManagerWrapperModuleTests : IDisposable
    {
        // ---- 共享 ring + temp dirs --------------------------------------------

        private const long EventRingOffset = 0;
        private const uint EventCapacity = 16 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferReader _eventReader;
        private readonly RingBufferWriter _eventWriter;

        private readonly string _tmpRoot;       // 模拟 GameRoot
        private readonly string _tmpConfigPath; // ConfigStore 落盘路径

        public SaveManagerWrapperModuleTests()
        {
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventReader = new RingBufferReader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tmpRoot = Path.Combine(Path.GetTempPath(), "JinguCheatTest_SMM_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tmpRoot);
            _tmpConfigPath = Path.Combine(_tmpRoot, "config.json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (Directory.Exists(_tmpRoot)) Directory.Delete(_tmpRoot, true); } catch { /* ignore */ }
            FakeSaveManagerForModule.Instance = null;
        }

        // ---- 工厂 -------------------------------------------------------------

        private (SaveManagerWrapperModule module, CheatContext ctx, GameBridgeImpl bridge) BuildModule(
            DateTime? fixedTime = null,
            long? fixedMonoMs = null)
        {
            // 同步派发器，便于断言（避免主线程派发跨线程）
            var bridge = new GameBridgeImpl(action => action(), null);
            var save = new SaveManagerWrapper(
                bridge,
                saveManagerTypeName: typeof(FakeSaveManagerForModule).FullName,
                recoverTypeName: typeof(FakeRecoverType).FullName,
                effectIdTypeName: typeof(FakeEffectId).FullName,
                saveEnumTypeName: typeof(FakeSaveEnumForModule).FullName);

            var catalog = new DBLoadCatalog(bridge);
            var config = new ConfigStore(_tmpConfigPath);
            var hotkeys = new HotkeyProfile();
            var ipc = new CheatIpcServer(_eventReader, _eventWriter);
            var events = new CheatEventStream(_eventWriter);
            var batch = new BatchOperationRunner();
            var log = new TaggedLogger("SaveManagerWrapperModuleTests");
            var ctx = new CheatContext(bridge, save, catalog, config, hotkeys, ipc, events, batch, log);

            var module = new SaveManagerWrapperModule
            {
                GameRootProvider = () => _tmpRoot,
                NowProvider = () => fixedTime ?? new DateTime(2025, 1, 2, 3, 4, 5),
                MonotonicMsProvider = () => fixedMonoMs ?? 1000L,
            };
            module.OnRegister(ctx);
            return (module, ctx, bridge);
        }

        private static byte[] ValidMagic()
        {
            // 本文件以 SaveManagerWrapperModule.ImportMagicBytes 起头，凑足 1KB 让大小校验通过
            var magic = SaveManagerWrapperModule.ImportMagicBytes;
            var buf = new byte[(int)SaveManagerWrapperModule.MinImportSizeBytes];
            Array.Copy(magic, buf, magic.Length);
            for (int i = magic.Length; i < buf.Length; i++) buf[i] = (byte)' ';
            return buf;
        }

        private static IList<object> ReadResponseList(CheatResponse resp, string key)
        {
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            return Assert.IsAssignableFrom<IList<object>>(data[key]);
        }

        // ============================================================
        // 基本元数据
        // ============================================================

        [Fact]
        public void Metadata_MatchesDesignSection5()
        {
            var (module, _, _) = BuildModule();

            Assert.Equal("save-manager", module.Id);
            Assert.Equal("存档管理", module.DisplayName);
            // AvailableIn = All ∪ Menu，按位等价于 All
            Assert.True(module.AvailableIn.Contains(SessionState.Menu));
            Assert.True(module.AvailableIn.Contains(SessionState.Field));
            Assert.True(module.AvailableIn.Contains(SessionState.Combat));
            Assert.True(module.AvailableIn.Contains(SessionState.Minigame));
            Assert.False(module.AvailableIn.Contains(SessionState.Boot));
            Assert.Equal(SessionMask.None, module.ReadOnlyIn);
            Assert.Equal(0, module.TickIntervalMs);
            Assert.NotEmpty(module.RequiredSymbols);
        }

        // ============================================================
        // op: list-saves（R21.1）
        // ============================================================

        [Fact]
        public void ListSaves_ReturnsThreeCategoriesWithFields()
        {
            var (module, _, _) = BuildModule();

            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Normal] =
                new List<FakeSaveDataForModule>
                {
                    new FakeSaveDataForModule {
                        m_path = "C:/save/a.sav",
                        m_name = "甲",
                        m_saveTime = 12345L,
                        m_diffucultEnum = FakeDifficultEnumForModule.Hard,
                        m_scene = FakeSceneEnumForModule.HangZhou,
                    },
                };
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Auto] =
                new List<FakeSaveDataForModule>();
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Fixed] =
                new List<FakeSaveDataForModule>();

            var resp = module.Handle(new CheatRequest("save-manager", "list-saves",
                new Dictionary<string, object>(), correlationId: 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            var normal = Assert.IsAssignableFrom<IList<object>>(data["normal"]);
            var auto = Assert.IsAssignableFrom<IList<object>>(data["auto"]);
            var fixedList = Assert.IsAssignableFrom<IList<object>>(data["fixed"]);
            Assert.Single(normal);
            Assert.Empty(auto);
            Assert.Empty(fixedList);

            var first = Assert.IsAssignableFrom<IDictionary<string, object>>(normal[0]);
            Assert.Equal("C:/save/a.sav", first["path"]);
            Assert.Equal("甲", first["name"]);
            Assert.Equal(12345L, first["saveTime"]);
            Assert.Equal("Hard", first["difficult"]);
            Assert.Equal("HangZhou", first["scene"]);
        }

        [Fact]
        public void ListSaves_WhenSaveManagerMissing_ReturnsEmptyLists()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = null;

            var resp = module.Handle(new CheatRequest("save-manager", "list-saves",
                new Dictionary<string, object>(), 1));
            Assert.True(resp.IsOk);
            Assert.Empty(ReadResponseList(resp, "normal"));
        }

        // ============================================================
        // op: quick-save / fixed-save（R21.3 / R21.4）
        // ============================================================

        [Fact]
        public void QuickSave_DelegatesToSaveManager()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };

            var resp = module.Handle(new CheatRequest("save-manager", "quick-save",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            Assert.Equal(1, FakeSaveManagerForModule.Instance.QuickSaveCount);
        }

        [Fact]
        public void QuickSave_WhenNotReady_ReturnsSessionForbidden()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = null;
            var resp = module.Handle(new CheatRequest("save-manager", "quick-save",
                new Dictionary<string, object>(), 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorSessionForbidden, resp.ErrorCode);
        }

        [Fact]
        public void FixedSave_DelegatesToTypoFiexedSave()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };

            var args = new Dictionary<string, object> { { "name", "防回档" }, { "slot", 7L } };
            var resp = module.Handle(new CheatRequest("save-manager", "fixed-save", args, 1));

            Assert.True(resp.IsOk);
            Assert.Equal("防回档", FakeSaveManagerForModule.Instance.LastFixedName);
            Assert.Equal(7, FakeSaveManagerForModule.Instance.LastFixedSlot);
        }

        [Fact]
        public void FixedSave_NameMissing_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };
            var resp = module.Handle(new CheatRequest("save-manager", "fixed-save",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: quick-backup（R21.2 + 备份命名规则）
        // ============================================================

        [Fact]
        public void QuickBackup_CopiesFileToBackupDirWithTimestamp()
        {
            var fixedTime = new DateTime(2025, 6, 7, 8, 9, 10);
            var (module, _, _) = BuildModule(fixedTime: fixedTime);

            string srcPath = Path.Combine(_tmpRoot, "savefile.sav");
            File.WriteAllBytes(srcPath, new byte[] { 0x01, 0x02, 0x03 });

            var resp = module.Handle(new CheatRequest("save-manager", "quick-backup",
                new Dictionary<string, object> { { "path", srcPath } }, 1));

            Assert.True(resp.IsOk);
            string expectedDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Assert.True(Directory.Exists(expectedDir));
            string expectedName = "savefile.sav_20250607_080910.bak";
            string expectedPath = Path.Combine(expectedDir, expectedName);
            Assert.True(File.Exists(expectedPath), "备份文件未生成: " + expectedPath);

            // 内容字节级一致
            Assert.Equal(File.ReadAllBytes(srcPath), File.ReadAllBytes(expectedPath));
        }

        [Fact]
        public void QuickBackup_PathMissingAndNoCurrentSave_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = null;

            var resp = module.Handle(new CheatRequest("save-manager", "quick-backup",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void QuickBackup_FromCurrentSavePath_UsesSaveDataMPath()
        {
            var (module, _, _) = BuildModule();
            string srcPath = Path.Combine(_tmpRoot, "current.sav");
            File.WriteAllBytes(srcPath, new byte[] { 0x10, 0x11 });

            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule { m_path = srcPath },
            };

            var resp = module.Handle(new CheatRequest("save-manager", "quick-backup",
                new Dictionary<string, object>(), 1));

            Assert.True(resp.IsOk);
            string expectedDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Assert.Single(Directory.GetFiles(expectedDir));
        }

        // ============================================================
        // op: import（R21.6 大小 + magic 校验）
        // ============================================================

        [Fact]
        public void Import_HappyPath_CopiesFile()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "incoming.sav");
            File.WriteAllBytes(src, ValidMagic());
            string targetDir = Path.Combine(_tmpRoot, "GameSaves");

            var resp = module.Handle(new CheatRequest("save-manager", "import",
                new Dictionary<string, object>
                {
                    { "sourcePath", src },
                    { "targetDir", targetDir },
                }, 1));

            Assert.True(resp.IsOk);
            Assert.True(File.Exists(Path.Combine(targetDir, "incoming.sav")));
        }

        [Fact]
        public void Import_TooSmall_RejectedAsBadRequest()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "tiny.sav");
            File.WriteAllBytes(src, SaveManagerWrapperModule.ImportMagicBytes); // 4 字节，远小于 1KB

            var resp = module.Handle(new CheatRequest("save-manager", "import",
                new Dictionary<string, object>
                {
                    { "sourcePath", src },
                    { "targetDir", _tmpRoot },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("过小", resp.ErrorMessage);
        }

        [Fact]
        public void Import_TooLarge_RejectedAsBadRequest()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "huge.sav");
            // 创建一个稀疏的"大文件"：用 SetLength 让 FileInfo.Length 报告 51MB，无需真写入
            using (var fs = new FileStream(src, FileMode.CreateNew, FileAccess.Write))
            {
                fs.SetLength(SaveManagerWrapperModule.MaxImportSizeBytes + 1);
            }

            var resp = module.Handle(new CheatRequest("save-manager", "import",
                new Dictionary<string, object>
                {
                    { "sourcePath", src },
                    { "targetDir", _tmpRoot },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("过大", resp.ErrorMessage);
        }

        [Fact]
        public void Import_BadMagic_Rejected()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "bad.sav");
            var bad = new byte[2048];
            bad[0] = 0xFF; bad[1] = 0xFE; bad[2] = 0x00; bad[3] = 0x00;
            File.WriteAllBytes(src, bad);

            var resp = module.Handle(new CheatRequest("save-manager", "import",
                new Dictionary<string, object>
                {
                    { "sourcePath", src },
                    { "targetDir", _tmpRoot },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
            Assert.Contains("magic", resp.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }

        // ============================================================
        // op: export（R21.5）
        // ============================================================

        [Fact]
        public void Export_CopiesToTargetDir()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "out.sav");
            File.WriteAllBytes(src, new byte[] { 1, 2, 3, 4 });
            string dstDir = Path.Combine(_tmpRoot, "User", "Backups");

            var resp = module.Handle(new CheatRequest("save-manager", "export",
                new Dictionary<string, object>
                {
                    { "path", src },
                    { "targetDir", dstDir },
                }, 1));

            Assert.True(resp.IsOk);
            Assert.True(File.Exists(Path.Combine(dstDir, "out.sav")));
        }

        // ============================================================
        // op: delete（R21.7 二次确认 + 自动备份 + 调 Del）
        // ============================================================

        [Fact]
        public void Delete_RequiresConfirm()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };
            var resp = module.Handle(new CheatRequest("save-manager", "delete",
                new Dictionary<string, object> { { "path", "x" } }, 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        [Fact]
        public void Delete_HappyPath_BackupsAndCallsDel()
        {
            var (module, _, bridge) = BuildModule();
            string srcPath = Path.Combine(_tmpRoot, "todelete.sav");
            File.WriteAllBytes(srcPath, new byte[] { 9, 9, 9 });

            var saveData = new FakeSaveDataForModule { m_path = srcPath };
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Normal] =
                new List<FakeSaveDataForModule> { saveData };
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Auto] =
                new List<FakeSaveDataForModule>();
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Fixed] =
                new List<FakeSaveDataForModule>();

            var resp = module.Handle(new CheatRequest("save-manager", "delete",
                new Dictionary<string, object>
                {
                    { "path", srcPath },
                    { "confirm", true },
                }, 1));

            Assert.True(resp.IsOk);
            // 备份产物存在
            string backupDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Assert.Single(Directory.GetFiles(backupDir));
            // SaveManager.Del 被调用一次，参数对象正是查到的 saveData
            Assert.Single(FakeSaveManagerForModule.Instance.DelCalls);
            Assert.Same(saveData, FakeSaveManagerForModule.Instance.DelCalls[0]);
        }

        [Fact]
        public void Delete_TargetNotInGetSavesLists_ReturnsBadRequest()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule(),
            };
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Normal] =
                new List<FakeSaveDataForModule>();
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Auto] =
                new List<FakeSaveDataForModule>();
            FakeSaveManagerForModule.Instance.SaveLists[FakeSaveEnumForModule.Fixed] =
                new List<FakeSaveDataForModule>();

            string fakePath = Path.Combine(_tmpRoot, "nonexistent.sav");
            var resp = module.Handle(new CheatRequest("save-manager", "delete",
                new Dictionary<string, object>
                {
                    { "path", fakePath },
                    { "confirm", true },
                }, 1));

            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorBadRequest, resp.ErrorCode);
        }

        // ============================================================
        // op: edit-leader（R21.8 + 加密回退）
        // ============================================================

        [Fact]
        public void EditLeader_PlainJson_ReadsAndWritesFields()
        {
            var (module, _, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "leader.sav");
            string json = "{\"m_leaderName\":\"小明\",\"m_leaderFamily\":\"赵\",\"m_diffucultEnum\":1}";
            File.WriteAllText(src, json, new UTF8Encoding(false));

            // 先做"只读"调用
            var readResp = module.Handle(new CheatRequest("save-manager", "edit-leader",
                new Dictionary<string, object> { { "path", src } }, 1));
            Assert.True(readResp.IsOk);
            var readData = Assert.IsAssignableFrom<IDictionary<string, object>>(readResp.Data);
            Assert.False((bool)readData["encrypted"]);
            Assert.Equal("小明", readData["leaderName"]);
            Assert.Equal("赵", readData["leaderFamily"]);

            // 再做"写回"调用
            var writeResp = module.Handle(new CheatRequest("save-manager", "edit-leader",
                new Dictionary<string, object>
                {
                    { "path", src },
                    { "writable", true },
                    { "leaderName", "大侠" },
                    { "leaderFamily", "王" },
                    { "difficult", 2L },
                }, 1));
            Assert.True(writeResp.IsOk);

            // 写回后字段一致；额外断言原文件内容真的被改写
            string newJson = File.ReadAllText(src, Encoding.UTF8);
            Assert.Contains("\"m_leaderName\":\"大侠\"", newJson);
            Assert.Contains("\"m_leaderFamily\":\"王\"", newJson);

            // 写回前应自动备份原文件
            string backupDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Assert.True(Directory.Exists(backupDir));
            Assert.Single(Directory.GetFiles(backupDir));
        }

        [Fact]
        public void EditLeader_NotJson_ReturnsReadOnlyAndPushesEncryptedToast()
        {
            var (module, ctx, _) = BuildModule();
            string src = Path.Combine(_tmpRoot, "encrypted.sav");
            File.WriteAllBytes(src, new byte[] { 0x00, 0x01, 0x02, 0xFF });

            var resp = module.Handle(new CheatRequest("save-manager", "edit-leader",
                new Dictionary<string, object>
                {
                    { "path", src },
                    { "writable", true },
                }, 1));

            Assert.True(resp.IsOk);
            var data = Assert.IsAssignableFrom<IDictionary<string, object>>(resp.Data);
            Assert.True((bool)data["encrypted"]);
            Assert.False((bool)data["writable"]);

            // 应推送一条 toast：包含 "存档已加密" 文案
            Assert.True(_eventReader.TryDequeue(out var frame));
            string body = Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize,
                frame.Length - CheatControlConstants.FrameHeaderSize);
            Assert.Contains("toast", body);
            Assert.Contains("存档已加密", body);
        }

        // ============================================================
        // R21.9 备份目录大小预警
        // ============================================================

        [Fact]
        public void Backup_WhenDirExceeds500MB_PushesToastOnce()
        {
            // 用阈值压低法：把 BackupSizeWarnBytes 临时改小不可行（const），
            // 改用稀疏文件 + SetLength 让目录"看起来超过 500MB"。
            var fixedTime = new DateTime(2025, 1, 1, 0, 0, 0);
            var (module, _, _) = BuildModule(fixedTime: fixedTime, fixedMonoMs: 0L);

            string backupDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Directory.CreateDirectory(backupDir);
            // 预填一个 600MB 稀疏文件，让 CheckBackupDirSize 超过 500MB 阈值
            string filler = Path.Combine(backupDir, "filler.bak");
            using (var fs = new FileStream(filler, FileMode.CreateNew, FileAccess.Write))
            {
                fs.SetLength(SaveManagerWrapperModule.BackupSizeWarnBytes + 100L * 1024L * 1024L);
            }

            // 触发一次备份 → CheckBackupDirSize → 推 toast
            string src = Path.Combine(_tmpRoot, "tobak.sav");
            File.WriteAllBytes(src, new byte[] { 1 });
            var resp = module.Handle(new CheatRequest("save-manager", "quick-backup",
                new Dictionary<string, object> { { "path", src } }, 1));
            Assert.True(resp.IsOk);

            // 应推一条 "备份目录已超过 500MB" toast
            Assert.True(_eventReader.TryDequeue(out var frame));
            string body = Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize,
                frame.Length - CheatControlConstants.FrameHeaderSize);
            Assert.Contains("500MB", body);

            // 节流：再次触发不应再推同一条（间隔 1 分钟内）
            var resp2 = module.Handle(new CheatRequest("save-manager", "quick-backup",
                new Dictionary<string, object> { { "path", src } }, 2));
            Assert.True(resp2.IsOk);
            Assert.False(_eventReader.TryDequeue(out _));
        }

        // ============================================================
        // R1.6 自动备份 hook（Menu→Field 边沿）
        // ============================================================

        [Fact]
        public void MenuToFieldHook_CopiesCurrentSaveToBackupDir()
        {
            var fixedTime = new DateTime(2025, 12, 31, 23, 59, 59);
            var (module, _, _) = BuildModule(fixedTime: fixedTime);

            string srcPath = Path.Combine(_tmpRoot, "cur.sav");
            File.WriteAllBytes(srcPath, new byte[] { 0xAA, 0xBB });
            FakeSaveManagerForModule.Instance = new FakeSaveManagerForModule
            {
                m_saveData = new FakeSaveDataForModule { m_path = srcPath },
            };

            ((IMenuToFieldHook)module).OnMenuToField();

            string backupDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            string expected = Path.Combine(backupDir, "cur.sav_20251231_235959.bak");
            Assert.True(File.Exists(expected), "Menu→Field 自动备份未生成 " + expected);
        }

        [Fact]
        public void MenuToFieldHook_NoActiveSave_DoesNotThrowAndNoBackup()
        {
            var (module, _, _) = BuildModule();
            FakeSaveManagerForModule.Instance = null;

            ((IMenuToFieldHook)module).OnMenuToField(); // 不应抛

            string backupDir = Path.Combine(_tmpRoot, SaveManagerWrapperModule.BackupSubDir);
            Assert.False(Directory.Exists(backupDir));
        }

        // ============================================================
        // 未知 op 走 OP_NOT_FOUND
        // ============================================================

        [Fact]
        public void UnknownOp_ReturnsOpNotFound()
        {
            var (module, _, _) = BuildModule();
            var resp = module.Handle(new CheatRequest("save-manager", "no-such-op",
                new Dictionary<string, object>(), 1));
            Assert.False(resp.IsOk);
            Assert.Equal(CheatIpcServer.ErrorOpNotFound, resp.ErrorCode);
        }
    }
}
