using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// xUnit Collection 定义：把所有会触动 <see cref="JinguCheat.Overlay.Cheat.TaggedLogger"/>
    /// 静态状态（<c>_logDir</c> / <c>_initialized</c>）的测试类放进同一 Collection 串行执行。
    /// </summary>
    /// <remarks>
    /// xUnit 默认按 class 并行：
    /// <list type="bullet">
    /// <item><description><see cref="TaggedLoggerTests"/> 直接调 <c>TaggedLogger.Initialize</c>，
    /// 验证私有目录下的写入与切分。</description></item>
    /// <item><description><see cref="CheatManagerTests"/> 通过 <c>CheatManager.Initialize</c>
    /// 间接覆盖 <c>_logDir</c>，会污染前者的 sub-test。</description></item>
    /// </list>
    /// 共享同一 Collection 名后两组测试互斥串行，互不污染。
    /// </remarks>
    [CollectionDefinition(Name)]
    public sealed class TaggedLoggerStaticStateCollection
    {
        public const string Name = "TaggedLoggerStaticState";
    }
}
