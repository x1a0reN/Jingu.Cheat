using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 反射控制台模块 <c>reflection-console</c>。详见 design.md §M20 与 requirements.md R20.2 ~ R20.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 8 个 op:
    /// <list type="number">
    /// <item><description><c>read</c>:读取任意点分路径的当前值(R20.2)。</description></item>
    /// <item><description><c>write</c>:写入字段 / 属性,内置类型转换矩阵(R20.3)。</description></item>
    /// <item><description><c>dump</c>:BFS 展开对象,深度 ≤ 3,集合 ≤ 50,Unity 资源类白名单跳过(R20.4)。</description></item>
    /// <item><description><c>event-trigger</c>:通过 <see cref="EventManagerProxy"/> 触发 EventEnum(R20.6)。</description></item>
    /// <item><description><c>live-watch-add</c> / <c>live-watch-remove</c>:维护 LiveWatch 列表,Tick 内重读并推 <c>live-watch</c> 事件流(R20.5)。</description></item>
    /// <item><description><c>shortcut-save</c> / <c>shortcut-list</c>:命名快捷路径预设(R20.7),最多 50 条、重名覆盖。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>线程模型权衡</b>:写入路径(<c>write</c> op)直接走 <see cref="FieldInfo.SetValue"/> /
    /// <see cref="PropertyInfo.SetValue(object,object,object[])"/>,不走主线程派发。理由:
    /// 反射控制台定位为"开发调试工具",绝大多数字段是 PoD,直接同步写在测试桌面 / 真实游戏
    /// 主线程上下文(IPC pump 由 <c>CheatManager.Tick</c> 在 Unity 主线程驱动)中是安全的;
    /// 若极个别字段触发跨线程依赖,异常会被 try/catch 吞掉并通过响应错误码透出,而不会拖垮整个进程。
    /// </para>
    /// <para>
    /// <b>模块自身状态</b>:LiveWatch 列表与快捷路径都存放在 <see cref="ConfigStore"/>
    /// 当前激活 profile 的 <see cref="ProfileConfig.WatchList"/> /
    /// <see cref="ProfileConfig.ReflectionShortcuts"/>。模块本身无可变状态,
    /// <see cref="CheatModuleBase.Snapshot"/> / <see cref="CheatModuleBase.Restore"/> 走基类默认即可。
    /// </para>
    /// </remarks>
    public sealed class ReflectionConsoleModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "reflection-console";

        /// <summary>LiveWatch tick 间隔(毫秒)。design.md §M20 / R20.5 固定 200ms。</summary>
        public const int LiveWatchTickIntervalMs = 200;

        /// <summary>dump 默认深度上限。R20.4 固定 ≤ 3。</summary>
        public const int DefaultDumpMaxDepth = 3;

        /// <summary>dump 集合元素数量上限。R20.4 固定 ≤ 50。</summary>
        public const int DefaultDumpMaxCollectionLength = 50;

        /// <summary>
        /// dump 时跳过展开的 Unity 资源类型白名单(按 <see cref="Type.FullName"/> 字面比较)。
        /// 这些类型展开会触发隐式 GPU / 资源加载,1 秒预算内根本跑不完(R20.4)。
        /// </summary>
        public static readonly string[] UnityResourceSkipFullNames = new[]
        {
            "UnityEngine.Texture2D",
            "UnityEngine.Material",
            "UnityEngine.Mesh",
            "UnityEngine.GameObject",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Sprite",
        };

        /// <summary>支持的 shortcut.kind 值。</summary>
        public static readonly HashSet<string> AllowedShortcutKinds = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "read", "write", "dump", "event-trigger",
        };

        /// <summary>反射 Field/Property 检索范围(与 PathResolver 一致)。</summary>
        private const BindingFlags MemberFlags =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.FlattenHierarchy;

        // ---- 注入钩子(internal,供单元测试 / 主控装配) -------------------

        /// <summary>
        /// 直接注入 <see cref="PathResolver"/>(覆盖默认在 <see cref="OnRegisterCore"/>
        /// 中基于 <see cref="CheatContext.Bridge"/> 的内部缓存自建)。仅供测试。
        /// </summary>
        internal PathResolver PathResolverOverride { get; set; }

        /// <summary>
        /// 直接注入 <see cref="EventManagerProxy"/>(覆盖默认 <see cref="OnRegisterCore"/>
        /// 中基于 <see cref="CheatContext.Bridge"/> 自建)。仅供测试。
        /// </summary>
        internal EventManagerProxy EventProxyOverride { get; set; }

        // ---- 私有状态 -----------------------------------------------------

        private PathResolver _resolver;
        private EventManagerProxy _events;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "反射控制台";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.All"/> ∪ <see cref="SessionMask.Menu"/>
        /// (位运算上等价于 <see cref="SessionMask.All"/>;按 design.md §M20 字面表达保留 Menu)。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.All | SessionMask.Menu;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <summary>
        /// TickIntervalMs 始终返回 <see cref="LiveWatchTickIntervalMs"/>(200ms),不依赖运行时状态。
        /// 当 WatchList 为空时 <see cref="OnTick"/> 内部直接 short-circuit,不产生 IPC 流量。
        /// </summary>
        public override int TickIntervalMs => LiveWatchTickIntervalMs;

        /// <summary>
        /// 反射控制台的依赖在每条 read/write 路径上单独报错,不在模块层声明。
        /// EventManagerProxy 缺失也只是 event-trigger op 失败,不影响其他 op。
        /// </summary>
        public override IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>
        /// 注入依赖之后构建 <see cref="PathResolver"/> 与 <see cref="EventManagerProxy"/>。
        /// </summary>
        protected override void OnRegisterCore()
        {
            // PathResolver:优先用注入桩;否则基于 Bridge 内部 ReflectionCache + MonoSingletonProbe 自建。
            _resolver = PathResolverOverride;
            if (_resolver == null && Ctx?.Bridge != null)
            {
                _resolver = new PathResolver(Ctx.Bridge.Cache, Ctx.Bridge.Singletons);
            }

            _events = EventProxyOverride;
            if (_events == null && Ctx?.Bridge != null)
            {
                _events = new EventManagerProxy(Ctx.Bridge);
            }
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "read": return HandleRead(req);
                case "write": return HandleWrite(req);
                case "dump": return HandleDump(req);
                case "event-trigger": return HandleEventTrigger(req);
                case "live-watch-add": return HandleLiveWatchAdd(req);
                case "live-watch-remove": return HandleLiveWatchRemove(req);
                case "shortcut-save": return HandleShortcutSave(req);
                case "shortcut-list": return HandleShortcutList();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: read
        // ============================================================

        private CheatResponse HandleRead(CheatRequest req)
        {
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (_resolver == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "PathResolver 未就绪");
            }

            if (!_resolver.TryResolve(path, out var res, out var error))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, error ?? ("路径解析失败: " + path));
            }

            object raw = res.ReadValue();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "path", path },
                { "value", SerializeValue(raw) },
                { "type", res.ValueType?.FullName ?? "<null>" },
                { "isStatic", res.IsStatic },
            });
        }

        // ============================================================
        // op: write
        // ============================================================

        private CheatResponse HandleWrite(CheatRequest req)
        {
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (_resolver == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "PathResolver 未就绪");
            }

            if (!_resolver.TryResolve(path, out var res, out var error))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, error ?? ("路径解析失败: " + path));
            }

            // FinalMember 必须是 Field 或 Property,否则无法 set
            var member = res.FinalMember;
            if (!(member is FieldInfo) && !(member is PropertyInfo))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "路径终点不是字段 / 属性,无法写入: " + path);
            }

            // 1) 取旧值用于响应(失败也返回 null,不阻塞写入)
            object oldValue = res.ReadValue();

            // 2) 类型转换矩阵(R20.3)
            Type targetType = res.ValueType;
            object inputValue;
            try
            {
                inputValue = req.Args != null && req.Args.TryGetValue("value", out var v) ? v : null;
            }
            catch
            {
                inputValue = null;
            }

            ConvertResult convert = ConvertForWrite(inputValue, targetType);
            if (!convert.Ok)
            {
                return CheatResponse.Error(convert.ErrorCode, convert.ErrorMessage);
            }

            // 3) 写入(同步直写,见类注释中的"线程模型权衡")
            try
            {
                if (member is FieldInfo fi)
                {
                    fi.SetValue(fi.IsStatic ? null : res.FinalInstance, convert.Value);
                }
                else
                {
                    var pi = (PropertyInfo)member;
                    var setter = pi.GetSetMethod(true);
                    if (setter == null)
                    {
                        return CheatResponse.Error(
                            CheatIpcServer.ErrorBadRequest,
                            "属性 " + path + " 没有可写 setter");
                    }
                    pi.SetValue(setter.IsStatic ? null : res.FinalInstance, convert.Value, null);
                }
            }
            catch (Exception ex)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "写入失败: " + ex.GetType().Name + " " + ex.Message);
            }

            // 4) 再读一次确认 newValue
            object newValue = res.ReadValue();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "ok", true },
                { "path", path },
                { "oldValue", SerializeValue(oldValue) },
                { "newValue", SerializeValue(newValue) },
            });
        }

        // ============================================================
        // op: dump
        // ============================================================

        private CheatResponse HandleDump(CheatRequest req)
        {
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (_resolver == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "PathResolver 未就绪");
            }

            if (!_resolver.TryResolve(path, out var res, out var error))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, error ?? ("路径解析失败: " + path));
            }

            int maxDepth = req.GetInt("maxDepth", DefaultDumpMaxDepth);
            int maxCollLen = req.GetInt("maxCollectionLength", DefaultDumpMaxCollectionLength);
            if (maxDepth < 1) maxDepth = 1;
            if (maxCollLen < 1) maxCollLen = 1;

            object root = res.ReadValue();
            // ReferenceEqualityComparer 在 .NET Framework 4.7.2 上不存在,自带一个简单包装
            var visited = new HashSet<object>(new ReferenceEqualityComparerCompat());

            object node = DumpValue(root, res.ValueType, maxDepth, maxCollLen, visited, currentDepth: 1);

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "path", path },
                { "rootType", res.ValueType?.FullName ?? "<null>" },
                { "dump", node },
            });
        }

        /// <summary>
        /// 把 <paramref name="value"/> 展开成可序列化的 JSON 节点(<c>{ field, type, value }</c>)。
        /// 集合元素则按数组形式输出,被截断时追加 <c>{ truncated: true, remaining: N }</c>。
        /// </summary>
        private object DumpValue(
            object value,
            Type declaredType,
            int maxDepth,
            int maxCollLen,
            HashSet<object> visited,
            int currentDepth)
        {
            // 1) null:直接返回
            if (value == null) return null;

            Type runtimeType = value.GetType();

            // 2) 基本类型 / string / enum:直接序列化
            if (IsSimpleType(runtimeType))
            {
                return SerializeValue(value);
            }

            // 3) Unity 资源白名单:跳过展开,只标 type
            string fullName = runtimeType.FullName ?? string.Empty;
            for (int i = 0; i < UnityResourceSkipFullNames.Length; i++)
            {
                if (string.Equals(fullName, UnityResourceSkipFullNames[i], StringComparison.Ordinal))
                {
                    return new Dictionary<string, object>
                    {
                        { "type", fullName },
                        { "value", "<skipped:" + fullName + ">" },
                    };
                }
            }

            // 4) 循环引用检查
            if (!runtimeType.IsValueType)
            {
                if (!visited.Add(value))
                {
                    return new Dictionary<string, object>
                    {
                        { "type", fullName },
                        { "value", "<cycle>" },
                    };
                }
            }

            // 5) 深度上限:把值用 ToString() 渲染,避免再下钻
            if (currentDepth > maxDepth)
            {
                return new Dictionary<string, object>
                {
                    { "type", fullName },
                    { "value", "<max-depth>" },
                };
            }

            // 6) IDictionary:展开为 entries 数组
            if (value is IDictionary dict)
            {
                var entries = new List<object>();
                int count = 0;
                int total = dict.Count;
                foreach (DictionaryEntry e in dict)
                {
                    if (count >= maxCollLen)
                    {
                        entries.Add(new Dictionary<string, object>
                        {
                            { "truncated", true },
                            { "remaining", total - count },
                        });
                        break;
                    }
                    object keyNode = SerializeValue(e.Key);
                    object valueNode;
                    try
                    {
                        valueNode = DumpValue(e.Value, e.Value?.GetType(), maxDepth, maxCollLen, visited, currentDepth + 1);
                    }
                    catch (Exception ex)
                    {
                        valueNode = "<error: " + ex.Message + ">";
                    }
                    entries.Add(new Dictionary<string, object>
                    {
                        { "key", keyNode },
                        { "value", valueNode },
                    });
                    count++;
                }
                return new Dictionary<string, object>
                {
                    { "type", fullName },
                    { "kind", "dictionary" },
                    { "count", total },
                    { "entries", entries },
                };
            }

            // 7) IEnumerable(非字符串 / 非字典):展开为 items 数组
            if (value is IEnumerable enumerable && !(value is string))
            {
                var items = new List<object>();
                int count = 0;
                int total = -1;
                if (value is ICollection coll) total = coll.Count;

                foreach (var item in enumerable)
                {
                    if (count >= maxCollLen)
                    {
                        items.Add(new Dictionary<string, object>
                        {
                            { "truncated", true },
                            { "remaining", total < 0 ? -1 : total - count },
                        });
                        break;
                    }
                    object itemNode;
                    try
                    {
                        itemNode = DumpValue(item, item?.GetType(), maxDepth, maxCollLen, visited, currentDepth + 1);
                    }
                    catch (Exception ex)
                    {
                        itemNode = "<error: " + ex.Message + ">";
                    }
                    items.Add(itemNode);
                    count++;
                }
                return new Dictionary<string, object>
                {
                    { "type", fullName },
                    { "kind", "enumerable" },
                    { "count", total },
                    { "items", items },
                };
            }

            // 8) 复合对象:枚举 Public + NonPublic 实例字段
            var fieldNodes = new List<object>();
            FieldInfo[] fields;
            try { fields = runtimeType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); }
            catch { fields = Array.Empty<FieldInfo>(); }

            foreach (var fi in fields)
            {
                object childValue;
                Type childType = fi.FieldType;
                object child;
                try
                {
                    childValue = fi.GetValue(value);
                    child = DumpValue(childValue, childType, maxDepth, maxCollLen, visited, currentDepth + 1);
                }
                catch (Exception ex)
                {
                    child = "<error: " + ex.Message + ">";
                }
                fieldNodes.Add(new Dictionary<string, object>
                {
                    { "field", fi.Name },
                    { "type", childType.FullName ?? childType.Name },
                    { "value", child },
                });
            }

            return new Dictionary<string, object>
            {
                { "type", fullName },
                { "kind", "object" },
                { "fields", fieldNodes },
            };
        }

        // ============================================================
        // op: event-trigger
        // ============================================================

        private CheatResponse HandleEventTrigger(CheatRequest req)
        {
            string eventName = req.GetString("eventName");
            if (string.IsNullOrEmpty(eventName))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "eventName 不能为空");
            }
            if (_events == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "EventManagerProxy 未就绪");
            }

            // params 透传:接受 IList<object> / 缺失视为空数组
            object[] argsArray;
            if (req.Args != null && req.Args.TryGetValue("params", out var raw) && raw is IList<object> list)
            {
                argsArray = new object[list.Count];
                for (int i = 0; i < list.Count; i++) argsArray[i] = list[i];
            }
            else
            {
                argsArray = Array.Empty<object>();
            }

            bool ok;
            try { ok = _events.TrySend(eventName, argsArray); }
            catch (Exception ex)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "event-trigger 异常: " + ex.GetType().Name + " " + ex.Message);
            }

            if (!ok)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "event-trigger 失败:EventEnum / EventManager 不可用,或事件名 '" +
                    eventName + "' 不存在");
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "ok", true },
                { "event", eventName },
            });
        }

        // ============================================================
        // op: live-watch-add / live-watch-remove
        // ============================================================

        private CheatResponse HandleLiveWatchAdd(CheatRequest req)
        {
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (_resolver == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "PathResolver 未就绪");
            }
            // 路径必须能解析(否则后续 tick 会一直白跑)
            if (!_resolver.TryResolve(path, out _, out var error))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    error ?? ("路径解析失败: " + path));
            }

            var profile = GetActiveProfile();
            if (profile == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            var watchList = profile.WatchList ?? (profile.WatchList = new List<string>());

            // 去重
            if (watchList.Contains(path))
            {
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "count", watchList.Count },
                    { "added", false },
                });
            }

            // 上限 16 条
            if (watchList.Count >= CheatConfig.MaxWatchList)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "watchList 已达上限 " + CheatConfig.MaxWatchList);
            }

            watchList.Add(path);
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", watchList.Count },
                { "added", true },
            });
        }

        private CheatResponse HandleLiveWatchRemove(CheatRequest req)
        {
            string path = req.GetString("path");
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }

            var profile = GetActiveProfile();
            if (profile == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            var watchList = profile.WatchList;
            bool removed = watchList != null && watchList.Remove(path);
            if (removed) Ctx?.Config?.MarkDirty();

            int count = watchList?.Count ?? 0;
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", count },
                { "removed", removed },
            });
        }

        // ============================================================
        // op: shortcut-save / shortcut-list
        // ============================================================

        private CheatResponse HandleShortcutSave(CheatRequest req)
        {
            string name = req.GetString("name");
            string path = req.GetString("path");
            string kind = req.GetString("kind", ReflectionShortcut.DefaultKind);
            if (string.IsNullOrEmpty(name))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "name 不能为空");
            }
            if (string.IsNullOrEmpty(path))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "path 不能为空");
            }
            if (!AllowedShortcutKinds.Contains(kind))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "kind 只能是 read / write / dump / event-trigger,实际: " + kind);
            }

            var profile = GetActiveProfile();
            if (profile == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            var shortcuts = profile.ReflectionShortcuts ??
                            (profile.ReflectionShortcuts = new List<ReflectionShortcut>());

            // 重名覆盖:先按 Name 找已有项,有则原地更新
            int existingIndex = -1;
            for (int i = 0; i < shortcuts.Count; i++)
            {
                if (shortcuts[i] != null &&
                    string.Equals(shortcuts[i].Name, name, StringComparison.Ordinal))
                {
                    existingIndex = i;
                    break;
                }
            }

            bool overwrote = false;
            if (existingIndex >= 0)
            {
                shortcuts[existingIndex] = new ReflectionShortcut { Name = name, Path = path, Kind = kind };
                overwrote = true;
            }
            else
            {
                if (shortcuts.Count >= CheatConfig.MaxReflectionShortcuts)
                {
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorBadRequest,
                        "reflectionShortcuts 已达上限 " + CheatConfig.MaxReflectionShortcuts);
                }
                shortcuts.Add(new ReflectionShortcut { Name = name, Path = path, Kind = kind });
            }

            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", shortcuts.Count },
                { "overwrote", overwrote },
            });
        }

        private CheatResponse HandleShortcutList()
        {
            var profile = GetActiveProfile();
            var arr = new List<object>();
            if (profile?.ReflectionShortcuts != null)
            {
                foreach (var s in profile.ReflectionShortcuts)
                {
                    if (s == null) continue;
                    arr.Add(new Dictionary<string, object>
                    {
                        { "name", s.Name ?? string.Empty },
                        { "path", s.Path ?? string.Empty },
                        { "kind", string.IsNullOrEmpty(s.Kind) ? ReflectionShortcut.DefaultKind : s.Kind },
                    });
                }
            }
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "count", arr.Count },
                { "shortcuts", arr },
            });
        }

        // ============================================================
        // Tick (LiveWatch 推送)
        // ============================================================

        /// <summary>
        /// LiveWatch 实现:每 200ms 重读 WatchList,通过 <see cref="CheatEventStream.Push"/>
        /// 节流推送 <c>live-watch</c> 事件流。WatchList 为空时直接返回,不产生 IPC 流量。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var profile = GetActiveProfile();
            var watchList = profile?.WatchList;
            if (watchList == null || watchList.Count == 0) return;

            if (_resolver == null) return;

            var paths = new List<object>(watchList.Count);
            for (int i = 0; i < watchList.Count; i++)
            {
                string p = watchList[i];
                if (string.IsNullOrEmpty(p)) continue;

                if (!_resolver.TryResolve(p, out var res, out var error))
                {
                    paths.Add(new Dictionary<string, object>
                    {
                        { "path", p },
                        { "error", error ?? "unknown" },
                    });
                    continue;
                }

                object raw;
                try { raw = res.ReadValue(); }
                catch (Exception ex)
                {
                    paths.Add(new Dictionary<string, object>
                    {
                        { "path", p },
                        { "error", ex.GetType().Name + ": " + ex.Message },
                    });
                    continue;
                }

                paths.Add(new Dictionary<string, object>
                {
                    { "path", p },
                    { "value", SerializeValue(raw) },
                    { "type", res.ValueType?.FullName ?? "<null>" },
                });
            }

            // 节流走 CheatEventStream 默认表(live-watch = 200ms)
            Ctx?.Events?.Push(CheatEventStream.TopicLiveWatch, new Dictionary<string, object>
            {
                { "paths", paths },
            });
        }

        // ============================================================
        // 类型转换矩阵 (R20.3)
        // ============================================================

        private readonly struct ConvertResult
        {
            public bool Ok { get; }
            public object Value { get; }
            public string ErrorCode { get; }
            public string ErrorMessage { get; }

            private ConvertResult(bool ok, object value, string code, string msg)
            {
                Ok = ok; Value = value; ErrorCode = code; ErrorMessage = msg;
            }

            public static ConvertResult Success(object v) => new ConvertResult(true, v, null, null);
            public static ConvertResult Failure(string code, string msg) =>
                new ConvertResult(false, null, code, msg);
        }

        /// <summary>
        /// 把 <paramref name="raw"/>(来自 IPC JSON,可能是 string / long / double / bool)转换为
        /// <paramref name="targetType"/>。design.md §M20 写入类型转换矩阵 + R20.3。
        /// </summary>
        private static ConvertResult ConvertForWrite(object raw, Type targetType)
        {
            if (targetType == null)
            {
                return ConvertResult.Failure(
                    CheatIpcServer.ErrorUnsupportedType,
                    "目标字段类型为 null");
            }

            string rawText = raw == null ? null : (raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture));

            // String:input 也必须是 string
            if (targetType == typeof(string))
            {
                if (raw == null) return ConvertResult.Success(null);
                if (raw is string s) return ConvertResult.Success(s);
                return ConvertResult.Failure(
                    CheatIpcServer.ErrorBadRequest,
                    "期望 string,实际类型: " + raw.GetType().FullName);
            }

            // Boolean:接受 true/false/1/0
            if (targetType == typeof(bool))
            {
                if (raw is bool b) return ConvertResult.Success(b);
                if (raw is long l) return ConvertResult.Success(l != 0);
                if (raw is int i) return ConvertResult.Success(i != 0);
                if (raw is double d) return ConvertResult.Success(Math.Abs(d) > double.Epsilon);
                if (raw is string str)
                {
                    if (bool.TryParse(str, out var pb)) return ConvertResult.Success(pb);
                    if (str == "1") return ConvertResult.Success(true);
                    if (str == "0") return ConvertResult.Success(false);
                }
                return ConvertResult.Failure(
                    CheatIpcServer.ErrorBadRequest,
                    "期望 bool / 1 / 0 / \"true\" / \"false\",实际: " + (rawText ?? "<null>"));
            }

            // Enum:Enum.Parse(ignoreCase: true)
            if (targetType.IsEnum)
            {
                if (string.IsNullOrEmpty(rawText))
                {
                    return ConvertResult.Failure(
                        CheatIpcServer.ErrorBadRequest,
                        "枚举值不能为空 (期望 " + targetType.FullName + " 的成员名)");
                }
                try
                {
                    return ConvertResult.Success(Enum.Parse(targetType, rawText, ignoreCase: true));
                }
                catch (Exception ex)
                {
                    return ConvertResult.Failure(
                        CheatIpcServer.ErrorBadRequest,
                        "Enum.Parse 失败: " + targetType.FullName + "." + rawText + " (" + ex.Message + ")");
                }
            }

            // Int32 / Int64 / Single / Double:Convert.ChangeType
            if (targetType == typeof(int) || targetType == typeof(long) ||
                targetType == typeof(float) || targetType == typeof(double))
            {
                if (raw == null)
                {
                    return ConvertResult.Failure(
                        CheatIpcServer.ErrorBadRequest,
                        "期望 " + targetType.Name + " 数值,实际: null");
                }
                try
                {
                    object converted = Convert.ChangeType(raw, targetType, CultureInfo.InvariantCulture);
                    return ConvertResult.Success(converted);
                }
                catch (Exception ex)
                {
                    return ConvertResult.Failure(
                        CheatIpcServer.ErrorBadRequest,
                        "数值转换失败: 期望 " + targetType.Name + ",实际 " +
                        (rawText ?? "<null>") + " (" + ex.Message + ")");
                }
            }

            // 其他类型不支持
            return ConvertResult.Failure(
                CheatIpcServer.ErrorUnsupportedType,
                "不支持写入类型: " + targetType.FullName);
        }

        // ============================================================
        // 序列化辅助
        // ============================================================

        /// <summary>
        /// 把反射读到的运行时值序列化成 IPC JSON 友好的形式:
        /// <list type="bullet">
        /// <item>null → null</item>
        /// <item>基本数值 / bool / string → 原样直出</item>
        /// <item>enum → 成员名(<see cref="object.ToString"/> 给的字面量)</item>
        /// <item>其他对象 → 形如 <c>{ type, repr }</c> 的字典,避免把 IDictionary 当成 JSON object 误导 UI。</item>
        /// </list>
        /// 复杂类型仅保留运行时 type 与 ToString 字符串;深度展开请走 <c>dump</c> op。
        /// </summary>
        private static object SerializeValue(object v)
        {
            if (v == null) return null;
            var t = v.GetType();
            if (IsSimpleType(t)) return v;
            if (t.IsEnum) return v.ToString();

            string repr;
            try { repr = v.ToString(); }
            catch (Exception ex) { repr = "<error: " + ex.Message + ">"; }

            return new Dictionary<string, object>
            {
                { "type", t.FullName ?? t.Name },
                { "repr", repr ?? string.Empty },
            };
        }

        private static bool IsSimpleType(Type t)
        {
            if (t == null) return false;
            if (t.IsPrimitive) return true;
            if (t == typeof(string)) return true;
            if (t == typeof(decimal)) return true;
            if (t == typeof(DateTime)) return true;
            return false;
        }

        // ============================================================
        // 内部辅助
        // ============================================================

        /// <summary>取当前激活 profile;<see cref="ConfigStore"/> 缺失时返回 null。</summary>
        private ProfileConfig GetActiveProfile()
        {
            var cfg = Ctx?.Config?.Current;
            if (cfg?.Profiles == null) return null;

            string activeName = string.IsNullOrEmpty(cfg.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : cfg.ActiveProfile;
            cfg.Profiles.TryGetValue(activeName, out var profile);
            return profile;
        }

        /// <summary>
        /// .NET Framework 4.7.2 没有 <c>System.Collections.Generic.ReferenceEqualityComparer</c>;
        /// 自带一个最小可用版本用于 dump 循环引用追踪。
        /// </summary>
        private sealed class ReferenceEqualityComparerCompat : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);

            int IEqualityComparer<object>.GetHashCode(object obj)
                => obj == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }
}
