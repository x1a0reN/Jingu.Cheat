using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// <c>Assembly-CSharp.dll</c> 兼容性自检工具(R24.1, design.md §15.5)。
    /// </summary>
    /// <remarks>
    /// 设计要点:
    /// <list type="bullet">
    /// <item><description><b>纯静态、零依赖</b>:不持有 <see cref="GameBridge.GameBridge"/> /
    ///   <see cref="Ipc.CheatEventStream"/> 等运行时引用,只接受文件路径与已知 hash 列表,
    ///   方便 <see cref="CheatManager.Initialize"/> 在装配早期(<c>ConfigStore.Load</c> 之后)就调用,
    ///   也方便单元测试通过临时文件直接验证。</description></item>
    /// <item><description><b>不向上抛异常</b>:文件不存在 / IO 失败 / SHA-256 计算异常一律返回
    ///   <see cref="CompatibilityStatus.Unknown"/>,由调用方决定是 <c>cheatLog.Warning</c> 还是
    ///   <c>events.PushBanner</c>。修改器在生产路径上"自检失败 ≠ 启动失败"。</description></item>
    /// <item><description><b>不阻塞</b>:本类不调用任何 <c>HealthReport</c> 流程。任务说明明确要求
    ///   "横幅非阻塞,缺失符号由各模块 HealthReport 单独暴露"——hash 不匹配只对 UI 弹一次横幅,
    ///   不影响模块装配 / Tick 调度。</description></item>
    /// </list>
    /// 与 <see cref="Config.CheatConfig.KnownAssemblyHashes"/> 配套:用户首次部署时
    /// 列表通常为空,Banner 会被推一次提醒"游戏版本可能不兼容";确认无问题后,
    /// 用户把当前 hash 写入配置即可消除提醒。
    /// </remarks>
    public static class AssemblyCompatibilityCheck
    {
        /// <summary>Unity 数据目录默认名(与 <c>JinGu.exe</c> 同级)。</summary>
        public const string GameDataDirName = "JinGu_Data";

        /// <summary>托管程序集所在子目录(<c>JinGu_Data/Managed</c>)。</summary>
        public const string ManagedDirName = "Managed";

        /// <summary>需要做 SHA-256 自检的文件名。</summary>
        public const string AssemblyFileName = "Assembly-CSharp.dll";

        /// <summary>
        /// 兼容性状态:用于让 <see cref="CheatManager.Initialize"/> 区分"读不到文件"(Unknown)与
        /// "读到了但不在已知列表"(Mismatch),前者只写日志、后者额外推 Banner。
        /// </summary>
        public enum CompatibilityStatus
        {
            /// <summary>无法计算 hash:文件不存在 / 路径非法 / IO 失败。</summary>
            Unknown = 0,

            /// <summary>已知兼容版本(hash 命中 <c>KnownAssemblyHashes</c>)。</summary>
            Match = 1,

            /// <summary>未在已知列表(<c>KnownAssemblyHashes</c> 为空 / 全部不匹配)。</summary>
            Mismatch = 2,
        }

        /// <summary>自检结果:状态 + 计算出的 hash(<see cref="CompatibilityStatus.Unknown"/> 时为 null)。</summary>
        public readonly struct CheckResult
        {
            /// <summary>SHA-256 十六进制小写字符串,长度 64;<see cref="Status"/> 为 Unknown 时为 null。</summary>
            public string Hash { get; }

            /// <summary>当前自检状态。</summary>
            public CompatibilityStatus Status { get; }

            /// <summary>构造结果。</summary>
            public CheckResult(string hash, CompatibilityStatus status)
            {
                Hash = hash;
                Status = status;
            }
        }

        /// <summary>
        /// 把游戏根目录拼接为 <c>&lt;gameRoot&gt;/JinGu_Data/Managed/Assembly-CSharp.dll</c>。
        /// </summary>
        /// <param name="gameRoot">游戏根目录(JinGu.exe 所在目录)。</param>
        /// <returns>绝对路径;<paramref name="gameRoot"/> 为空时返回 null。</returns>
        public static string ResolveAssemblyPath(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot)) return null;
            return Path.Combine(gameRoot, GameDataDirName, ManagedDirName, AssemblyFileName);
        }

        /// <summary>
        /// 计算指定文件的 SHA-256,返回十六进制小写字符串。
        /// 文件不存在 / 读取失败一律返回 null,不抛异常。
        /// </summary>
        /// <param name="filePath">要计算 hash 的文件绝对路径。</param>
        /// <returns>64 字符长度的小写 hex,或 null。</returns>
        public static string ComputeSha256(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return null;

            try
            {
                if (!File.Exists(filePath)) return null;

                // SHA256.Create 在 .NET Framework 4.7.2 与 Unity China 精简 mscorlib 上均已确认存在。
                // 用 FileStream + 流式 ComputeHash,避免 60+MB 的 Assembly-CSharp.dll 一次性加载到内存。
                using (var sha = SHA256.Create())
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] hashBytes = sha.ComputeHash(fs);
                    var sb = new StringBuilder(hashBytes.Length * 2);
                    for (int i = 0; i < hashBytes.Length; i++)
                    {
                        sb.Append(hashBytes[i].ToString("x2"));
                    }
                    return sb.ToString();
                }
            }
            catch
            {
                // 包括但不限于:UnauthorizedAccessException / IOException / PathTooLongException。
                // 自检失败不能拖垮主控启动,统一降级为 Unknown。
                return null;
            }
        }

        /// <summary>
        /// 对指定 DLL 路径与已知 hash 列表执行自检。
        /// </summary>
        /// <param name="assemblyPath">待自检的 DLL 绝对路径。</param>
        /// <param name="knownHashes">
        /// 已知兼容版本的 SHA-256 列表。允许 null / 空集合;均视为"未配置基线",当前文件存在则返回 Mismatch。
        /// 比对采用 <see cref="StringComparison.OrdinalIgnoreCase"/>,容忍用户配置时大小写不一致。
        /// </param>
        /// <returns>包含 hash + 状态的 <see cref="CheckResult"/>。</returns>
        public static CheckResult Check(string assemblyPath, IEnumerable<string> knownHashes)
        {
            string hash = ComputeSha256(assemblyPath);
            if (hash == null)
            {
                return new CheckResult(null, CompatibilityStatus.Unknown);
            }

            // knownHashes 为 null 或空 → 视为 Mismatch(任务 14.6 显式约定:空列表也要推 Banner)。
            if (knownHashes != null)
            {
                foreach (var known in knownHashes)
                {
                    if (string.IsNullOrEmpty(known)) continue;
                    if (string.Equals(known, hash, StringComparison.OrdinalIgnoreCase))
                    {
                        return new CheckResult(hash, CompatibilityStatus.Match);
                    }
                }
            }

            return new CheckResult(hash, CompatibilityStatus.Mismatch);
        }
    }
}
