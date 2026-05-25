using System;
using System.IO;
using System.Linq;
using System.Text;
using JinguCheat.Overlay.Cheat;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// TaggedLogger 单元测试。详见 design.md §"日志切分与清理"、R24.5、tasks.md 6.7。
    /// </summary>
    /// <remarks>
    /// 验证目标：
    /// <list type="bullet">
    /// <item><description>未 <c>Initialize</c> 时调用 <c>Info/Warning/Error/Exception</c> 静默丢弃，不抛异常。</description></item>
    /// <item><description><c>Initialize</c> 自动创建目录。</description></item>
    /// <item><description>启动期清理：早于 7 天前 mtime 的日志被删除，保留近期文件。</description></item>
    /// <item><description>清理只匹配本插件命名格式，不动其他文件。</description></item>
    /// <item><description>滚动：阈值被超过时切到 <c>.1</c>；继续超过时再切到 <c>.2</c>。</description></item>
    /// <item><description><c>Info/Warning/Error/Exception</c> 各自写入预期 level 与 tag 段。</description></item>
    /// </list>
    /// </remarks>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class TaggedLoggerTests : IDisposable
    {
        private readonly string _testDir;

        public TaggedLoggerTests()
        {
            // 每个测试用独立子目录，避免并发污染（xUnit 默认按类串行，跨类并发）。
            _testDir = Path.Combine(
                Path.GetTempPath(),
                "JinguCheat.TaggedLoggerTests",
                Guid.NewGuid().ToString("N"));
            // 不预创建：要验证 Initialize 自己会创建。
            TaggedLogger.ResetForTests();
        }

        public void Dispose()
        {
            TaggedLogger.ResetForTests();
            try
            {
                if (Directory.Exists(_testDir))
                    Directory.Delete(_testDir, recursive: true);
            }
            catch
            {
                // 测试清理失败不影响断言结论
            }
        }

        // ---- 静默丢弃 -------------------------------------------------------

        [Fact]
        public void Methods_BeforeInitialize_AreSilent()
        {
            var log = new TaggedLogger("Silent");

            // 不应抛任何异常
            log.Info("hello");
            log.Warning("warn");
            log.Error("err");
            log.Exception("oops", new InvalidOperationException("boom"));

            // 也不应隐式生成任何文件
            Assert.False(Directory.Exists(_testDir));
        }

        // ---- Initialize ---------------------------------------------------

        [Fact]
        public void Initialize_CreatesLogDirectory()
        {
            Assert.False(Directory.Exists(_testDir));

            TaggedLogger.Initialize(_testDir);

            Assert.True(Directory.Exists(_testDir));
            Assert.Equal(_testDir, TaggedLogger.LogDirectoryForTests);
        }

        [Fact]
        public void Initialize_WithNullOrEmpty_DoesNothing()
        {
            TaggedLogger.Initialize(null);
            Assert.Null(TaggedLogger.LogDirectoryForTests);

            TaggedLogger.Initialize(string.Empty);
            Assert.Null(TaggedLogger.LogDirectoryForTests);
        }

        // ---- 写入与级别 ---------------------------------------------------

        [Fact]
        public void Info_Warning_Error_WriteExpectedLines()
        {
            TaggedLogger.Initialize(_testDir);
            var log = new TaggedLogger("UnitTest");

            log.Info("info-msg");
            log.Warning("warn-msg");
            log.Error("error-msg");

            string content = ReadTodayLog();
            Assert.Contains("[INFO ]", content);
            Assert.Contains("[WARN ]", content);
            Assert.Contains("[ERROR]", content);
            Assert.Contains("[UnitTest]", content);
            Assert.Contains("info-msg", content);
            Assert.Contains("warn-msg", content);
            Assert.Contains("error-msg", content);
        }

        [Fact]
        public void Exception_WritesTypeAndMessage()
        {
            TaggedLogger.Initialize(_testDir);
            var log = new TaggedLogger("ExTag");

            Exception captured;
            try { throw new InvalidOperationException("bad-op"); }
            catch (Exception e) { captured = e; }

            log.Exception("guard-failed", captured);

            string content = ReadTodayLog();
            Assert.Contains("[ERROR]", content);
            Assert.Contains("[ExTag]", content);
            Assert.Contains("guard-failed", content);
            Assert.Contains("InvalidOperationException", content);
            Assert.Contains("bad-op", content);
        }

        // ---- 启动期清理 ---------------------------------------------------

        [Fact]
        public void Initialize_DeletesLogsOlderThanRetention()
        {
            Directory.CreateDirectory(_testDir);

            // 8 天前的日志文件 + 滚动后缀文件
            string old = WriteFileWithMtime(
                fileName: "JinguCheat.Cheats.20200101.log",
                content: "old",
                mtime: DateTime.Now.AddDays(-8));
            string oldRolled = WriteFileWithMtime(
                fileName: "JinguCheat.Cheats.20200101.log.1",
                content: "old-rolled",
                mtime: DateTime.Now.AddDays(-9));

            // 1 天前的日志文件，应保留
            string fresh = WriteFileWithMtime(
                fileName: "JinguCheat.Cheats.20991231.log",
                content: "fresh",
                mtime: DateTime.Now.AddDays(-1));

            // 与命名格式不匹配的其他文件，不应被动
            string other = WriteFileWithMtime(
                fileName: "OtherPlugin.20200101.log",
                content: "other",
                mtime: DateTime.Now.AddDays(-30));

            TaggedLogger.Initialize(_testDir);

            Assert.False(File.Exists(old), "8 天前的日志应被清理");
            Assert.False(File.Exists(oldRolled), "8 天前的滚动日志应被清理");
            Assert.True(File.Exists(fresh), "1 天前的日志应保留");
            Assert.True(File.Exists(other), "非本插件命名的文件不应被动");
        }

        [Fact]
        public void Initialize_WithEmptyDirectory_DoesNotThrow()
        {
            Directory.CreateDirectory(_testDir);
            // 不应抛
            TaggedLogger.Initialize(_testDir);
            Assert.Equal(_testDir, TaggedLogger.LogDirectoryForTests);
        }

        // ---- 滚动 ---------------------------------------------------------

        [Fact]
        public void Write_OverThreshold_RollsToDot1AndDot2()
        {
            // 把阈值设小一点，避免真写 50MB
            TaggedLogger.Initialize(_testDir);
            try
            {
                TaggedLogger.MaxFileSizeBytes = 256; // 极小阈值便于触发滚动

                var log = new TaggedLogger("Roll");
                string today = DateTime.Now.ToString("yyyyMMdd");
                string activePath = Path.Combine(_testDir, "JinguCheat.Cheats." + today + ".log");

                // 写第一段：填满到阈值
                log.Info(new string('a', 300));
                Assert.True(File.Exists(activePath));
                Assert.False(File.Exists(activePath + ".1"),
                    "首次写入即便单行超阈值，也只写主文件，不应在写入前滚动");

                // 写第二段：触发滚动到 .1
                log.Info(new string('b', 300));
                Assert.True(File.Exists(activePath + ".1"), ".1 应当存在");
                string dot1 = File.ReadAllText(activePath + ".1");
                Assert.Contains("aaa", dot1);

                // 写第三段：再触发一次，主文件 → .1，原 .1 → .2
                log.Info(new string('c', 300));
                Assert.True(File.Exists(activePath + ".2"), ".2 应当存在");
                string dot2 = File.ReadAllText(activePath + ".2");
                Assert.Contains("aaa", dot2);
                string dot1After = File.ReadAllText(activePath + ".1");
                Assert.Contains("bbb", dot1After);
            }
            finally
            {
                TaggedLogger.MaxFileSizeBytes = 50L * 1024 * 1024;
            }
        }

        [Fact]
        public void Write_BelowThreshold_DoesNotRoll()
        {
            TaggedLogger.Initialize(_testDir);

            var log = new TaggedLogger("NoRoll");
            string today = DateTime.Now.ToString("yyyyMMdd");
            string activePath = Path.Combine(_testDir, "JinguCheat.Cheats." + today + ".log");

            log.Info("a");
            log.Info("b");
            log.Info("c");

            Assert.True(File.Exists(activePath));
            Assert.False(File.Exists(activePath + ".1"));
        }

        // ---- 工具 ---------------------------------------------------------

        private string ReadTodayLog()
        {
            string today = DateTime.Now.ToString("yyyyMMdd");
            string path = Path.Combine(_testDir, "JinguCheat.Cheats." + today + ".log");
            Assert.True(File.Exists(path), $"未生成预期日志文件：{path}");
            return File.ReadAllText(path, Encoding.UTF8);
        }

        private string WriteFileWithMtime(string fileName, string content, DateTime mtime)
        {
            Directory.CreateDirectory(_testDir);
            string path = Path.Combine(_testDir, fileName);
            File.WriteAllText(path, content, Encoding.UTF8);
            File.SetLastWriteTime(path, mtime);
            return path;
        }
    }
}
