using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// xUnit Collection 定义：把所有会触动 <c>FakeFightGamePlay.Instance</c> /
    /// <c>FakeSessionSaveManager.Instance</c> / <c>FakeSessionSceneMgr.Instance</c>
    /// 等静态单例字段的 SessionDetector 相关测试类放进同一 Collection 串行执行。
    /// </summary>
    /// <remarks>
    /// xUnit 默认按 class 并行：
    /// <list type="bullet">
    /// <item><description><see cref="SessionDetectorTests"/> 在 <see cref="System.IDisposable.Dispose"/>
    /// 中清理静态单例字段，验证 Combat/Minigame/Field/Menu/Boot 五档优先级。</description></item>
    /// <item><description><see cref="SessionDetectorPropertyTests"/>（任务 6.8）每次 FsCheck 迭代
    /// 都需要重置同一组静态字段，与前者并行会发生赋值竞态、读到对方半装载的状态。</description></item>
    /// </list>
    /// 共享同一 Collection 名后两组测试互斥串行，互不污染。
    /// </remarks>
    [CollectionDefinition(Name)]
    public sealed class SessionDetectorStaticStateCollection
    {
        public const string Name = "SessionDetectorStaticState";
    }
}
