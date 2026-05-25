using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="ConfigMigrator"/> 升级与备份行为的单元测试。
    /// 覆盖：
    /// <list type="bullet">
    /// <item>缺失 schemaVersion → 视为 v0，迁移到当前版本</item>
    /// <item>schemaVersion = 0 → 同上</item>
    /// <item>schemaVersion = current → 幂等</item>
    /// <item>schemaVersion 高于 current → 抛异常（R23.7：上层应回退默认配置）</item>
    /// <item><see cref="ConfigMigrator.BackupCorruptFile"/> 把原文件原样复制为 .bak.json</item>
    /// <item>集成：<see cref="ConfigStore.Load"/> 在迁移失败时备份 + 默认配置</item>
    /// </list>
    /// 由于 <see cref="ConfigMigrator"/> 是 internal，测试程序集通过
    /// <c>InternalsVisibleTo("JinguCheat.Overlay.Tests")</c> 已拥有访问权。
    /// </summary>
    public class ConfigMigratorTests : IDisposable
    {
        private readonly string _tempDir;

        public ConfigMigratorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(),
                "JinguCheat.ConfigMigratorTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
            catch { /* 容忍清理失败 */ }
        }

        private string Path1(string name = "JinguCheat.Cheats.json")
            => Path.Combine(_tempDir, name);

        // ---- Migrate --------------------------------------------------------

        [Fact]
        public void Migrate_When_SchemaVersion_Missing_Promotes_To_Current()
        {
            var raw = new Dictionary<string, object>
            {
                { "activeProfile", "default" },
                { "profiles", new Dictionary<string, object>
                    {
                        { "default", new Dictionary<string, object>() }
                    }
                }
            };

            var result = ConfigMigrator.Migrate(raw);

            Assert.Same(raw, result);
            Assert.True(raw.ContainsKey("schemaVersion"));
            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw["schemaVersion"]));
        }

        [Fact]
        public void Migrate_When_SchemaVersion_Zero_Promotes_To_Current()
        {
            var raw = new Dictionary<string, object>
            {
                { "schemaVersion", 0L },
                { "activeProfile", "default" }
            };

            ConfigMigrator.Migrate(raw);

            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw["schemaVersion"]));
        }

        [Fact]
        public void Migrate_When_SchemaVersion_Already_Current_Is_Noop()
        {
            var raw = new Dictionary<string, object>
            {
                { "schemaVersion", (long)CheatConfig.CurrentSchemaVersion },
                { "activeProfile", "default" },
                { "extraKey", "untouched" }
            };

            ConfigMigrator.Migrate(raw);

            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw["schemaVersion"]));
            // 现版本下幂等：其他字段保持原样。
            Assert.Equal("default", raw["activeProfile"]);
            Assert.Equal("untouched", raw["extraKey"]);
        }

        [Fact]
        public void Migrate_When_SchemaVersion_Future_Throws()
        {
            var raw = new Dictionary<string, object>
            {
                { "schemaVersion", 999L },
                { "activeProfile", "default" }
            };

            Assert.Throws<InvalidOperationException>(() => ConfigMigrator.Migrate(raw));
        }

        [Fact]
        public void Migrate_Null_Throws_ArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => ConfigMigrator.Migrate(null));
        }

        [Fact]
        public void Migrate_Reads_SchemaVersion_From_Various_Number_Types()
        {
            // double 数值
            var raw1 = new Dictionary<string, object> { { "schemaVersion", 0.0 } };
            ConfigMigrator.Migrate(raw1);
            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw1["schemaVersion"]));

            // 字符串 "0"
            var raw2 = new Dictionary<string, object> { { "schemaVersion", "0" } };
            ConfigMigrator.Migrate(raw2);
            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw2["schemaVersion"]));

            // null 值
            var raw3 = new Dictionary<string, object> { { "schemaVersion", null } };
            ConfigMigrator.Migrate(raw3);
            Assert.Equal((long)CheatConfig.CurrentSchemaVersion, ConvertToLong(raw3["schemaVersion"]));
        }

        // ---- BackupCorruptFile ---------------------------------------------

        [Fact]
        public void BackupCorruptFile_Copies_File_With_Timestamped_Suffix()
        {
            string srcPath = Path1();
            byte[] originalBytes = Encoding.UTF8.GetBytes("{ \"corrupt\": true ");
            File.WriteAllBytes(srcPath, originalBytes);

            string backupPath = ConfigMigrator.BackupCorruptFile(srcPath);

            Assert.NotNull(backupPath);
            Assert.True(File.Exists(backupPath));
            Assert.EndsWith(".bak.json", backupPath, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(srcPath, backupPath);

            // 备份必须与原文件字节级一致
            byte[] backedUpBytes = File.ReadAllBytes(backupPath);
            Assert.Equal(originalBytes, backedUpBytes);

            // 原文件不应被删除
            Assert.True(File.Exists(srcPath));

            // 文件名形如 JinguCheat.Cheats.<yyyyMMdd_HHmmss>.bak.json
            string fileName = Path.GetFileName(backupPath);
            Assert.StartsWith("JinguCheat.Cheats.", fileName, StringComparison.Ordinal);
        }

        [Fact]
        public void BackupCorruptFile_When_Source_Missing_Returns_Null()
        {
            string ghost = Path1("ghost.json");
            string backup = ConfigMigrator.BackupCorruptFile(ghost);
            Assert.Null(backup);
        }

        [Fact]
        public void BackupCorruptFile_With_Null_Or_Empty_Path_Returns_Null()
        {
            Assert.Null(ConfigMigrator.BackupCorruptFile(null));
            Assert.Null(ConfigMigrator.BackupCorruptFile(string.Empty));
        }

        [Fact]
        public void BackupCorruptFile_Twice_In_Same_Second_Generates_Distinct_Names()
        {
            string srcPath = Path1();
            File.WriteAllText(srcPath, "{}", Encoding.UTF8);

            string b1 = ConfigMigrator.BackupCorruptFile(srcPath);
            string b2 = ConfigMigrator.BackupCorruptFile(srcPath);

            Assert.NotNull(b1);
            Assert.NotNull(b2);
            Assert.NotEqual(b1, b2);
            Assert.True(File.Exists(b1));
            Assert.True(File.Exists(b2));
        }

        // ---- ConfigStore 集成 ----------------------------------------------

        [Fact]
        public void ConfigStore_Load_Migrates_V0_File_Up_To_Current()
        {
            // 写一份"无 schemaVersion 字段"的配置文件，模拟来自更老版本的修改器。
            var raw = new Dictionary<string, object>
            {
                { "activeProfile", "default" },
                { "profiles", new Dictionary<string, object>
                    {
                        { "default", new Dictionary<string, object>
                            {
                                { "modules", new Dictionary<string, object>
                                    {
                                        { "player", new Dictionary<string, object>
                                            {
                                                { "lockHp", true },
                                                { "tiLiTarget", 555L }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };
            string json = MiniJson.Serialize(raw);
            File.WriteAllBytes(Path1(), Encoding.UTF8.GetBytes(json));

            var store = new ConfigStore(Path1());
            store.Load();

            // 加载后内存中的 SchemaVersion 是当前版本，原配置内容保留
            Assert.Equal(CheatConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
            Assert.True(store.Current.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp);
            Assert.Equal(555, store.Current.Profiles[CheatConfig.DefaultProfileName].Modules.Player.TiLiTarget);
        }

        [Fact]
        public void ConfigStore_Load_When_Future_SchemaVersion_Backups_File_And_Falls_Back()
        {
            // 写一份 schemaVersion 高于当前版本的配置，迁移器应抛异常 → ConfigStore 备份 + 默认。
            var raw = new Dictionary<string, object>
            {
                { "schemaVersion", 999L },
                { "activeProfile", "default" },
                { "profiles", new Dictionary<string, object>
                    {
                        { "default", new Dictionary<string, object>() }
                    }
                }
            };
            string json = MiniJson.Serialize(raw);
            File.WriteAllBytes(Path1(), Encoding.UTF8.GetBytes(json));

            var store = new ConfigStore(Path1());
            store.Load(); // 不抛异常

            // 1) 内存中是默认配置
            Assert.Equal(CheatConfig.CurrentSchemaVersion, store.Current.SchemaVersion);
            Assert.False(store.Current.Profiles[CheatConfig.DefaultProfileName].Modules.Player.LockHp);

            // 2) 备份文件存在于同目录
            var bakFiles = Directory.GetFiles(_tempDir, "*.bak.json");
            Assert.Single(bakFiles);
            Assert.EndsWith(".bak.json", bakFiles[0], StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ConfigStore_Load_When_Json_Malformed_Backups_File_And_Falls_Back()
        {
            // 写入坏 JSON：MiniJson.Deserialize 抛 FormatException，ConfigStore 走 parseEx 分支。
            File.WriteAllText(Path1(), "{ this is not json", Encoding.UTF8);

            var store = new ConfigStore(Path1());
            store.Load();

            Assert.Equal(CheatConfig.DefaultProfileName, store.Current.ActiveProfile);

            // 解析失败也应触发备份，方便用户事后恢复。
            var bakFiles = Directory.GetFiles(_tempDir, "*.bak.json");
            Assert.Single(bakFiles);
        }

        // ---- helpers --------------------------------------------------------

        private static long ConvertToLong(object value)
        {
            switch (value)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case float f: return (long)f;
                default: return Convert.ToInt64(value);
            }
        }
    }
}
