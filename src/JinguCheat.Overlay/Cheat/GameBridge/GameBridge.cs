using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Bootstrap;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 反射缓存层主体。承担"反射缓存 + 主线程派发 + 类型转换"三件事，
    /// 是 Cheat_Module 与游戏内存交互的唯一入口。详见 design.md §6 Game_Bridge。
    /// </summary>
    /// <remarks>
    /// 用 <c>partial</c> 拆分实现：
    /// <list type="bullet">
    /// <item><description><c>GameBridge.cs</c>（本文件）：构造、依赖注入、健康检查；</description></item>
    /// <item><description><c>GameBridge.Reflection.cs</c>：读 / 写 / Invoke / Enum / ConvertIfNeeded 等强类型 API。</description></item>
    /// </list>
    /// 任务 2.3 已实现读 / 异步写 / 同步写 / Invoke / EnumValue / ConvertIfNeeded；
    /// 任务 2.4 实现 <see cref="CheckSymbols(string, IReadOnlyList{string})"/> 真实校验。
    /// </remarks>
    public sealed partial class GameBridge
    {
        // ---- 依赖（构造期注入）------------------------------------------
        private readonly ReflectionCache _cache;
        private readonly MonoSingletonProbe _singletons;
        private readonly Action<Action> _scheduler;
        private readonly Bootstrap.TaggedLogger _log;

        /// <summary>
        /// 主线程派发队列长度计数器：默认绑定到
        /// <see cref="MainThreadDispatcher.PendingCount"/>，测试可注入桩函数模拟"队列拥塞"。
        /// 配合 <see cref="BusyThreshold"/> 在每个异步写入口前做队列长度保护（任务 2.5 / R24.8）。
        /// </summary>
        private readonly Func<int> _pendingCounter;

        /// <summary>
        /// 拥塞反馈通道：队列长度超过 <see cref="BusyThreshold"/> 时被调用，
        /// 收到一条本地化的 "修改器繁忙，请稍后再试" 文案。
        /// </summary>
        /// <remarks>
        /// 任务 4.4 落地 <c>CheatEventStream.PushToast(text, ToastLevel.Warning)</c>
        /// 之前先用 <see cref="Action{String}"/> 做最小依赖：CheatManager 在装配时通过
        /// <see cref="SetBusyToastSink(Action{string})"/> 把真实通道塞进来；测试可直接捕获文案。
        /// </remarks>
        private Action<string> _busyToastSink;

        // ---- 构造 -------------------------------------------------------

        /// <summary>
        /// 默认构造：内部新建 <see cref="ReflectionCache"/> / <see cref="MonoSingletonProbe"/>，
        /// 异步写操作走 <see cref="MainThreadDispatcher.Schedule"/>，
        /// 队列计数绑定 <see cref="MainThreadDispatcher.PendingCount"/>。
        /// </summary>
        /// <param name="log">
        /// 标签日志器，用于记录反射 / 转换 / 主线程回调中的异常。允许 null。
        /// 任务 6.7 会把项目专用的 <c>JinguCheat.Overlay.Cheat.TaggedLogger</c> 替换进来；
        /// 在那之前直接复用 jingu-cheat-overlay 已交付的 <see cref="Bootstrap.TaggedLogger"/>。
        /// </param>
        public GameBridge(Bootstrap.TaggedLogger log = null)
            : this(MainThreadDispatcher.Schedule, () => MainThreadDispatcher.PendingCount, log)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造：注入自定义的主线程调度器与队列长度桩。
        /// 单元测试可传 <c>action =&gt; action()</c> 让所有"异步写"立即在当前线程同步执行，
        /// 并通过 <paramref name="pendingCounter"/> 模拟任意队列拥塞场景。
        /// </summary>
        /// <param name="scheduler">
        /// 把 <see cref="Action"/> 切到主线程执行的派发器。null 时回退到
        /// <see cref="MainThreadDispatcher.Schedule"/>。
        /// </param>
        /// <param name="pendingCounter">
        /// 主线程队列长度读取器。null 时回退到 <see cref="MainThreadDispatcher.PendingCount"/>，
        /// 用于"队列长度超过 <see cref="BusyThreshold"/> 即拒绝写入"的保护逻辑（R24.8）。
        /// </param>
        /// <param name="log">见默认构造说明。</param>
        internal GameBridge(
            Action<Action> scheduler,
            Func<int> pendingCounter = null,
            Bootstrap.TaggedLogger log = null)
        {
            _scheduler = scheduler ?? MainThreadDispatcher.Schedule;
            _pendingCounter = pendingCounter ?? (() => MainThreadDispatcher.PendingCount);
            _log = log;
            _cache = new ReflectionCache();
            _singletons = new MonoSingletonProbe();
        }

        /// <summary>
        /// 注入"忙碌"反馈通道。CheatManager 在装配 <see cref="Ipc.CheatEventStream"/>
        /// 之后调用一次，把 <c>text =&gt; events.PushToast(text, ToastLevel.Warning)</c> 塞进来。
        /// 多次调用以最后一次为准（覆盖语义，便于测试隔离）。
        /// </summary>
        public void SetBusyToastSink(Action<string> sink)
        {
            _busyToastSink = sink;
        }

        // ---- 暴露给同程序集（含测试）的依赖句柄 -------------------------

        /// <summary>反射缓存。供 <see cref="DBLoadCatalog"/> / <see cref="SaveManagerWrapper"/> 等同程序集组件复用。</summary>
        internal ReflectionCache Cache => _cache;

        /// <summary>单例探测器。供同程序集组件查询 <c>SaveManager.Instance</c> 等。</summary>
        internal MonoSingletonProbe Singletons => _singletons;

        // ---- 健康检查（任务 2.4）------------------------------------------

        /// <summary>
        /// 校验依赖符号清单的可用性，返回 <see cref="HealthReport"/>。详见 design.md §6.4。
        /// </summary>
        /// <remarks>
        /// 解析步骤（每个符号独立判定）：
        /// <list type="number">
        /// <item><description>调用 <see cref="SymbolParser.Parse"/> 切出 (kind, typeName, memberName, paramSpec)；</description></item>
        /// <item><description>无括号形式（<see cref="SymbolKind.TypeOrField"/>）：先按 Type 解析整串；
        ///     失败时把 last <c>.</c> 之前部分按 Type 试 + last <c>.</c> 之后部分按 Field 试；</description></item>
        /// <item><description><see cref="SymbolKind.MethodArity"/>：在 Type 内扫所有同名方法，
        ///     存在 GetParameters().Length 等于 arity 的即视为可用；</description></item>
        /// <item><description><see cref="SymbolKind.MethodSignature"/>：把每个形参类型经
        ///     <see cref="SymbolParser.MapPrimitiveAlias"/> 与 <see cref="ReflectionCache.ResolveType"/>
        ///     还原为 <see cref="Type"/>，再调 <see cref="ReflectionCache.ResolveMethod"/> 精确签名解析。</description></item>
        /// </list>
        /// 任意一步失败：把 <b>原始符号串</b>（未拆解前）加入 <see cref="ReflectionCache._knownMissing"/>，
        /// 并把它收进返回报告的 <see cref="HealthReport.Missing"/>。
        /// 把"原样写入"作为约束，是为了让上层 health-check UI 能够把 <c>RequiredSymbols</c> 字符串直接显示出来。
        /// </remarks>
        public HealthReport CheckSymbols(string moduleId, IReadOnlyList<string> symbols)
        {
            if (moduleId == null) throw new ArgumentNullException(nameof(moduleId));
            int total = symbols?.Count ?? 0;
            if (total == 0) return new HealthReport(moduleId, 0, 0, Array.Empty<string>());

            var missing = new List<string>();
            for (int i = 0; i < total; i++)
            {
                string raw = symbols[i];
                if (string.IsNullOrEmpty(raw))
                {
                    // 空字符串没法解析也没法标记，统一计入 missing 但不污染 _knownMissing
                    missing.Add(raw ?? string.Empty);
                    continue;
                }
                if (!IsSymbolAvailable(raw))
                {
                    _cache.MarkUnavailable(raw);
                    missing.Add(raw);
                }
            }
            return new HealthReport(moduleId, total, total - missing.Count, missing);
        }

        /// <summary>
        /// 单个符号的可用性判定。<see langword="true"/> 表示能在反射缓存内找到对应 Type / Field / Method。
        /// </summary>
        /// <remarks>
        /// 探查路径走 <see cref="ReflectionCache.ProbeType"/> / <see cref="ReflectionCache.ProbeField"/>
        /// / <see cref="ReflectionCache.ProbeMethod"/>，<b>失败不写 <c>_knownMissing</c></b>：
        /// CheckSymbols 在判定 TypeOrField 时会同时尝试"整串作 Type"和"拆 Type+field"两种语义，
        /// 中间步骤的失败若被标记，会让另一种语义的同字符串 key 错误短路。
        /// </remarks>
        private bool IsSymbolAvailable(string raw)
        {
            // 之前已经被 MarkUnavailable 永久标记：直接短路（与 CheatModuleBase 多次 GetHealth 复查路径一致）
            if (!_cache.IsAvailable(raw)) return false;

            var parsed = SymbolParser.Parse(raw);
            switch (parsed.Kind)
            {
                case SymbolKind.Invalid:
                    return false;

                case SymbolKind.TypeOrField:
                    return CheckTypeOrField(parsed);

                case SymbolKind.MethodArity:
                    return CheckMethodByArity(parsed);

                case SymbolKind.MethodSignature:
                    return CheckMethodBySignature(parsed);

                default:
                    return false;
            }
        }

        // ---- TypeOrField ----------------------------------------------------

        private bool CheckTypeOrField(ParsedSymbol parsed)
        {
            // 1) 先按整串当 Type 试：命名空间形 Foo.Bar.Baz / 嵌套类 Foo.Bar+Inner 都走 ProbeType 内置 fallback。
            if (_cache.ProbeType(parsed.Raw) != null) return true;

            // 2) 没有 dot 则只能是 Type，且上一步已失败。
            if (parsed.MemberName == null) return false;

            // 3) Type.field 多级回退：从最深一层 dot 开始拆，向左逐级。
            //    例如 "Outer.Inner.field" 先试 Outer.Inner / field，失败再试 Outer / Inner.field。
            string raw = parsed.Raw;
            int dot = raw.LastIndexOf('.');
            while (dot > 0 && dot < raw.Length - 1)
            {
                string typeName = raw.Substring(0, dot);
                string fieldName = raw.Substring(dot + 1);
                var t = _cache.ProbeType(typeName);
                if (t != null && _cache.ProbeField(t, fieldName) != null) return true;
                dot = raw.LastIndexOf('.', dot - 1);
            }
            return false;
        }

        // ---- MethodArity ---------------------------------------------------

        private bool CheckMethodByArity(ParsedSymbol parsed)
        {
            var owner = _cache.ProbeType(parsed.TypeName);
            if (owner == null) return false;
            return _cache.ProbeMethodByArity(owner, parsed.MemberName, parsed.Arity);
        }

        // ---- MethodSignature -----------------------------------------------

        private bool CheckMethodBySignature(ParsedSymbol parsed)
        {
            var owner = _cache.ProbeType(parsed.TypeName);
            if (owner == null) return false;

            int n = parsed.ParamTypes.Length;
            var paramTypes = new Type[n];
            for (int i = 0; i < n; i++)
            {
                string nm = parsed.ParamTypes[i];
                Type t = SymbolParser.MapPrimitiveAlias(nm) ?? _cache.ProbeType(nm);
                if (t == null) return false;
                paramTypes[i] = t;
            }
            return _cache.ProbeMethod(owner, parsed.MemberName, paramTypes) != null;
        }
    }
}
