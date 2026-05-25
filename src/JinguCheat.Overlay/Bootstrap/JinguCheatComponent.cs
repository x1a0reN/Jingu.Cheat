using System;
using System.Threading.Tasks;
using JinguCheat.Overlay.Core;
using JinguCheat.Overlay.Input;
using UnityEngine;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 主 MonoBehaviour 宿主。由 <see cref="EntryPoint"/> 在 Unity 主线程动态创建。
    /// </summary>
    public class JinguCheatComponent : MonoBehaviour
    {
        public const string PluginName = "JinguCheat.Overlay";
        public const string PluginVersion = "1.0.0";
        private static readonly TaggedLogger Log = new TaggedLogger("Plugin");

        private PluginConfig _config;
        private OverlayManager _overlayManager;
        private HotkeySystem _hotkeySystem;
        // Cheat 主控（任务 6.5 集成）。与 OverlayManager 同生命周期：
        //   Initialize 在 OverlayManager.Initialize 之后；
        //   Tick 在 OverlayManager.UpdateFrame 之后；
        //   Dispose 在 OverlayManager.Dispose 之前（R1.8）。
        private JinguCheat.Overlay.Cheat.CheatManager _cheatManager;
        private bool _initSuccess;

        private void Awake()
        {
            try
            {
                Log.Info(PluginName + " v" + PluginVersion + " initializing on main thread...");

                _config = new PluginConfig(PluginPaths.ConfigFile);
                var toggleKey = _config.GetKeyCode("ToggleHotkey", KeyCode.Home);
                _config.Save();

                _overlayManager = new OverlayManager();
                bool managerOk = _overlayManager.Initialize(PluginPaths.PluginRoot);
                if (!managerOk)
                    Log.Warning("OverlayManager initialize partial; degraded features ahead.");

                _hotkeySystem = new HotkeySystem(toggleKey);
                _hotkeySystem.Initialize();
                _overlayManager.SetHotkeySystem(_hotkeySystem);

                // Cheat 主控：装配共享段 / 反射核心 / IPC / ConfigStore。
                // 失败时降级为"无 Cheat 功能"，不阻断 Overlay 渲染（R1.9 异常隔离）。
                try
                {
                    _cheatManager = new JinguCheat.Overlay.Cheat.CheatManager();
                    bool cheatOk = _cheatManager.Initialize(PluginPaths.PluginRoot);
                    if (!cheatOk)
                    {
                        Log.Warning("CheatManager initialize failed; cheat features will be unavailable.");
                    }
                    else
                    {
                        // 注册业务模块。每个 try/catch 独立，单模块装配失败不影响其他模块。
                        // 任务 9.1：save-manager。后续任务 9.2~12.1 在此清单尾部追加新模块。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.SaveManagerWrapperModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule save-manager threw", regEx);
                        }
                        // 任务 9.2：config（配置存储模块）。
                        // 注入 ModulesProvider 让 ProfileManager 能读到当前注册的全部模块清单——
                        // 用 Func 而非快照，确保后续 9.x ~ 12.x 任务追加的模块也会被
                        // Snapshot/Restore 串联进 profile 切换流程。
                        try
                        {
                            var configModule = new JinguCheat.Overlay.Cheat.Modules.ConfigStoreModule
                            {
                                ModulesProvider = () => _cheatManager.Modules,
                            };
                            _cheatManager.RegisterModule(configModule);
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule config threw", regEx);
                        }
                        // 任务 9.3：gm-console（GM 控制台模块）。
                        // 仅暴露 open-gm-window 一个 op，调 UIManager.OpenUI(WindowType.GmWindow)。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.GmConsoleModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule gm-console threw", regEx);
                        }
                        // 任务 9.4：reflection-console（反射控制台模块）。
                        // 7 个 op + LiveWatch tick(200ms)。所有依赖通过 CheatContext 注入,无需额外参数。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.ReflectionConsoleModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule reflection-console threw", regEx);
                        }
                        // 任务 10.1：player（玩家本体模块）。
                        // 10 个 op + LockHp/Mp/JingLi 200ms tick + LockTiLi 1Hz 内层节流。
                        // AvailableIn = Field ∪ Combat ∪ Minigame,ReadOnlyIn = Combat。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.PlayerModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule player threw", regEx);
                        }
                        // 任务 10.2:team(队友养成模块)。
                        // 7 个 op + LockAllHp 1Hz tick。AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.TeamModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule team threw", regEx);
                        }
                        // 任务 10.3:inventory(物品 / 背包模块)。
                        // 8 个 op + InfiniteUse 200ms tick(字典 diff 回填)。
                        // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.InventoryModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule inventory threw", regEx);
                        }
                        // 任务 10.4 第 1 段:equipment(装备模块骨架 + 4 个基础 op)。
                        // op 清单:list / equip / unload / refresh-effect。
                        // wear-best / unlock-all / set-effect-mul / give-all-equips 由后续段次实现。
                        // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.EquipmentModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule equipment threw", regEx);
                        }
                        // 任务 10.5:wuxue(武学模块)。
                        // 9 个 op:list / unlock-all / set-exp / max-learned / unlock-actives /
                        //          unlock-passives / equip-active / equip-passive / read-all-secrets。
                        // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.WuXueModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule wuxue threw", regEx);
                        }
                        // 任务 10.6:recipe(食谱 / 丹方 / 锻造 / 感悟模块)。
                        // 7 个 op:unlock-danfang / unlock-dazao / unlock-recipe / active-ganwu /
                        //         read-all-books / test-synth / stats。
                        // AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.RecipeModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule recipe threw", regEx);
                        }
                        // 任务 10.7:hunting(钓鱼 / 打猎 / 驯兽模块)。
                        // 8 个 op:unlock-fish / unlock-hunt / fish-must-catch-toggle /
                        //         hunt-must-hit-toggle / max-animal-exp / feed-animal /
                        //         set-fish-rod / set-hunt-bow。
                        // FishMustCatch / HuntMustHit 启用时驱动 100ms tick;字段定位失败按 R18.8
                        // 自动禁用开关。AvailableIn = Field ∪ Minigame, ReadOnlyIn = Combat。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.HuntingModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule hunting threw", regEx);
                        }
                        // 任务 10.8:npc(NPC 模块)。
                        // 8 个 op:list / set-favo-one / set-favo-all / revive / set-money /
                        //         robe / set-camp / show-all-hidden。set-favo-all 与
                        // show-all-hidden 走 BatchOperation 分帧推进。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.NpcModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule npc threw", regEx);
                        }
                        // 任务 10.9:faction(阵营 / 门派模块)。
                        // 5 个 op:list / join-one / leave-one / join-all / change-group-favo。
                        // join-all 走 BatchOperation 单帧推进;leave-one 要求 confirm=true 并 toast
                        // 警告剧情可能卡死。AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.FactionModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule faction threw", regEx);
                        }
                        // 任务 10.10:task(任务模块)。
                        // 8 个 op:list / receive / complete / fail / complete-main(Batch) /
                        //         complete-side(Batch) / clear-failed / unlock-all-dialogs。
                        // OnRegisterCore 时按 DBLoad.Task.m_branch 分组,计数较少的一组视为主线;
                        // 用户可通过 args.branchOverride 在 UI 切换映射方向(swap / persist-swap)。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.TaskModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule task threw", regEx);
                        }
                        // 任务 10.11:shop(商店模块)。
                        // 3 个 op:refresh-all / refresh-one / infinite-stock-toggle。
                        // InfiniteShopStock 启用时驱动 1Hz tick,每帧分批 20 个 NPC 把
                        // m_shopItemDic 中 < 99 的库存补到 99;字段定位失败按 R18.8 自动关开关。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 1000。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.ShopModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule shop threw", regEx);
                        }
                        // 任务 10.12:economy(经济模块)。
                        // 3 个 op:set-currency / add-npc-money / claim-all-post。
                        // set-currency 校验 currencyItemId 必须在当前 profile CurrencyIds 白名单(最多 5);
                        // add-npc-money 给所有 NPC 加钱并钳到 [0, 9999999];
                        // claim-all-post 把 m_postBoxList / m_mailList 中每封邮件 m_received 置 true。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.EconomyModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule economy threw", regEx);
                        }
                        // 任务 10.13:time(时间 / 体力模块)。
                        // 9 个 op:freeze-toggle / add-hour / add-day / add-minute / set-turn /
                        //         infinite-tili-toggle / clear-delay-events / skip-behavior-cost-toggle /
                        //         subscribe-time-tick。
                        // FreezeTime 启用时 OnEnter 拍 m_gameTime / m_realTime / m_turn 快照,
                        // OnTick 1Hz 把三字段写回快照值;InfiniteTiLi / SkipBehaviorCost 启用时
                        // OnTick 写 m_tiLi=999 与 BehaviorCost 候选字段=0;subscribe-time-tick
                        // 启用时 OnTick 通过 CheatEventStream.Push 推 1Hz time-tick 事件。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 1000。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.TimeModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule time threw", regEx);
                        }
                        // 任务 10.14:map(地图模块)。
                        // 9 个 op:list-scenes / teleport / show-all-res / show-all-monsters /
                        //         open-all-treasures(Batch) / unlock-all-scenes /
                        //         bookmark-add / bookmark-remove / bookmark-list。
                        // teleport 调 SceneMgr.LoadScene(sceneEnum, callback, false),回调中写
                        // SaveData.m_pos = (x, y);战斗中 ReadOnlyIn=Combat 由 IPC 层兜底。
                        // bookmark-* 把 MapBookmark 持久化到 ConfigStore.Current.Profiles[active]
                        // .MapBookmarks(上限 20,超限拒绝)。
                        // AvailableIn = Field, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.MapModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule map threw", regEx);
                        }
                        // 任务 11.1 第 1 段:combat(战斗模块骨架 + 9 个基础 op + Fight 反射代理)。
                        // op 清单(本段):heal-all / enemy-one-hp / kill-enemy / move-role /
                        //   instant-win / instant-lose / skip-enemy / restart / cancel。
                        // 开关(PlayerInvincible / EnemyOneShot 等)与 16ms 高频 tick 留给后续段次。
                        // AvailableIn = Combat, ReadOnlyIn = None, TickIntervalMs = 16(本段空 tick)。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.CombatModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule combat threw", regEx);
                        }
                        // 任务 11.4:combat-buff(战斗 Buff / 状态控制模块)。
                        // 8 个 op:list-buffs / add-buff / clear-debuffs / clear-buffs /
                        //   clear-control / add-all-control / add-buffs-batch / toggle-immune-all-debuff。
                        // ImmuneAllDebuff 启用时驱动 16ms tick 扫友方 m_buffs,
                        // 移除 BuffInfo.m_type.ToString().StartsWith("De") 的条目。
                        // AvailableIn = Combat, ReadOnlyIn = None, TickIntervalMs = 16。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.CombatBuffModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule combat-buff threw", regEx);
                        }
                        // 任务 12.1:minigame(养成场景小游戏模块)。
                        // 6 个 toggle op:
                        //   toggle-liandan-best-quality / toggle-dazao-best-quality /
                        //   toggle-eat-no-cost / toggle-xiulian-finish /
                        //   toggle-chess-auto-win / toggle-fish-hunt-max-reward。
                        // 每 100ms 扫描 7 个候选小游戏窗口,推送 active-minigame 事件给 UI(本地 200ms 节流);
                        // 各开关启用 + 当前窗口匹配 + 字段未确认缺失时,扫候选字段写入"最高"常量,
                        // 字段定位失败按 R18.8 处理(置回开关 + toast + 缓存 unsupported)。
                        // EatNoCost 走 m_itemDic diff 回填,与 InventoryModule.InfiniteUse 同款套路。
                        // AvailableIn = Minigame, ReadOnlyIn = None, TickIntervalMs = 100。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.MinigameModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule minigame threw", regEx);
                        }
                        // 任务 13.4:hotkey(热键模块)。
                        // 7 个 op:list / start-recording / confirm-rebind / cancel-rebind /
                        //         reset / list-schemes / switch-scheme。
                        // 在 HotkeyProfile 之上提供 IPC 入口,对接 Web_UI 的录制 / 冲突 / 方案
                        // 切换交互(R22.2 / R22.4 / R22.7)。
                        // AvailableIn = All ∪ Menu ∪ Boot, ReadOnlyIn = None, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.HotkeyModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule hotkey threw", regEx);
                        }
                        // 任务 13.4:quickbar(快捷条模块)。
                        // 3 个 op:list / bind / clear。直接读写
                        // ConfigStore.ActiveProfile.Hotkeys.QuickBar 列表,与 QuickBar 运行时实例
                        // 解耦——后者由 task 8.5 InputRouter 串联,本模块只负责 UI 编辑入口。
                        // AvailableIn = Combat, ReadOnlyIn = None, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.QuickBarModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule quickbar threw", regEx);
                        }
                        // 任务 10.15:achievement(成就 / 图鉴模块)。
                        // 9 个 op:unlock-all-achieve(Batch) / collect-items / collect-props /
                        //         collect-mats / collect-fish-hunt / read-all-books / unlock-guides /
                        //         set-point / refresh-steam。
                        // unlock-all-achieve 触发 Steam API 不可撤销,要求 args.confirm=true 二次确认;
                        // 入队前推 toast"该操作不可撤销",每条 step 先 AchieveCompleted(id) 幂等查再
                        // CompleteAchieve(id)。collect-* / read-all-books / unlock-guides 走 SaveData 集合
                        // Add(int) 反射,候选字段名探测命中即填满。set-point / refresh-steam 优先 SaveData
                        // 再 GlobalData 两级兜底。
                        // AvailableIn = Field ∪ Menu, ReadOnlyIn = Combat, TickIntervalMs = 0。
                        try
                        {
                            _cheatManager.RegisterModule(new JinguCheat.Overlay.Cheat.Modules.AchievementModule());
                        }
                        catch (Exception regEx)
                        {
                            Log.Exception("RegisterModule achievement threw", regEx);
                        }
                        Log.Info("CheatManager initialized.");
                    }
                }
                catch (Exception cheatEx)
                {
                    Log.Exception("CheatManager.Initialize threw", cheatEx);
                    _cheatManager = null;
                }

                _initSuccess = true;
                Log.Info(PluginName + " v" + PluginVersion + " initialization complete.");
            }
            catch (Exception ex)
            {
                Log.Exception("Awake failure", ex);
                _initSuccess = false;
            }
        }

        private void Update()
        {
            if (!_initSuccess) return;

            try
            {
                // Unity 帧号驱动 HotkeySystem，让单帧只触发一次
                if (_hotkeySystem != null)
                {
                    _hotkeySystem.AdvanceFrame(Time.frameCount);
                    _hotkeySystem.Poll(); // 拉 InputSystem 通道
                }

                // 兜底排空主线程队列：极少数帧没有 Camera 渲染时仍能 drain
                MainThreadDispatcher.DrainFromMonoBehaviour();

                _overlayManager?.UpdateFrame();

                // Cheat 主控每帧驱动（IPC pump / ConfigStore debounce / SessionDetector / 模块 Tick）。
                // 时间戳来源与 Hotkey/Overlay 一致，使用 Time.realtimeSinceStartup 转毫秒。
                if (_cheatManager != null && _cheatManager.IsInitialized && !_cheatManager.IsDisposed)
                {
                    long nowMs = (long)(Time.realtimeSinceStartup * 1000.0);
                    _cheatManager.Tick(nowMs);
                }

                // Unity 鼠标 polling 兜底：把鼠标位置/按键状态喂给 InputMmf，
                // 解决 LowLevelMouseHook 在 Raw Input / 独占全屏下不工作的问题。
                PollUnityMouse();
            }
            catch (Exception ex)
            {
                Log.Exception("Update threw", ex);
            }
        }

        private bool _keyboardPollingLogged;

        /// <summary>
        /// 把 IMGUI 的键盘事件喂到 KeyboardMmf。复用 GameKeyboardHook 的 MMF 队列，
        /// 让 KeyboardMmfReader 在 WebHost 进程内统一消费。
        /// 仅在 overlay 可见时活动。
        /// </summary>
        private void PollUnityKeyboard(Event ev)
        {
            if (_overlayManager == null || !_overlayManager.IsVisible) return;
            var kbWriter = _overlayManager.GetKeyboardMmfWriter();
            if (kbWriter == null) return;
            if (ev == null) return;

            try
            {
                bool isDown = ev.type == EventType.KeyDown;
                bool isUp   = ev.type == EventType.KeyUp;

                // 1) 文本字符（IMGUI 已经做完 IME / shift 大小写处理，character 直接可用）
                if (isDown && ev.character != '\0' && ev.character != '\n' && ev.character != '\r' && ev.character != '\t')
                {
                    kbWriter.PushChar(ev.character, MapModifiers(ev.modifiers));
                }

                // 2) keyCode 映射到 Windows VK，再喂 PushKey
                if ((isDown || isUp) && ev.keyCode != KeyCode.None)
                {
                    uint vk = MapKeyCodeToVk(ev.keyCode);
                    if (vk != 0)
                    {
                        kbWriter.PushKey(isDown, vk, MapModifiers(ev.modifiers));
                    }
                }

                if (!_keyboardPollingLogged)
                {
                    _keyboardPollingLogged = true;
                    Log.Info("Unity keyboard polling activated (IMGUI fallback ready).");
                }
            }
            catch (Exception ex)
            {
                if (!_keyboardPollingLogged)
                {
                    _keyboardPollingLogged = true;
                    Log.Exception("PollUnityKeyboard first failure", ex);
                }
            }
        }

        /// <summary>
        /// 把 Unity EventModifiers 转成 KeyboardMmf 协议里的 bit mask
        /// （bit0=Shift, bit1=Ctrl, bit2=Alt）。
        /// </summary>
        private static uint MapModifiers(EventModifiers mods)
        {
            uint m = 0;
            if ((mods & EventModifiers.Shift)   != 0) m |= 1;
            if ((mods & EventModifiers.Control) != 0) m |= 2;
            if ((mods & EventModifiers.Alt)     != 0) m |= 4;
            return m;
        }

        /// <summary>
        /// Unity KeyCode → Windows VK 映射。覆盖常见键，未覆盖返回 0（调用方跳过）。
        /// </summary>
        private static uint MapKeyCodeToVk(KeyCode kc)
        {
            // 字母 A..Z
            if (kc >= KeyCode.A && kc <= KeyCode.Z) return (uint)('A' + (kc - KeyCode.A));
            // 数字 0..9
            if (kc >= KeyCode.Alpha0 && kc <= KeyCode.Alpha9) return (uint)('0' + (kc - KeyCode.Alpha0));
            // 小键盘 0..9
            if (kc >= KeyCode.Keypad0 && kc <= KeyCode.Keypad9) return (uint)(0x60 + (kc - KeyCode.Keypad0));
            // F1..F12
            if (kc >= KeyCode.F1 && kc <= KeyCode.F12) return (uint)(0x70 + (kc - KeyCode.F1));

            switch (kc)
            {
                case KeyCode.Backspace:    return 0x08;
                case KeyCode.Tab:          return 0x09;
                case KeyCode.Return:       return 0x0D;
                case KeyCode.Escape:       return 0x1B;
                case KeyCode.Space:        return 0x20;
                case KeyCode.PageUp:       return 0x21;
                case KeyCode.PageDown:     return 0x22;
                case KeyCode.End:          return 0x23;
                case KeyCode.Home:         return 0x24;
                case KeyCode.LeftArrow:    return 0x25;
                case KeyCode.UpArrow:      return 0x26;
                case KeyCode.RightArrow:   return 0x27;
                case KeyCode.DownArrow:    return 0x28;
                case KeyCode.Insert:       return 0x2D;
                case KeyCode.Delete:       return 0x2E;
                case KeyCode.LeftShift:    return 0xA0;
                case KeyCode.RightShift:   return 0xA1;
                case KeyCode.LeftControl:  return 0xA2;
                case KeyCode.RightControl: return 0xA3;
                case KeyCode.LeftAlt:      return 0xA4;
                case KeyCode.RightAlt:     return 0xA5;
                case KeyCode.Semicolon:    return 0xBA;
                case KeyCode.Equals:       return 0xBB;
                case KeyCode.Comma:        return 0xBC;
                case KeyCode.Minus:        return 0xBD;
                case KeyCode.Period:       return 0xBE;
                case KeyCode.Slash:        return 0xBF;
                case KeyCode.BackQuote:    return 0xC0;
                case KeyCode.LeftBracket:  return 0xDB;
                case KeyCode.Backslash:    return 0xDC;
                case KeyCode.RightBracket: return 0xDD;
                case KeyCode.Quote:        return 0xDE;
                default: return 0;
            }
        }
        /// 与 GameInputHook（LowLevelMouseHook）共存：两条路径都向同一 MMF 写事件，
        /// MMF reader 是按时序消费的，重复事件不会破坏 CefSharp 的状态机
        /// （MouseMove 是幂等的，MouseDown/Up 在 _lastMouseLeft 边沿检测下不会重复）。
        ///
        /// 仅在 overlay 可见时活动，节省 CPU。
        /// </summary>
        private void PollUnityMouse()
        {
            if (_overlayManager == null || !_overlayManager.IsVisible) return;
            var inputWriter = _overlayManager.GetInputMmfWriter();
            if (inputWriter == null) return;

            try
            {
                if (_mouseProbe == null) _mouseProbe = new InputSystemMouseProbe();

                // 用 InputSystem 反射读鼠标状态;游戏切到 Input System 包后,
                // UnityEngine.Input.mousePosition 直接 throw InvalidOperationException。
                Vector2 pos = _mouseProbe.ReadPosition();
                if (float.IsNaN(pos.x) || float.IsNaN(pos.y))
                {
                    if (!_mousePollingLogged)
                    {
                        _mousePollingLogged = true;
                        Log.Warning("Unity mouse polling unavailable: InputSystem.Mouse 反射失败。");
                    }
                    return;
                }

                int screenW = UnityEngine.Screen.width;
                int screenH = UnityEngine.Screen.height;
                if (screenW <= 0 || screenH <= 0) return;

                // InputSystem.Mouse.position 返回的坐标系:原点在屏幕左下,y 轴向上(与 UnityEngine.Input 一致),
                // 缩放到 1920×1080 web 空间;web 端 y 轴向下,所以 y 翻转。
                int wx = (int)(pos.x * GameInputHook.WebWidth / screenW);
                int wy = (int)((screenH - pos.y) * GameInputHook.WebHeight / screenH);

                if (wx < 0) wx = 0; if (wx >= GameInputHook.WebWidth)  wx = GameInputHook.WebWidth - 1;
                if (wy < 0) wy = 0; if (wy >= GameInputHook.WebHeight) wy = GameInputHook.WebHeight - 1;

                // 1) 鼠标移动:差分检测
                if (float.IsNaN(_lastMouseX) || Mathf.Abs(_lastMouseX - wx) > 0.5f || Mathf.Abs(_lastMouseY - wy) > 0.5f)
                {
                    inputWriter.PushMove(wx, wy);
                    _lastMouseX = wx;
                    _lastMouseY = wy;
                }

                // 2) 三个按键边沿检测
                bool left   = _mouseProbe.IsLeftPressed();
                bool right  = _mouseProbe.IsRightPressed();
                bool middle = _mouseProbe.IsMiddlePressed();

                if (left   != _lastMouseLeft)   { inputWriter.PushButton(wx, wy, 0, left);   _lastMouseLeft = left; }
                if (right  != _lastMouseRight)  { inputWriter.PushButton(wx, wy, 1, right);  _lastMouseRight = right; }
                if (middle != _lastMouseMiddle) { inputWriter.PushButton(wx, wy, 2, middle); _lastMouseMiddle = middle; }

                // 3) 滚轮:InputSystem.Mouse.scroll 是当前累计 delta（每帧返回累计值,我们仅在非零变化时推送）
                float wheel = _mouseProbe.ReadScrollY();
                if (Mathf.Abs(wheel) > 0.01f)
                {
                    int wheelInt = (int)Mathf.Round(wheel);
                    if (wheelInt != 0) inputWriter.PushWheel(wx, wy, wheelInt);
                }

                if (!_mousePollingLogged)
                {
                    _mousePollingLogged = true;
                    Log.Info("Unity mouse polling started via InputSystem (screen=" + screenW + "x" + screenH +
                             " webMouse=" + wx + "," + wy + ").");
                }
            }
            catch (Exception ex)
            {
                if (!_mousePollingLogged)
                {
                    _mousePollingLogged = true;
                    Log.Exception("PollUnityMouse first failure", ex);
                }
            }
        }

        private int _onGuiCallCount;
        private int _keyEventCount;
        private int _lastLoggedFrame;

        // Unity 鼠标 polling 状态：上一帧的位置 + 三个按键状态。
        // 当 LowLevelMouseHook 在某些游戏环境下不工作时（如 Raw Input / 独占全屏），
        // 由 Update() 的 polling 兜底向 InputMmf 注入鼠标事件。
        private float _lastMouseX = float.NaN;
        private float _lastMouseY = float.NaN;
        private bool _lastMouseLeft, _lastMouseRight, _lastMouseMiddle;
        private bool _mousePollingLogged;
        private InputSystemMouseProbe _mouseProbe;

        /// <summary>
        /// IMGUI 回调，每帧可被多次调用（Layout / Repaint / 各种事件）。
        /// 我们只用它接键盘事件。
        /// </summary>
        private void OnGUI()
        {
            if (!_initSuccess) return;
            if (_hotkeySystem == null) return;

            try
            {
                _onGuiCallCount++;
                var ev = Event.current;
                if (ev != null && ev.isKey)
                {
                    _keyEventCount++;
                    // 仅前 20 个键盘事件留诊断日志,之后静默以避免高频输入时刷屏。
                    if (_keyEventCount <= 20)
                    {
                        Log.Info("OnGUI key event: type=" + ev.type + " keyCode=" + ev.keyCode +
                                 " modifiers=" + ev.modifiers);
                    }

                    // 把 IMGUI 键盘事件喂到 KeyboardMmf，让 web 浏览器收到。
                    PollUnityKeyboard(ev);
                }
                else if (ev != null && (ev.type == EventType.KeyDown || ev.type == EventType.KeyUp))
                {
                    PollUnityKeyboard(ev);
                }
                else if (ev != null && ev.type == EventType.MouseDown && _overlayManager != null && _overlayManager.IsVisible)
                {
                    // OnGUI 也能拿到鼠标点击事件（IMGUI），但这条路径只能拿到一次性事件，
                    // 不能拿到位置变化；主要鼠标位置由 Update 的 PollUnityMouse 处理。
                    // 这里专门补一下"点击"以确保点击事件 100% 能被捕获。
                    var inputWriter = _overlayManager.GetInputMmfWriter();
                    if (inputWriter != null)
                    {
                        int screenW = UnityEngine.Screen.width;
                        int screenH = UnityEngine.Screen.height;
                        if (screenW > 0 && screenH > 0)
                        {
                            int wx = (int)(ev.mousePosition.x * GameInputHook.WebWidth / screenW);
                            int wy = (int)(ev.mousePosition.y * GameInputHook.WebHeight / screenH);
                            inputWriter.PushButton(wx, wy, ev.button, true);
                        }
                    }
                }
                else if (ev != null && ev.type == EventType.MouseUp && _overlayManager != null && _overlayManager.IsVisible)
                {
                    var inputWriter = _overlayManager.GetInputMmfWriter();
                    if (inputWriter != null)
                    {
                        int screenW = UnityEngine.Screen.width;
                        int screenH = UnityEngine.Screen.height;
                        if (screenW > 0 && screenH > 0)
                        {
                            int wx = (int)(ev.mousePosition.x * GameInputHook.WebWidth / screenW);
                            int wy = (int)(ev.mousePosition.y * GameInputHook.WebHeight / screenH);
                            inputWriter.PushButton(wx, wy, ev.button, false);
                        }
                    }
                }

                _hotkeySystem.FeedEvent(ev);

                // 每 5 秒报告一次 OnGUI 心跳，证明 IMGUI 通道还活着
                int now = Time.frameCount;
                if (now - _lastLoggedFrame > 300) // ~5s @60fps
                {
                    _lastLoggedFrame = now;
                    Log.Info("OnGUI heartbeat: calls=" + _onGuiCallCount +
                             " keyEvents=" + _keyEventCount +
                             " currentVisible=" + (_overlayManager != null && _overlayManager.IsVisible));
                }
            }
            catch (Exception ex)
            {
                Log.Exception("OnGUI threw", ex);
            }
        }

        private void OnDestroy()
        {
            // 1) 先释放 Cheat 主控：R1.8 要求 3 秒内对所有启用模块调 Revert，
            //    必须早于 OverlayManager.Dispose，否则模块 Revert 可能触达已被释放的渲染资源。
            try
            {
                if (_cheatManager != null)
                {
                    Log.Info("Cleaning up cheat features...");
                    bool cheatDone = ExecuteWithTimeout(() => _cheatManager.Dispose(), TimeSpan.FromSeconds(3));
                    if (!cheatDone)
                        Log.Warning("CheatManager cleanup timed out (>3s); aborting remaining work to allow exit.");
                    _cheatManager = null;
                }
            }
            catch (Exception ex)
            {
                Log.Exception("CheatManager.Dispose threw", ex);
            }

            // 2) 再释放 Overlay
            try
            {
                if (_overlayManager == null) return;

                Log.Info("Cleaning up overlay resources...");
                bool completed = ExecuteWithTimeout(() => _overlayManager.Dispose(), TimeSpan.FromSeconds(10));
                if (!completed)
                    Log.Warning("Overlay cleanup timed out (>10s); aborting remaining work to allow exit.");

                _overlayManager = null;
            }
            catch (Exception ex)
            {
                Log.Exception("OnDestroy threw", ex);
            }
        }

        private static bool ExecuteWithTimeout(Action action, TimeSpan timeout)
        {
            // task.Wait(TimeSpan) 重载在 Unity China 精简 mscorlib 中被 strip，
            // 改用 Wait(int milliseconds)。
            var task = Task.Run(action);
            long ms = (long)timeout.TotalMilliseconds;
            if (ms <= 0) ms = 0;
            else if (ms > int.MaxValue) ms = int.MaxValue;
            return task.Wait((int)ms);
        }
    }
}
