using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="AssemblyCompatibilityCheck"/> 与 <c>CheatManager.RunAssemblyCompatibilityCheck</c>
    /// 的兼容性自检测试。任务 6.6 / R24.1 / design.md §15.5。
    /// </summary>
    /// <remarks>
    /// 集成路径用 <c>internal</c> 入口直接驱动,避免依赖 <see cref="CheatSharedSegment"/> 默认命名段
    /// 与并行测试串扰。
    /// </remarks>
    public sealed class AssemblyCompatibilityCheckTests : IDisposable
    {
        private readonly List<string> _tempPaths = new List<string>();
        private readonly List<IDisposable> _disposables = new List<IDisposable>();

        public void Dispose()
        {
            foreach (var d in _disposables)
            {
                try { d.Dispose(); } catch { /* swallow */ }
            }
            foreach (var p in _tempPaths)
            {
                try
                {
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                    else if (File.Exists(p)) File.Delete(p);
                }
                catch { /* swallow */ }
            }
        }

        // ---- 工具:在临时游戏根目录下创建 JinGu_Data/Managed/Assembly-CSharp.dll -----

        private string CreateGameRootWithAssembly(byte[] payload)
        {
            string root = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_AsmCheck_" + Guid.NewGuid().ToString("N"));
            string managed = Path.Combine(root, AssemblyCompatibilityCheck.GameDataDirName,
                AssemblyCompatibilityCheck.ManagedDirName);
            Directory.CreateDirectory(managed);
            File.WriteAllBytes(Path.Combine(managed, AssemblyCompatibilityCheck.AssemblyFileName), payload);
            _tempPaths.Add(root);
            return root;
        }

        private static string ExpectedSha256(byte[] payload)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(payload);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // 自带 ring fixture(避免依赖 CheatSharedSegment 默认命名段)
        private sealed class EventRingFixture : IDisposable
        {
            public const long Offset = 0;
            public const uint Capacity = 16 * 1024;
            private readonly MemoryMappedFile _mmf;
            private readonly MemoryMappedViewAccessor _accessor;
            public RingBufferReader Reader { get; }
            public RingBufferWriter Writer { get; }

            public EventRingFixture()
            {
                long total = CheatControlConstants.RingHeaderSize + Capacity;
                _mmf = MemoryMappedFile.CreateNew(null, total);
                _accessor = _mmf.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
                RingBufferLayout.WriteHeader(_accessor, Offset, Capacity);
                Reader = new RingBufferReader(_accessor, Offset, Capacity);
                Writer = new RingBufferWriter(_accessor, Offset, Capacity);
            }

            public void Dispose()
            {
                _accessor.Dispose();
                _mmf.Dispose();
            }
        }

        private EventRingFixture NewRing()
        {
            var f = new EventRingFixture();
            _disposables.Add(f);
            return f;
        }

        private static string DequeueBody(RingBufferReader reader)
        {
            if (!reader.TryDequeue(out var frame)) return null;
            uint length = BitConverter.ToUInt32(frame, 0);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // =================================================================
        // ResolveAssemblyPath / ComputeSha256
        // =================================================================

        [Fact]
        public void ResolveAssemblyPath_BuildsExpectedPath()
        {
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(@"D:\Games\JinGu");
            Assert.EndsWith(@"JinGu_Data\Managed\Assembly-CSharp.dll", path);
        }

        [Fact]
        public void ResolveAssemblyPath_NullOrEmpty_ReturnsNull()
        {
            Assert.Null(AssemblyCompatibilityCheck.ResolveAssemblyPath(null));
            Assert.Null(AssemblyCompatibilityCheck.ResolveAssemblyPath(string.Empty));
        }

        [Fact]
        public void ComputeSha256_KnownPayload_MatchesReference()
        {
            byte[] payload = Encoding.UTF8.GetBytes("hello jingu");
            string file = Path.GetTempFileName();
            _tempPaths.Add(file);
            File.WriteAllBytes(file, payload);

            string expected = ExpectedSha256(payload);
            string actual = AssemblyCompatibilityCheck.ComputeSha256(file);

            Assert.Equal(expected, actual);
            Assert.Equal(64, actual.Length);
            Assert.DoesNotContain('A', actual);
            Assert.DoesNotContain('F', actual);
        }

        [Fact]
        public void ComputeSha256_DifferentPayloads_ProduceDifferentHash()
        {
            string f1 = Path.GetTempFileName();
            string f2 = Path.GetTempFileName();
            _tempPaths.Add(f1);
            _tempPaths.Add(f2);
            File.WriteAllBytes(f1, Encoding.UTF8.GetBytes("payload-A"));
            File.WriteAllBytes(f2, Encoding.UTF8.GetBytes("payload-B"));

            string h1 = AssemblyCompatibilityCheck.ComputeSha256(f1);
            string h2 = AssemblyCompatibilityCheck.ComputeSha256(f2);
            Assert.NotEqual(h1, h2);
        }

        [Fact]
        public void ComputeSha256_MissingFile_ReturnsNull()
        {
            Assert.Null(AssemblyCompatibilityCheck.ComputeSha256(@"D:\not\exist\nope.dll"));
            Assert.Null(AssemblyCompatibilityCheck.ComputeSha256(null));
            Assert.Null(AssemblyCompatibilityCheck.ComputeSha256(string.Empty));
        }

        // =================================================================
        // Check
        // =================================================================

        [Fact]
        public void Check_FileMissing_ReturnsUnknown()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_AsmCheckMissing_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            _tempPaths.Add(root);
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(root);

            var result = AssemblyCompatibilityCheck.Check(path, new[] { "anything" });
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Unknown, result.Status);
            Assert.Null(result.Hash);
        }

        [Fact]
        public void Check_HashInKnownList_ReturnsMatch()
        {
            byte[] payload = Encoding.UTF8.GetBytes("v1.2.3 assembly bytes");
            string root = CreateGameRootWithAssembly(payload);
            string expected = ExpectedSha256(payload);
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(root);

            var result = AssemblyCompatibilityCheck.Check(path, new[] { "irrelevant", expected });
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Match, result.Status);
            Assert.Equal(expected, result.Hash);
        }

        [Fact]
        public void Check_HashCaseInsensitive_StillMatches()
        {
            byte[] payload = Encoding.UTF8.GetBytes("upper case test");
            string root = CreateGameRootWithAssembly(payload);
            string expectedUpper = ExpectedSha256(payload).ToUpperInvariant();
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(root);

            var result = AssemblyCompatibilityCheck.Check(path, new[] { expectedUpper });
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Match, result.Status);
        }

        [Fact]
        public void Check_HashNotInList_ReturnsMismatch()
        {
            byte[] payload = Encoding.UTF8.GetBytes("modded build");
            string root = CreateGameRootWithAssembly(payload);
            string actual = ExpectedSha256(payload);
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(root);

            var result = AssemblyCompatibilityCheck.Check(path, new[] { "deadbeef", "cafebabe" });
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch, result.Status);
            Assert.Equal(actual, result.Hash);
        }

        [Fact]
        public void Check_KnownHashesNullOrEmpty_ReturnsMismatch()
        {
            // 任务 14.6 显式约定:KnownAssemblyHashes 为空时也要推 Banner。
            byte[] payload = Encoding.UTF8.GetBytes("first deploy");
            string root = CreateGameRootWithAssembly(payload);
            string path = AssemblyCompatibilityCheck.ResolveAssemblyPath(root);

            var result1 = AssemblyCompatibilityCheck.Check(path, null);
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch, result1.Status);

            var result2 = AssemblyCompatibilityCheck.Check(path, new string[0]);
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch, result2.Status);

            var result3 = AssemblyCompatibilityCheck.Check(path, new[] { (string)null, string.Empty });
            Assert.Equal(AssemblyCompatibilityCheck.CompatibilityStatus.Mismatch, result3.Status);
        }

        // =================================================================
        // CheatManager.RunAssemblyCompatibilityCheck 集成
        // =================================================================

        [Fact]
        public void RunCheck_Mismatch_PushesWarningBanner()
        {
            byte[] payload = Encoding.UTF8.GetBytes("unknown build " + Guid.NewGuid());
            string gameRoot = CreateGameRootWithAssembly(payload);
            string configPath = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_Cfg_" + Guid.NewGuid().ToString("N") + ".json");
            _tempPaths.Add(configPath);

            var config = new ConfigStore(configPath);
            config.Load(); // 默认 KnownAssemblyHashes 为空 → Mismatch
            var ring = NewRing();
            var events = new CheatEventStream(ring.Writer);

            CheatManager.RunAssemblyCompatibilityCheck(gameRoot, config, events, log: null);

            string body = DequeueBody(ring.Reader);
            Assert.NotNull(body);
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicBanner + "\"", body);
            Assert.Contains("\"level\":\"warning\"", body);
            Assert.Contains("游戏版本可能不兼容", body);
            // 短 hash 前缀应出现在文案中,便于用户加入 KnownAssemblyHashes
            string expected = ExpectedSha256(payload);
            Assert.Contains(expected.Substring(0, 8), body);

            // 仅一帧 banner,不会被刷
            Assert.Null(DequeueBody(ring.Reader));
        }

        [Fact]
        public void RunCheck_Match_DoesNotPushBanner()
        {
            byte[] payload = Encoding.UTF8.GetBytes("known good build");
            string gameRoot = CreateGameRootWithAssembly(payload);
            string knownHash = ExpectedSha256(payload);

            string configPath = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_Cfg_" + Guid.NewGuid().ToString("N") + ".json");
            _tempPaths.Add(configPath);
            var config = new ConfigStore(configPath);
            config.Load();
            config.Current.KnownAssemblyHashes.Add(knownHash);

            var ring = NewRing();
            var events = new CheatEventStream(ring.Writer);

            CheatManager.RunAssemblyCompatibilityCheck(gameRoot, config, events, log: null);

            // ring 内不应出现任何帧(没推 Banner)
            Assert.Null(DequeueBody(ring.Reader));
        }

        [Fact]
        public void RunCheck_AssemblyMissing_DoesNotPushBanner()
        {
            // game root 存在但没有 Assembly-CSharp.dll → Unknown,只写日志、不推 Banner
            string gameRoot = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_NoAsm_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(gameRoot);
            _tempPaths.Add(gameRoot);

            string configPath = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_Cfg_" + Guid.NewGuid().ToString("N") + ".json");
            _tempPaths.Add(configPath);
            var config = new ConfigStore(configPath);
            config.Load();

            var ring = NewRing();
            var events = new CheatEventStream(ring.Writer);

            CheatManager.RunAssemblyCompatibilityCheck(gameRoot, config, events, log: null);
            Assert.Null(DequeueBody(ring.Reader));
        }

        [Fact]
        public void RunCheck_NullGameRoot_NoBanner_NoThrow()
        {
            string configPath = Path.Combine(Path.GetTempPath(),
                "JinguCheatTest_Cfg_" + Guid.NewGuid().ToString("N") + ".json");
            _tempPaths.Add(configPath);
            var config = new ConfigStore(configPath);
            config.Load();

            var ring = NewRing();
            var events = new CheatEventStream(ring.Writer);

            // 不应抛出异常,且不推 Banner
            CheatManager.RunAssemblyCompatibilityCheck(null, config, events, log: null);
            Assert.Null(DequeueBody(ring.Reader));
        }
    }
}
