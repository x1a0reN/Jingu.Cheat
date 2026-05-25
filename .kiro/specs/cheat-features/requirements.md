# Requirements Document

## Introduction

本文档描述"今古群侠传"修改器（基于 Unity Mono Engine、Assembly-CSharp.dll）的**业务功能层**需求。

本 Spec 与已实现的 [`jingu-cheat-overlay`](../jingu-cheat-overlay/requirements.md) Spec **互补**：后者已交付从 winhttp 注入、Mono Embedding、CefSharp Web UI 离屏渲染、DX11 Hook、鼠标/键盘 IPC 到 TRICKER 风格浮窗、主题/背景/动效在内的完整 UI 渲染管线（M1–M7）。本 Spec 不再重复 UI 管线相关需求，而是定义"运行在那套 UI 之上的、真正与游戏内存交互的修改器功能矩阵"——即用户面板每个开关、滑条、按钮按下去之后到底发生什么。

修改器与游戏的全部交互均通过反射封装层（Game_Bridge）调用游戏内已存在的 `MonoSingleton<T>.Instance` 单例与 `DBLoad.*` 静态数据表，不修改 `Assembly-CSharp.dll`、不替换游戏 DLL、不依赖 Harmony，所有写操作通过 `MainThreadDispatcher` 调度回 Unity 主线程执行。

**本 Spec 覆盖的功能领域**：会话生命周期、玩家属性、队友养成、武学、物品、装备、丹方/锻造/食谱、钓鱼/打猎/驯兽、NPC 与好感度、任务、商店与经济、时间与行动力、地图与传送、战斗内修改、战斗 Buff/状态控制、养成场景小游戏、成就与图鉴、GM/反射控制台、存档管理、热键与快捷方案、配置持久化、安全与稳定性。

## Glossary

### 修改器内部模块

- **Cheat_Manager（修改器主控）**：本 Spec 定义的功能层根服务，负责会话状态机、模块装配、面板可用性裁剪与崩溃恢复
- **Cheat_Module（修改器模块）**：单一业务域的功能容器，每个 Requirement 至少对应一个 Cheat_Module
- **Game_Bridge（游戏反射桥）**：对游戏单例与字段进行反射封装的访问层，所有读写均通过此层；对调用方暴露强类型 API
- **DBLoad_Catalog（数据表镜像）**：在插件侧缓存 `DBLoad.Item.Dic` / `DBLoad.WuXue.Dic` 等 50+ 张静态数据表的只读快照，供 UI 检索与下拉枚举
- **Save_Manager_Wrapper（存档管理代理）**：对 `SaveManager.Instance` 的 `m_saveData` / `m_globalData` 字段读写、`Save/Load/Del/QuickSave` 调用的封装
- **Player_Module（玩家属性模块）**：管理 `SaveData.m_hp` / `m_mp` / `m_jingLi` / `m_tiLi` 及战斗外玩家数值
- **Team_Module（队友养成模块）**：管理 `SaveData.m_characterDic` 中所有队友 `CharacterInfo` 的资源与状态
- **Inventory_Module（背包模块）**：管理 `SaveData.m_itemDic` 与 `m_treasureDic`
- **Equipment_Module（装备模块）**：管理 `SaveData.m_equips` 与 `GlobalData.m_equipHash`
- **WuXue_Module（武学模块）**：管理 `m_wuXueExpDic`、各兵器主动/被动数组、`GlobalData.m_wuXueHash`
- **Recipe_Module（配方解锁模块）**：管理丹方、锻造、食谱、感悟（`m_danFangHash`/`m_daZaoHash`/`m_ganWuHash`）
- **Hunting_Module（钓猎驯兽模块）**：管理钓鱼、打猎、动物经验（`m_fishGotHash`/`GlobalData.m_huntHash`/`m_animalExpDic`）
- **NPC_Module（NPC 模块）**：管理 `SaveData.m_npcDic` 中 `NpcInfo` 的复活、好感度、钱袋、物品字典、阵营与隐藏状态
- **Faction_Module（阵营模块）**：管理 `SaveData.m_campHash`
- **Task_Module（任务模块）**：管理 `m_receiveHash` / `m_completeHash` / `m_failHash` / `m_dialogHash` / `m_wanderHash` / `m_weiTuoDic`
- **Shop_Module（商店模块）**：管理 `SaveData.m_storeDic` 商店刷新 CD
- **Economy_Module（经济模块）**：管理货币物品 ID 配置与 `NpcInfo.m_money`
- **Time_Module（时间模块）**：管理 `SaveData.m_gameTime` / `m_realTime` / `m_turn` / `m_tiLi`
- **Map_Module（地图模块）**：管理 `SaveData.m_scene` / `m_pos` / `m_resDic` / `m_monsterDic` / `m_treasureHash`
- **Combat_Module（战斗修改模块）**：管理战斗内 `Fight.GamePlay.Instance` 状态、`Role` 字段
- **Combat_Buff_Module（战斗 Buff 控制模块）**：通过 `Role.AddBuff/RemoveBuff` 与 `BuffManager` 操作战场 Buff
- **Minigame_Module（养成场景模块）**：管理炼丹、锻造、食谱、修炼、棋盘、赌博等小游戏窗口（`LianDanWindow` / `DaZaoWindow` / `EatWindow` / `XiuLianWindow` / `ChessWindow` / `FishWindow` / `HuntWindow`）
- **Achievement_Module（成就图鉴模块）**：管理 `GlobalData.m_achieveHash` / `m_propHash` / `m_matHash` / `m_guideHash` 与 `SaveData.m_favoBookHash`
- **GM_Console（GM 控制台）**：通过 `UIManager.Instance.OpenUI(WindowType.GmWindow)` 打开游戏自带 GM 窗口
- **Reflection_Console（反射控制台）**：以 `命名空间.类型.字段路径` 作为输入读写任意游戏内对象
- **Hotkey_Profile（热键方案）**：一组功能 ID → 按键的映射，可命名保存与切换
- **Config_Store（配置仓库）**：本 Spec 所有开关、数值、热键的持久化存储，独立于游戏 `SaveData` 与现有 `PluginConfig`

### 游戏内对象（直接引用游戏既有类型，不重新命名）

- **`SaveManager`**：`MonoSingleton<SaveManager>`，持有当前 `SaveData` 与跨档 `GlobalData`
- **`SaveData`**：当前存档全部业务字段所在的 `System.Object` 子类，所有字段在游戏中已 `public`
- **`GlobalData`**：跨档持久数据（图鉴、成就、点数）
- **`Fight.GamePlay`**：`MonoSingleton<Fight.GamePlay>`，战斗状态机
- **`Fight.ViewManager`**：战斗视图管理器
- **`UIManager`**：UI 窗口管理器，方法 `OpenUI(WindowType, params object[])`
- **`InputManager`**：游戏自带 InputAction 集合
- **`SceneMgr`**：场景切换器
- **`EventManager`**：游戏事件总线，方法 `Send(EventEnum, params object[])`
- **`BuffManager` / `DamageManager`**：战斗特效与伤害数字
- **`Role`**：战斗中的角色实体（敌我皆然），战斗资源、属性、状态字段全部 `public`
- **`NpcInfo` / `MonsterInfo` / `ResInfo` / `CharacterInfo`**：存档内的 NPC / 怪物 / 资源点 / 队友数据结构
- **`DBLoad.*`**：50+ 张静态数据表，每张表通过 `Dic` 暴露 `Dictionary<int, *Data>`
- **`MainThreadDispatcher`**：现有的主线程调度器，方法 `Schedule(Action)`

### 状态术语

- **会话状态**：`Boot`（游戏未到主菜单）/ `Menu`（主菜单）/ `Field`（地图/养成场景）/ `Combat`（战斗中）/ `Minigame`（小游戏）五种之一
- **可用上下文**：每个 Cheat_Module 声明自己需要的会话状态集合，不在集合内时该模块的 UI 控件 SHALL 为禁用态
- **回滚（Revert）**：将某项修改恢复到首次启用前由 Cheat_Module 自行快照保存的原值


## Requirements

### Requirement 1: 修改器主控与会话生命周期

**User Story:** 作为修改器用户，我希望修改器在游戏不同场景（主菜单 / 地图 / 战斗 / 养成）下自动启用对应的功能模块，避免在错误的场景里点出空指针，以便我安心使用。

#### Acceptance Criteria

1. WHEN 游戏进程进入主菜单（`SceneMgr.Instance.m_curScene == SceneEnum.Login` 或 `UIManager.Instance.Opened(WindowType.LoginWindow)` 为 true）, THE Cheat_Manager SHALL 将会话状态设置为 `Menu`，并在 100ms 内通过 IPC 通知 Web_UI 仅启用 Save_Manager_Wrapper / Config_Store / Reflection_Console / GM_Console 四个模块的 UI 控件，其余模块的 UI 控件 SHALL 渲染为禁用态。
2. WHEN `SaveManager.Instance.m_saveData` 由 `null` 变为非 `null`（玩家完成读档或新建存档）, THE Cheat_Manager SHALL 将会话状态切换为 `Field`，并在 100ms 内启用 Player_Module / Team_Module / Inventory_Module / Equipment_Module / WuXue_Module / Recipe_Module / Hunting_Module / NPC_Module / Faction_Module / Task_Module / Shop_Module / Economy_Module / Time_Module / Map_Module / Achievement_Module 的 UI 控件。
3. WHEN `Fight.GamePlay.Instance` 不为 `null` 且其字段 `m_actionRole` 不为 `null`, THE Cheat_Manager SHALL 将会话状态切换为 `Combat`，并在 100ms 内启用 Combat_Module / Combat_Buff_Module 的 UI 控件，且保留 Field 类模块为只读态。
4. WHEN 任意 `LianDanWindow` / `DaZaoWindow` / `EatWindow` / `XiuLianWindow` / `ChessWindow` / `FishWindow` / `HuntWindow` 通过 `UIManager.Instance.Opened(...)` 检测为打开状态, THE Cheat_Manager SHALL 将会话状态切换为 `Minigame` 并启用 Minigame_Module 的 UI 控件。
5. WHILE 会话状态为 `Boot`（游戏尚未完成 `Awake`，所有单例 `Instance` 均为 `null`）, THE Cheat_Manager SHALL 不向任何 Cheat_Module 派发任何写操作，所有 UI 控件 SHALL 渲染为禁用态并在悬浮提示中显示"请等待游戏加载完成"。
6. WHEN 用户在 `Menu` 状态下读档完成, THE Cheat_Manager SHALL 在切换到 `Field` 之前自动调用 Save_Manager_Wrapper 将当前存档备份到 `<游戏目录>/JinguCheat/SaveBackup/<存档名>_<时间戳>.bak`，备份失败 SHALL 不阻塞读档流程但 SHALL 在日志中记录原因。
7. IF 任意 Cheat_Module 在执行写操作时抛出异常, THEN THE Cheat_Manager SHALL 捕获异常、调用该模块的 Revert 接口将其修改回滚至首次启用前的快照、记录异常类型与堆栈到日志，并通过 IPC 在 Web_UI 顶部弹出 toast 提示用户该模块已被禁用。
8. WHEN 游戏进程退出（监听 `Application.quitting` 事件）, THE Cheat_Manager SHALL 在 3 秒内对所有处于启用状态的 Cheat_Module 调用 Revert 接口，确保游戏退出前 `SaveData` 字段被恢复到修改器加载前的原值，避免污染存档自动保存。
9. THE Cheat_Manager SHALL 通过共享配置文件 `<插件目录>/JinguCheat.Cheats.json` 持久化所有模块的开关与数值，文件格式为 UTF-8 JSON 且不含 BOM；启动时若文件不存在或解析失败 SHALL 使用内置默认值并不阻塞启动流程。

### Requirement 2: 玩家属性面板（玩家本体）

**User Story:** 作为修改器用户，我希望玩家在地图与战斗中的血、蓝、精力、体力等基础数值能够实时锁定或任意修改，以便快速通关或调试剧情。

#### Acceptance Criteria

1. WHILE Player_Module 的 LockHp 开关为开启状态, THE Player_Module SHALL 每 200ms 通过 Game_Bridge 检查 `SaveManager.Instance.SaveData.m_hp`，若其值小于 1.0f 或不等于用户配置的目标百分比（默认 1.0 = 满血），SHALL 将其重置回目标值。
2. WHILE Player_Module 的 LockMp 开关为开启状态, THE Player_Module SHALL 每 200ms 检查 `SaveData.m_mp`，规则与 LockHp 一致，目标百分比独立配置。
3. WHILE Player_Module 的 LockJingLi 开关为开启状态, THE Player_Module SHALL 每 200ms 检查 `SaveData.m_jingLi`，规则与 LockHp 一致。
4. WHILE Player_Module 的 LockTiLi 开关为开启状态, THE Player_Module SHALL 每秒检查 `SaveData.m_tiLi`，若其值小于用户配置的目标值（默认 999），SHALL 将其重置回目标值。
5. WHEN 用户在玩家面板中点击"一键满血满蓝"按钮, THE Player_Module SHALL 调用 `SaveData.RecoverPercent(RecoverType.Hp, 100)` 与 `RecoverPercent(RecoverType.Mp, 100)` 与 `RecoverPercent(RecoverType.JingLi, 100)`，并在 50ms 内通过 IPC 将结果反馈给 Web_UI。
6. WHEN 用户输入血量数值并点击"应用"按钮, THE Player_Module SHALL 将输入值钳制到 [0, 999999] 区间后写入 `SaveData.m_hp`；IF 用户在 UI 中开启了"解除上限"开关，THEN THE Player_Module SHALL 将钳制范围放宽为 [0, Int32.MaxValue]。
7. WHEN 用户切换"暴击率覆盖"开关并设定值, THE Player_Module SHALL 通过 `SaveData.AddEffectValue(EffectId.Crt, 目标值, true)` 将玩家暴击率设置到目标值，关闭开关 SHALL 还原修改器加载时记录的原始 `m_effectDic[EffectId.Crt]` 值。
8. THE Player_Module SHALL 在 UI 中提供以下数值的覆盖开关与编辑框：攻击力（EffectId.Atk）、防御力（EffectId.Def）、暴击率（EffectId.Crt）、闪避率（EffectId.Eva）、移动距离（EffectId.Move）、行动速度（EffectId.Speed）、命中加成（EffectId.HitRate）、伤害倍率（EffectId.Damage）、治疗倍率（EffectId.HealPer）共 9 项。
9. IF Player_Module 的任意数值锁定 tick 中检测到 `SaveData == null`, THEN THE Player_Module SHALL 跳过本次 tick、不抛异常、不写日志，直到 SaveData 重新可用。

### Requirement 3: 队友与全角色养成

**User Story:** 作为修改器用户，我希望能列出当前所有队友与可招募角色，单独或批量调整他们的资源与状态，以便组建任意队伍。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Team_Module 面板, THE Team_Module SHALL 通过 IPC 返回 `SaveManager.Instance.SaveData.m_characterDic` 的全部条目（key 为 CharacterId，value 含 `m_hp` / `m_mp` 与从 `DBLoad.Character.Get(id)` 解析出的角色名、品质），列表按 CharacterId 升序排列。
2. WHEN 用户在 Team_Module 面板中点击单个角色的"满血满蓝"按钮, THE Team_Module SHALL 调用 `SaveData.SetCharacterInfo(角色ID, 1.0f, 1.0f)` 并刷新该行 UI。
3. WHEN 用户点击"批量满血满蓝"按钮, THE Team_Module SHALL 遍历 `m_characterDic` 全部 key、对每个 key 调用 `SetCharacterInfo(key, 1.0f, 1.0f)`，遍历期间任意单个失败 SHALL 不中止后续条目的处理，全部完成后 SHALL 在日志中记录成功/失败计数。
4. WHILE Team_Module 的 LockAllHp 开关为开启状态, THE Team_Module SHALL 每秒遍历 `m_characterDic` 并将所有 `CharacterInfo.m_hp` 重置为 1.0f。
5. WHEN 用户点击"招募指定角色"按钮并输入角色 ID, THE Team_Module SHALL 通过 `SaveData.SetCharacterInfo(角色ID, 1.0f, 1.0f)` 将该角色加入字典；IF 该 ID 在 `DBLoad.Character.Dic` 中不存在，THEN THE Team_Module SHALL 拒绝写入并在 UI 中弹出"角色 ID 不存在"提示。
6. WHEN 用户点击"招募全部可招募角色"按钮, THE Team_Module SHALL 遍历 `DBLoad.Character.Dic` 全部 key 并对每个 key 调用 `SetCharacterInfo`，对已存在的条目 SHALL 跳过（不覆盖现有 hp/mp 值）。
7. THE Team_Module SHALL 提供"重置队友列表"按钮，点击后 SHALL 弹出二次确认对话框；确认后 SHALL 仅保留 LeaderId 对应的条目，删除其余条目，操作 SHALL 自动备份当前存档到 SaveBackup 目录。
8. WHILE 会话状态为 `Combat`, THE Team_Module SHALL 在 UI 中以只读态显示队友列表，禁用所有写操作按钮（避免战斗中改 SaveData 引起协程异常）。

### Requirement 4: 武学系统（武功 / 主动 / 被动 / 心法）

**User Story:** 作为修改器用户，我希望一键解锁全部武学、修改任意武学等级、自由装配主动被动，以便体验各种流派搭配。

#### Acceptance Criteria

1. WHEN Web_UI 打开 WuXue_Module 面板, THE WuXue_Module SHALL 通过 IPC 返回三类数据：所有 `DBLoad.WuXue.Dic` 条目（id / 名称 / 类型 / 品质）、`SaveData.m_wuXueExpDic` 当前经验、以及当前已装备的主动数组（`m_quanActives` / `m_daoActives` / `m_jianActives` / `m_qiangActives` / `m_anqiActives` / `m_qinActives`）和被动数组（`m_passives`）。
2. WHEN 用户点击"解锁全部武学"按钮, THE WuXue_Module SHALL 遍历 `DBLoad.WuXue.Dic` 全部 key，对每个 key 调用 `SaveData.AddWuXueExp(id, 999999, false)` 与 `GlobalData.AddWuXueHash(id)`，遍历完成后 SHALL 触发一次 `EventManager.Instance.Send(EventEnum.WuXueChange)`（若枚举存在）以刷新游戏内 UI。
3. WHEN 用户为指定武学输入目标经验值并点击"应用", THE WuXue_Module SHALL 将 `m_wuXueExpDic[id]` 直接覆盖为输入值，输入值 SHALL 钳制到 [0, 999999] 区间。
4. WHEN 用户点击"满级所有已学武学", THE WuXue_Module SHALL 遍历 `m_wuXueExpDic` 现有 key，将每个 value 设置为该武学的满级经验阈值（从 `DBLoad.PointLv` 或 `DBLoad.WuXueData` 推算，若无法推算则使用兜底值 999999）。
5. WHEN 用户点击"解锁全部主动技能"按钮, THE WuXue_Module SHALL 遍历 `DBLoad.Skill.Dic` 全部 key 并对每个 key 调用 `SaveData.UnlockActive(id)`。
6. WHEN 用户点击"解锁全部被动技能"按钮, THE WuXue_Module SHALL 遍历 `DBLoad.Passive.Dic` 全部 key 并对每个 key 调用 `SaveData.UnlockPassive(id)`。
7. WHEN 用户在 UI 中选中一项武学并点击"装备主动"按钮, THE WuXue_Module SHALL 根据 `DBLoad.WuXue.Get(id).m_type`（拳/刀/剑/枪/暗器/琴）调用 `SaveData.EquipActive(id)`，若该武学的对应主动数组已满 SHALL 提示"主动栏已满，请先卸下"。
8. WHEN 用户在 UI 中选中一项被动并指定 WuXueType 后点击"装备被动", THE WuXue_Module SHALL 调用 `SaveData.EquipPassive(被动id, 选定WuXueType)`。
9. WHEN 用户点击"已读全部秘籍", THE WuXue_Module SHALL 遍历 `DBLoad.WuXue.Dic` 全部 key 调用 `SaveData.ReadWuXue(id)`，遍历 `DBLoad.DanFang.Dic` / `DBLoad.DaZao.Dic` 同理。

### Requirement 5: 物品 / 背包

**User Story:** 作为修改器用户，我希望能搜索全游戏所有物品、任意发放数量、批量满，以便不再为材料、丹药、礼物之类的资源发愁。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Inventory_Module 面板并发起"搜索物品"请求（含可选筛选参数：名称关键字 / 品质区间 / 类型 / 类型 2）, THE Inventory_Module SHALL 在 200ms 内返回 `DBLoad.Item.Dic` 中匹配的条目（id / 名称 / 品质 / 类型 / 描述 / 当前持有数量），结果数量上限 500 条以避免 IPC 帧过大。
2. WHEN 用户对单个物品输入数量 N 并点击"发放", THE Inventory_Module SHALL 调用 `SaveData.ChangeItem(id, N, true)`；IF N 为负值，THEN THE Inventory_Module SHALL 直接调用 `ChangeItem(id, N, true)` 实现扣除，扣除后数量低于 0 SHALL 由游戏方法自身钳制至 0。
3. WHEN 用户点击"一键满全部物品（自定义上限）"按钮, THE Inventory_Module SHALL 遍历 `DBLoad.Item.Dic` 全部 key，对每个 key 计算 `Δ = 用户配置上限 - SaveData.GetItemNum(key)`，若 Δ > 0 SHALL 调用 `ChangeItem(key, Δ, true)`，遍历应分批执行（每帧 50 个 id）以避免单帧卡顿。
4. WHEN 用户点击"清空背包（保留货币与剧情物品）"按钮, THE Inventory_Module SHALL 弹出二次确认对话框；确认后 SHALL 遍历 `m_itemDic` 现有 key，对每个非货币、非剧情类（依据 ItemData.m_type 与用户配置的白名单）的 id 调用 `ChangeItem(id, -GetItemNum(id), false)`，操作 SHALL 自动备份存档。
5. WHILE Inventory_Module 的 InfiniteUse 开关为开启状态, THE Inventory_Module SHALL 通过订阅 `EventManager.EventEnum.UseItem` 事件（或在每帧检测 `m_itemDic` 与上一帧快照的差值），将本帧由"使用消耗"导致的减量回填到原值，使用次数无限。
6. WHEN 用户点击"已得过全部物品（图鉴）"按钮, THE Inventory_Module SHALL 遍历 `DBLoad.Item.Dic` 全部 key 调用 `GlobalData.GotItem(id)`。
7. THE Inventory_Module SHALL 在 UI 中提供"按品质排序"、"按类型分组"、"仅显示已持有"、"仅显示未持有"四个视图开关，开关组合 SHALL 在 IPC 层完成过滤而非每次重新查询全表。
8. WHEN 用户在搜索结果中右键单击某物品并选择"查看出处", THE Inventory_Module SHALL 在弹出层中显示该物品在 `DBLoad.Reward.Dic` / `DBLoad.Npc.Dic.m_itemId` / `DBLoad.Monster` 等表中的引用列表。

### Requirement 6: 装备

**User Story:** 作为修改器用户，我希望能解锁所有装备图鉴、一键穿戴最高品质装备、提升装备效果倍率，以便快速形成最强配装。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Equipment_Module 面板, THE Equipment_Module SHALL 通过 IPC 返回 `DBLoad.Equip.Dic` 全部条目（合并 `DBLoad.Item.Get(id)` 的名称、品质、类型）以及 `SaveData.m_equips` 当前已穿戴数组与 `GlobalData.m_equipHash` 已解锁集合。
2. WHEN 用户点击"解锁全部装备图鉴", THE Equipment_Module SHALL 遍历 `DBLoad.Equip.Dic` 全部 key 并调用 `GlobalData.AddEquipHash(id)`。
3. WHEN 用户点击"一键穿戴最高品质装备", THE Equipment_Module SHALL 按 EquipType 分组（武器 / 衣服 / 头饰 / 鞋 / 配饰等，依据 `DBLoad.EquipData.m_id` 在 `DBLoad.Item.Get(id).m_type` 中的派生）选出每组品质最高的一件 id，依次调用 `SaveData.Equip(id)`；该过程 SHALL 自动调用 `Unload` 卸下原有装备。
4. WHEN 用户点击单个装备的"穿戴"按钮, THE Equipment_Module SHALL 调用 `SaveData.Equip(id)`；点击"卸下"按钮 SHALL 调用 `SaveData.Unload(id)`。
5. WHEN 用户为某 EffectId 输入全局倍率值（如 EffectId.Atk = 2.0）并点击"应用", THE Equipment_Module SHALL 计算 `Δ = (目标倍率 - 1.0) × 当前 m_effectDic[EffectId]` 并调用 `SaveData.AddEffectValue(EffectId, Δ, true)`；关闭功能 SHALL 反向调用以撤销。
6. THE Equipment_Module SHALL 提供"刷新装备效果"按钮，点击后通过 `EventManager.Instance.Send(EventEnum.EquipChange)` 强制游戏重算属性。
7. WHEN 用户点击"将所有装备物品发放到背包", THE Equipment_Module SHALL 遍历 `DBLoad.Equip.Dic` 全部 key 调用 `SaveData.ChangeItem(id, 1, true)`，已持有装备 SHALL 跳过。

### Requirement 7: 丹方 / 锻造 / 食谱 / 感悟

**User Story:** 作为修改器用户，我希望一键解锁全游戏丹方、锻造图、食谱、感悟，以便不必费力寻找配方书。

#### Acceptance Criteria

1. WHEN 用户点击"解锁全部丹方", THE Recipe_Module SHALL 遍历 `DBLoad.DanFang.Dic` 全部 key，对每个 key 同时调用 `SaveData.ReadDanFang(id)` 与 `GlobalData.AddDanFangHash(id)`。
2. WHEN 用户点击"解锁全部锻造图", THE Recipe_Module SHALL 遍历 `DBLoad.DaZao.Dic` 全部 key，对每个 key 同时调用 `SaveData.ReadDaZao(id)` 与 `GlobalData.AddDaZaoHash(id)`。
3. WHEN 用户点击"解锁全部食谱", THE Recipe_Module SHALL 遍历游戏内食谱所属表（依据 `DBLoad.Item.Dic` 中 `m_type` 为食谱类的条目集合）并调用 `SaveData.GotItem` 与 `GlobalData.GotItem`。
4. WHEN 用户点击"激活全部感悟", THE Recipe_Module SHALL 遍历 `DBLoad.GanWu` 表（若不存在则遍历用户预置 ID 列表）并调用 `SaveData.ActiveGanWu(id)`。
5. THE Recipe_Module SHALL 在 UI 中以四个分组（丹方 / 锻造 / 食谱 / 感悟）展示总数与已解锁数；当某个分组已 100% 解锁 SHALL 在该分组标题处显示"已全部解锁"角标。
6. WHEN 用户对单个丹方点击"测试合成"按钮, THE Recipe_Module SHALL 通过 `UIManager.Instance.OpenUI(WindowType.LianDanWindow, 该丹方ID)` 直接打开炼丹界面（绕过寻找 NPC 流程）。
7. THE Recipe_Module SHALL 提供"已读全部秘籍/书"按钮，点击后遍历 `DBLoad.Book.Dic` 调用 `SaveData.AddFavoBook(id)` 并对应将 `SaveData.m_readedHash` 全集化。

### Requirement 8: 钓鱼 / 打猎 / 驯兽

**User Story:** 作为修改器用户，我希望钓猎过程必中、所有动物等级满、驯化全部动物，以便跳过繁琐的小游戏。

#### Acceptance Criteria

1. WHEN 用户点击"解锁全部钓获", THE Hunting_Module SHALL 遍历 `DBLoad.Fish.Dic` 全部 key 调用 `SaveData.m_fishGotHash.Add(id)` 并通过 `GlobalData.AddFishHash(id)` 记录跨档。
2. WHEN 用户点击"解锁全部猎物", THE Hunting_Module SHALL 遍历 `DBLoad.Hunt.Dic` 全部 key 调用 `GlobalData.AddHuntHash(id)` 并将其加入 `SaveData.m_itemGotHash`（如其有对应物品掉落）。
3. WHILE Hunting_Module 的 FishMustCatch 开关为开启状态, THE Hunting_Module SHALL 在 `FishWindow` 打开时通过反射定位其内部 `m_fishingState` / `m_progress` 等字段并将其设置为"成功"分支需要的常量值（具体字段名以游戏代码为准）。
4. WHILE Hunting_Module 的 HuntMustHit 开关为开启状态, THE Hunting_Module SHALL 在 `HuntWindow` 打开时通过反射跳过命中判定（直接将 `m_result` 设置为成功）。
5. WHEN 用户点击"动物经验全部满", THE Hunting_Module SHALL 遍历 `DBLoad.Animal.Dic` 全部 key 调用 `SaveData.m_animalExpDic[id] = 99999`。
6. WHEN 用户点击"为指定动物喂食", THE Hunting_Module SHALL 调用 `SaveData.AnimalEat(动物id, 食物id, 数量)`；如食物 id 在 `DBLoad.AnimalFood.Dic` 中不存在 SHALL 拒绝执行。
7. THE Hunting_Module SHALL 在 UI 中显示当前装备的鱼竿（`m_fishRob`）与弓（`m_huntBow`），并允许用户从下拉框选择并写回字段。

### Requirement 9: NPC 与好感度

**User Story:** 作为修改器用户，我希望对所有 NPC 单独/批量调好感度、复活、显示、修改钱袋与背包，以便操控剧情走向。

#### Acceptance Criteria

1. WHEN Web_UI 打开 NPC_Module 面板, THE NPC_Module SHALL 通过 IPC 返回 `SaveData.m_npcDic` 全部条目（id / 角色名（来自 `DBLoad.Character.Get(NpcInfo.CharacterId)`）/ `m_show` / `m_deaded` / `m_favo` / `m_money` / `m_camp` / `m_robed` / 物品字典摘要），并按 m_show 与 m_deaded 状态着色。
2. WHEN 用户对单个 NPC 点击"好感度满"按钮, THE NPC_Module SHALL 调用 `SaveData.SetFriendLv(NpcId, 999)` 并将 `NpcInfo.m_favo` 设置为该 NPC 的 `DBLoad.NpcData.m_favor` 字段中的最高阈值。
3. WHEN 用户点击"全部 NPC 好感度满"按钮, THE NPC_Module SHALL 遍历 `m_npcDic` 全部 key 执行同等操作，每帧处理 ≤ 20 个 NPC 以避免卡顿。
4. WHEN 用户对单个 NPC 点击"复活"按钮, THE NPC_Module SHALL 将该 NpcInfo 的 `m_deaded` 设为 false、`m_show` 设为 true，并调用 `EventManager.Instance.Send(EventEnum.NpcChange, NpcId)`（事件名以实际枚举为准）。
5. WHEN 用户对单个 NPC 输入金钱数额并点击"应用", THE NPC_Module SHALL 将 `NpcInfo.m_money` 设置为输入值，钳制到 [0, 9999999]。
6. WHEN 用户对单个 NPC 点击"洗劫", THE NPC_Module SHALL 调用 `NpcInfo.Robe()` 与 `NpcInfo.Robed()` 完成"已被洗劫"标记并把其 ItemDic 中所有物品同步到玩家背包。
7. WHEN 用户对单个 NPC 选择阵营并点击"应用阵营", THE NPC_Module SHALL 将 `NpcInfo.m_camp` 设置为选定 NpcCamp 枚举。
8. WHEN 用户点击"显示全部隐藏 NPC", THE NPC_Module SHALL 遍历 `m_npcDic` 将所有 `m_show = true` 并清空 `SaveData.m_delayShowDic`。
9. THE NPC_Module SHALL 在 UI 中提供按"角色名 / 阵营 / 好感度 / 已死亡"维度的筛选器与排序器。

### Requirement 10: 阵营

**User Story:** 作为修改器用户，我希望能加入或退出任意阵营、一键加入全部阵营，以便不受阵营对立限制接任务。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Faction_Module 面板, THE Faction_Module SHALL 通过 IPC 返回 `DBLoad.NpcCamp` 枚举的全部值与 `SaveData.m_campHash` 当前已加入集合。
2. WHEN 用户对单个阵营点击"加入"按钮, THE Faction_Module SHALL 将该 NpcCamp 加入 `m_campHash`。
3. WHEN 用户对单个阵营点击"退出"按钮, THE Faction_Module SHALL 将该 NpcCamp 从 `m_campHash` 移除，并弹出确认对话框警告"此操作可能导致剧情卡死"。
4. WHEN 用户点击"加入全部阵营", THE Faction_Module SHALL 将 NpcCamp 枚举全部值加入 `m_campHash`。
5. WHEN 用户点击"批量调整阵营好感度", THE Faction_Module SHALL 遍历 `DBLoad.Npc.Dic` 中属于指定 group 的 NPC 调用 `SaveData.ChangeGroupFavo(group, delta)`。
6. THE Faction_Module SHALL 在 UI 中显示每个阵营的成员数量（来自 `DBLoad.Npc.Dic` 中 `m_group` 匹配的条目计数）以及当前与该阵营是否敌对。

### Requirement 11: 任务系统

**User Story:** 作为修改器用户，我希望能查看全部任务、一键完成主线/支线、清除失败状态、解锁所有对话与隐藏剧情。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Task_Module 面板, THE Task_Module SHALL 通过 IPC 返回 `DBLoad.Task.Dic` 全部条目（id / branch / group / name / title / desc）以及 `SaveData.m_receiveHash` / `m_completeHash` / `m_failHash` 当前状态，分组按 branch / group。
2. WHEN 用户对单个任务点击"领取", THE Task_Module SHALL 调用 `SaveData.ReceiveTask(任务id, true)`。
3. WHEN 用户对单个任务点击"完成", THE Task_Module SHALL 先确保任务已被领取（必要时自动补 ReceiveTask），再调用 `SaveData.CompleteTask(任务id, true)`。
4. WHEN 用户对单个任务点击"标记失败", THE Task_Module SHALL 调用 `SaveData.FailTask(任务id, true)`，并弹出确认对话框。
5. WHEN 用户点击"完成所有主线任务"按钮, THE Task_Module SHALL 遍历 `DBLoad.Task.Dic` 中 `m_branch` 等于"主线"的条目（branch 值由用户配置或自动猜测）并调用 `CompleteTask`。
6. WHEN 用户点击"完成所有支线任务"按钮, THE Task_Module SHALL 遍历 `m_branch` 不等于"主线"的条目并调用 `CompleteTask`。
7. WHEN 用户点击"清除全部失败状态", THE Task_Module SHALL 清空 `SaveData.m_failHash`，并允许玩家重新领取这些任务。
8. WHEN 用户点击"解锁全部对话/Wander/委托", THE Task_Module SHALL 遍历 `DBLoad.Dialog.Dic` 调用 `SaveData.UnlockDialog`，遍历 `DBLoad.WanderDialog` 调用 `SaveData.UnlockWander`，遍历 `m_weiTuoLockHash` 调用 `SaveData.UnlockWeiTuo`。
9. THE Task_Module SHALL 在 UI 中提供按状态（未领取 / 进行中 / 已完成 / 已失败）的过滤器以及按 branch / group 的分组视图。

### Requirement 12: 商店与经济

**User Story:** 作为修改器用户，我希望商店随时刷新、自定义货币数量、修改 NPC 钱袋与商品，以便不为银两发愁。

#### Acceptance Criteria

1. WHEN 用户点击"立即刷新所有商店", THE Shop_Module SHALL 清空 `SaveData.m_storeDic` 全部条目（即把每个 NPC 的下次刷新时间戳设为 0）。
2. WHEN 用户点击单个 NPC 的"立即刷新商店", THE Shop_Module SHALL 调用 `SaveData.AddStoreRefresh(npcId)` 或直接将 `m_storeDic[npcId] = 0`。
3. WHEN 用户在 UI 中选择货币物品 ID 并设定目标数量后点击"应用", THE Economy_Module SHALL 计算 `Δ = 目标数量 - SaveData.GetItemNum(货币id)` 并调用 `SaveData.ChangeItem(货币id, Δ, true)`。
4. THE Economy_Module SHALL 在配置中允许用户定义最多 5 个货币 ID（默认包含游戏内"银两"对应物品 id），UI 自动列出便捷按钮。
5. WHEN 用户对某 NPC 输入"补钱"金额并点击"应用", THE Economy_Module SHALL 将 `NpcInfo.m_money` 增加该金额并钳制到 [0, 9999999]。
6. WHILE Shop_Module 的 InfiniteShopStock 开关为开启状态, THE Shop_Module SHALL 每秒检查所有 NPC 的 `ItemDic`，对每个 (id, num) 若 num < 99 则将其重置为 99。
7. WHEN 用户点击"领取全部 PostReward", THE Economy_Module SHALL 遍历 `SaveData.m_postDic` 调用 `SaveData.GetPost(taskId)`。

### Requirement 13: 时间与行动力

**User Story:** 作为修改器用户，我希望能冻结时间、跳时辰、不消耗体力、自由调整回合数，以便控制剧情节奏与延迟事件。

#### Acceptance Criteria

1. WHILE Time_Module 的 FreezeTime 开关为开启状态, THE Time_Module SHALL 每帧记录 `SaveData.m_gameTime` 与 `m_realTime` 的快照，并在下一帧将其重置回快照值，直到开关关闭。
2. WHEN 用户点击"+1 小时" / "+1 天" / "+30 分钟"按钮, THE Time_Module SHALL 调用 `SaveData.AddHour(分钟数 / 60)`（小数部分需要直接修改 `m_realTime` 而非 AddHour）。
3. WHEN 用户输入回合数并点击"设定回合", THE Time_Module SHALL 调用 `SaveData.RefreshTurn(目标回合 - 当前回合)` 或直接写 `SaveData.m_turn`。
4. WHILE Time_Module 的 InfiniteTiLi 开关为开启状态, THE Time_Module SHALL 通过订阅 `SaveData.CostAction` 调用前后差值的方式（或每秒检测）将 `m_tiLi` 维持在 999。
5. WHEN 用户点击"清空所有延迟事件", THE Time_Module SHALL 清空 `SaveData.m_delayShowDic` / `m_delayHideDic` / `m_delayDotDic` / `m_delayCancelDotDic` / `m_monsterShowDic` / `m_resShowDic` 共 6 个延迟字典。
6. WHILE Time_Module 的 SkipBehaviorCost 开关为开启状态, THE Time_Module SHALL 每秒将 `SaveData.m_tiLi` 重置为 999，使任何 `CheckAction(BehaviorType)` 始终通过。
7. THE Time_Module SHALL 在 UI 中实时显示 `Hour:Minute`、`Turn` 与 `RealTime` 三个数值（每秒刷新），关闭面板后停止刷新以节省 IPC 流量。

### Requirement 14: 地图与传送

**User Story:** 作为修改器用户，我希望可以瞬移到任意场景任意坐标、显示全部资源点、一键开宝箱，以便跳过赶路时间。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Map_Module 面板, THE Map_Module SHALL 通过 IPC 返回 `SceneEnum` 的全部值、当前场景 `SaveData.m_scene` 与玩家坐标 `SaveData.m_pos`。
2. WHEN 用户选择目标场景与可选坐标后点击"传送", THE Map_Module SHALL 调用 `SceneMgr.Instance.LoadScene(目标场景, () => { SaveData.m_pos = 目标坐标; }, false)`，回调中先写坐标再触发 `EventManager` 通知地图重新定位玩家。
3. WHEN 用户在战斗中点击"传送"按钮, THE Map_Module SHALL 拒绝执行并提示"战斗中无法传送"。
4. WHEN 用户点击"显示全部资源点", THE Map_Module SHALL 遍历 `SaveData.m_resDic` 将每个 ResInfo 的 `m_show` 设为 true。
5. WHEN 用户点击"显示全部怪物点", THE Map_Module SHALL 遍历 `SaveData.m_monsterDic` 将每个 MonsterInfo 的 `m_show` 设为 true。
6. WHEN 用户点击"一键开启全部宝箱", THE Map_Module SHALL 遍历 `DBLoad.BaoXiang.Dic`（若存在）或 `SaveData.m_treasureDic` 全部 key 调用 `SaveData.OpenTreasure(id)`，并将 id 加入 `m_treasureHash`。
7. WHEN 用户点击"解锁全部场景", THE Map_Module SHALL 通过遍历 `DBLoad.Scene.Dic` 调用 `SaveData.UnlockDialogEx`（若该场景属于剧情解锁型）并把所有场景标记为已访问。
8. THE Map_Module SHALL 在 UI 中提供地图坐标书签功能，允许用户保存最多 20 个命名坐标点（场景 + 坐标 + 描述），书签持久化到 Config_Store。

### Requirement 15: 战斗内修改（玩家方与基础控制）

**User Story:** 作为战斗中的修改器用户，我希望玩家方无敌、技能 CD 清零、无限蓝、必暴击，以便轻松通关。

#### Acceptance Criteria

1. WHILE Combat_Module 的 PlayerInvincible 开关为开启状态且 `Fight.GamePlay.Instance` 不为 null, THE Combat_Module SHALL 在每个 Present 帧（通过 IPC 协调到主线程）遍历 `Fight.GamePlay.Instance` 中所有 `m_camp == CampType.Friend` 的 Role，将其 `m_curHp` 重置为 `m_maxHp`、`m_shield` 维持在用户配置值（默认 0）。
2. WHILE Combat_Module 的 EnemyOneShot 开关为开启状态, THE Combat_Module SHALL 监听 `Fight.GamePlay.Instance.m_actionRole` 变化，当我方角色行动开始时将其 `m_damage` 临时设置为 999999，行动结束（动作回到 Idle）后立即恢复原值。
3. WHILE Combat_Module 的 InfiniteMp 开关为开启状态, THE Combat_Module SHALL 每帧检查我方所有 Role 的 `m_curMp` 并维持其等于 `m_maxMp`。
4. WHILE Combat_Module 的 NoCooldown 开关为开启状态, THE Combat_Module SHALL 在我方 Role 行动开始时遍历其 `m_actives` 与 `m_passives` 并将其内部 `m_curCD` 重置为 0。
5. WHILE Combat_Module 的 InfiniteMove 开关为开启状态, THE Combat_Module SHALL 每帧将我方 Role 的 `m_leftMove` 重置为 `m_maxMove`，使其每回合可无限移动。
6. WHILE Combat_Module 的 GuaranteedCrit 开关为开启状态, THE Combat_Module SHALL 在我方 Role 攻击前将其 `m_tmpCrt` 设置为 1.0f（100% 暴击）。
7. WHILE Combat_Module 的 GuaranteedEva 开关为开启状态, THE Combat_Module SHALL 将我方 Role 的 `m_tmpEva` 设置为 1.0f。
8. WHEN 用户在战斗面板点击"我方满血满蓝"按钮, THE Combat_Module SHALL 遍历友方 Role 调用 `Role.HealHp(99999f)` 与 `Role.HealMp(99999f)`。
9. WHEN 用户在战斗面板点击"敌方全部 1 滴血"按钮, THE Combat_Module SHALL 遍历敌方 Role 设置 `m_curHp = 1`，但不立即触发死亡（避免战斗逻辑异常），仅在玩家下一次攻击时秒杀。
10. WHILE Combat_Module 的 NoActionCost 开关为开启状态, THE Combat_Module SHALL 通过 hook `Role.ActionEnd` 路径（或每帧检测）阻止我方 Role 在使用主动后被设置为 `m_canAct = false`。

### Requirement 16: 战斗 Buff / 状态控制

**User Story:** 作为战斗中的修改器用户，我希望能给任意角色任意 Buff、解除全部异常状态、强制敌方控制状态，以便玩弄战局。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Combat_Buff_Module 面板, THE Combat_Buff_Module SHALL 通过 IPC 返回 `DBLoad.Buff.Dic` 全部条目（id / 名称 / 描述 / 是否 debuff / 持续回合默认值）以及当前战场所有 Role 的 `m_buffs` 列表。
2. WHEN 用户选定目标 Role（友方或敌方）与 Buff id 后点击"添加", THE Combat_Buff_Module SHALL 调用 `Role.AddBuff(buffId, adderRole)`，adderRole 默认取 `Fight.GamePlay.Instance.m_actionRole` 或 `null`。
3. WHEN 用户对某 Role 点击"清除全部 Debuff", THE Combat_Buff_Module SHALL 调用 `Role.RemoveDeBuffs()`。
4. WHEN 用户对某 Role 点击"清除全部 Buff", THE Combat_Buff_Module SHALL 遍历 `Role.m_buffs` 调用 `Role.RemoveBuff(buffId)`。
5. WHEN 用户对某 Role 点击"解除控制状态", THE Combat_Buff_Module SHALL 设置 `Role.m_chaos = false` / `m_sleep = false` / `m_dizziness = false` / `m_silence = false` / `m_seal = false` / `m_moveBreak = false`。
6. WHEN 用户对敌方 Role 点击"施加全控制", THE Combat_Buff_Module SHALL 设置 `m_chaos = true` / `m_sleep = true` / `m_dizziness = true` / `m_silence = true` / `m_seal = true`，并调用 `Role.AddBuff` 添加对应 Buff（若 DBLoad.Buff.Dic 中存在）以保证视觉效果。
7. WHILE Combat_Buff_Module 的 ImmuneAllDebuff 开关为开启状态, THE Combat_Buff_Module SHALL 每帧检查我方 Role 的 `m_buffs`，移除所有 `Type == BuffType.De*` 的 BuffInfo。
8. WHEN 用户点击"批量给我方加 N 个 Buff", THE Combat_Buff_Module SHALL 调用 `Role.AddBuffs(buffIds 数组, adderRole, 回合数)`。

### Requirement 17: 战斗流程控制（一键胜负 / 跳回合 / 行动队列）

**User Story:** 作为修改器用户，我希望在任意时刻一键胜利、跳过敌方回合、立即重新开始战斗，以便处理卡战斗的剧情节点。

#### Acceptance Criteria

1. WHEN 用户点击"一键战斗胜利"按钮, THE Combat_Module SHALL 调用 `Fight.GamePlay.Instance.FightBegin(0)` 之后通过反射调用其私有协程 `FightWin` 的入口（或直接将 `m_win = true` 然后调用 `CheckWin`），强制进入胜利结算流程。
2. WHEN 用户点击"一键战斗失败"按钮, THE Combat_Module SHALL 弹出二次确认；确认后将 `m_fail = true` 并触发 `CheckFail`。
3. WHEN 用户点击"跳过敌方回合", THE Combat_Module SHALL 在敌方 Role 行动开始时调用 `Role.SkipAction()` 让其立刻让出回合。
4. WHEN 用户点击"重新开始战斗", THE Combat_Module SHALL 调用 `Fight.GamePlay.Instance.Restart()`。
5. WHEN 用户点击"取消当前操作（敌方 / 我方）", THE Combat_Module SHALL 调用 `Fight.GamePlay.Instance.Cancle()`。
6. WHILE Combat_Module 的 ShowCombatLog 开关为开启状态, THE Combat_Module SHALL 通过订阅 `Role.OnAddBuff` / `OnRemoveBuff` / `Role.AttackToRole` 等事件（或每帧 diff `m_buffs`）将关键事件以纯文本流推送给 Web_UI 显示。
7. WHEN 用户在战斗面板查看实时数据, THE Combat_Module SHALL 每 200ms 通过 IPC 推送一次战场所有 Role 的核心字段（id / 名称 / 阵营 / m_curHp / m_maxHp / m_curMp / m_maxMp / 当前 Buff 数量 / 状态标志位）。
8. WHEN 用户对单个敌方 Role 点击"立即斩杀", THE Combat_Module SHALL 调用 `Role.Dead()`，并通过 `DamageManager.Instance.NormalDamage` 显示伤害飘字。
9. WHEN 用户在 UI 中点击战场某格并选择"瞬移指定角色到此格", THE Combat_Module SHALL 调用 `Fight.GamePlay.Instance.Move(目标格)`（或反射调用 `Role.OnlyTranslate`），并自动恢复占据格信息。

### Requirement 18: 养成场景（炼丹 / 锻造 / 食谱 / 修炼 / 棋盘 / 钓鱼 / 打猎）

**User Story:** 作为修改器用户，我希望小游戏可以一键最高品质、跳过、不消耗素材，以便专心剧情。

#### Acceptance Criteria

1. WHILE Minigame_Module 的 LianDanBestQuality 开关为开启状态且 `LianDanWindow` 打开, THE Minigame_Module SHALL 通过反射定位 `LianDanWindow` 内部表示当前合成质量的字段（如 `m_quality` / `m_score`）并将其设置为最高档（4 或对应枚举的 Max）。
2. WHILE Minigame_Module 的 DaZaoBestQuality 开关为开启状态且 `DaZaoWindow` 打开, THE Minigame_Module SHALL 同样将其内部品质字段设置为最高。
3. WHILE Minigame_Module 的 EatNoCost 开关为开启状态, THE Minigame_Module SHALL 通过订阅 `EatWindow` 的物品消耗事件（或 diff `m_itemDic`）回填消耗的食材。
4. WHEN 用户点击"修炼直接出师"按钮, THE Minigame_Module SHALL 在 `XiuLianWindow` 打开时直接将其内部进度字段设为 100%。
5. WHEN 用户在棋盘小游戏（`ChessWindow`）中点击"自动获胜", THE Minigame_Module SHALL 通过反射设置棋盘胜利标志位。
6. WHEN 用户在 `FishWindow` / `HuntWindow` 打开时点击"立即结算最高奖励", THE Minigame_Module SHALL 通过反射定位结算字段并将其奖励档位设置为最高。
7. THE Minigame_Module SHALL 在 UI 中显示当前打开的小游戏窗口名称，未打开时显示"无活动小游戏"。
8. IF 任意反射字段在游戏更新后名称发生变化导致定位失败, THEN THE Minigame_Module SHALL 在日志中记录"字段定位失败：<窗口名>.<字段名>"，禁用对应开关并不影响游戏进程。

### Requirement 19: 成就与图鉴

**User Story:** 作为修改器用户，我希望一键解锁全部成就与图鉴，让 Steam 列表与游戏内收藏簿全亮。

#### Acceptance Criteria

1. WHEN 用户点击"解锁全部成就", THE Achievement_Module SHALL 遍历 `DBLoad.Achieve.Dic` 全部 key 调用 `GlobalData.CompleteAchieve(id)`，每个 id SHALL 检查 `AchieveCompleted(id)` 避免重复触发 Steam API。
2. WHEN 用户点击"图鉴：物品全收集", THE Achievement_Module SHALL 遍历 `DBLoad.Item.Dic` 全部 key 调用 `GlobalData.GotItem(id)`，并将这些 id 加入 `SaveData.m_itemGotHash`。
3. WHEN 用户点击"图鉴：道具全收集", THE Achievement_Module SHALL 遍历 `DBLoad.Prop.Dic` 调用 `GlobalData.AddPropHash(id)`。
4. WHEN 用户点击"图鉴：材料全收集", THE Achievement_Module SHALL 遍历 `DBLoad.Mat`（若不存在则取 ItemData.m_type 为材料类）调用 `GlobalData.AddMatHash(id)`。
5. WHEN 用户点击"图鉴：钓获/猎物全收集", THE Achievement_Module SHALL 遍历 `DBLoad.Fish.Dic` 与 `DBLoad.Hunt.Dic` 分别调用 `AddFishHash` / `AddHuntHash`。
6. WHEN 用户点击"已读全部书籍", THE Achievement_Module SHALL 遍历 `DBLoad.Book.Dic` 调用 `SaveData.AddFavoBook(id)`。
7. WHEN 用户点击"解锁全部新手引导", THE Achievement_Module SHALL 遍历 `DBLoad.Guide.Dic` 调用 `GlobalData.Guide(id)`。
8. THE Achievement_Module SHALL 在 UI 顶部显示 `GlobalData.Point`（成就点）的当前值，并允许用户输入目标值后点击"应用"直接覆盖该字段。
9. WHEN 用户点击"刷新 Steam 状态", THE Achievement_Module SHALL 调用 `GlobalData.RefreshSteam()`。

### Requirement 20: GM 控制台与反射控制台

**User Story:** 作为高级用户，我希望能打开游戏自带 GM 窗口、实时查看任意游戏对象字段、手动触发任意事件、读写任意类静态字段，以便深度调试。

#### Acceptance Criteria

1. WHEN 用户点击"打开游戏 GM 窗口", THE GM_Console SHALL 调用 `UIManager.Instance.OpenUI(WindowType.GmWindow)`；IF 该 WindowType 在游戏中不存在或返回 null，THEN THE GM_Console SHALL 在 UI 中弹出"GmWindow 不可用"提示。
2. WHEN 用户在 Reflection_Console 输入 `命名空间.类名.字段路径`（支持嵌套：如 `SaveManager.Instance.m_saveData.m_hp`）并点击"读取", THE Reflection_Console SHALL 通过反射逐级解析路径并返回字段值的字符串表示，IPC 帧大小限制 16KB。
3. WHEN 用户在 Reflection_Console 输入路径与新值后点击"写入", THE Reflection_Console SHALL 通过反射将值赋给目标字段，类型转换支持 Int32 / Single / Double / Boolean / String 与游戏内 enum；不支持的类型 SHALL 拒绝写入并返回错误。
4. WHEN 用户点击"读取整个对象 dump"按钮, THE Reflection_Console SHALL 把目标对象的全部字段（含 BindingFlags.Public | NonPublic | Instance）展开为 JSON（嵌套深度上限 3，集合长度上限 50），单次 dump SHALL 在 1 秒内完成。
5. WHILE Reflection_Console 的 LiveWatch 开关为开启状态, THE Reflection_Console SHALL 每 200ms 重新读取用户已"加入观察"的字段路径列表（最多 16 条）并推送给 Web_UI 实时显示。
6. WHEN 用户在 EventTrigger 区域选择 EventEnum 值与最多 4 个参数（int / string / bool）后点击"触发", THE Reflection_Console SHALL 调用 `EventManager.Instance.Send(枚举值, 参数数组)`。
7. THE Reflection_Console SHALL 提供"快捷路径预设"功能，用户可命名保存常用路径（如"我的血量 → SaveManager.Instance.m_saveData.m_hp"），最多 50 条，持久化到 Config_Store。
8. IF 反射调用抛出 TargetInvocationException 或路径解析失败, THEN THE Reflection_Console SHALL 捕获异常并在 UI 中以错误样式返回，不影响游戏进程也不导致面板崩溃。

### Requirement 21: 存档管理

**User Story:** 作为修改器用户，我希望能列出全部存档、备份/还原、导出/导入，以及在不进游戏的情况下编辑存档，以便安全实验。

#### Acceptance Criteria

1. WHEN Web_UI 打开 Save_Manager_Wrapper 面板, THE Save_Manager_Wrapper SHALL 通过 IPC 返回 `SaveManager.Instance.GetSaves(SaveEnum.Normal)` / `GetSaves(SaveEnum.Auto)` / `GetSaves(SaveEnum.Fixed)` 三类存档列表（含 m_path / m_name / m_saveTime / m_diffucultEnum / m_scene）。
2. WHEN 用户对单个存档点击"快速备份", THE Save_Manager_Wrapper SHALL 把存档原始文件复制到 `<游戏目录>/JinguCheat/SaveBackup/<原文件名>_<时间戳>.bak`。
3. WHEN 用户点击"备份当前进度（QuickSave）", THE Save_Manager_Wrapper SHALL 调用 `SaveManager.Instance.QuickSave()`。
4. WHEN 用户点击"创建固定存档（防回档）", THE Save_Manager_Wrapper SHALL 调用 `SaveManager.Instance.FiexedSave(用户输入名称, 1)`。
5. WHEN 用户对单个存档点击"导出", THE Save_Manager_Wrapper SHALL 把该存档原始文件复制到用户选定的本地目录。
6. WHEN 用户点击"导入存档", THE Save_Manager_Wrapper SHALL 把用户选定的 .save 文件复制到游戏存档目录并刷新存档列表，复制前 SHALL 校验文件大小与魔数（前 4 字节）以排除明显错误的文件。
7. WHEN 用户对单个存档点击"删除", THE Save_Manager_Wrapper SHALL 弹出二次确认对话框；确认后调用 `SaveManager.Instance.Del(存档对象)` 并自动备份原文件到 SaveBackup。
8. THE Save_Manager_Wrapper SHALL 提供"存档基础信息编辑器"，允许在不进入游戏的前提下读取目标存档文件、解码 SaveData JSON 并允许修改 `m_leaderName` / `m_leaderFamily` / `m_diffucultEnum` 三个字段后回写。
9. THE Save_Manager_Wrapper SHALL 在 UI 中显示存档备份目录大小，超过 500MB SHALL 提示用户清理。

### Requirement 22: 热键与快捷栏

**User Story:** 作为修改器用户，我希望能给任意修改器功能绑定快捷键，并在战斗中拥有快捷条，以便不打开面板就能用。

#### Acceptance Criteria

1. THE Hotkey_Profile SHALL 维护一个 `Dictionary<功能ID, KeyCode>` 映射，功能 ID 由各 Cheat_Module 在注册时声明，UI 自动列出全部功能。
2. WHEN 用户在热键面板对某功能点击"录制热键"按钮并按下任意键, THE Hotkey_Profile SHALL 在 5 秒内捕获该按键、写入映射并立即生效；IF 该按键已被其他功能占用，THEN THE Hotkey_Profile SHALL 弹出"冲突，是否替换"对话框。
3. WHEN 任意功能的热键被按下（通过 Web_UI 或 GameInputHook 转发的键盘事件）, THE Hotkey_Profile SHALL 调用对应功能的 Toggle / Trigger 入口；该路径 SHALL 与 Toggle_Hotkey（Home 键开关 Overlay）共存且不冲突。
4. THE Hotkey_Profile SHALL 支持命名方案（默认 / 战斗向 / 日常向），用户可在下拉框切换；切换 SHALL 在 100ms 内将全部映射应用到位。
5. THE Hotkey_Profile SHALL 在战斗面板中渲染快捷条（最多 12 槽），每槽可绑定单个功能 ID；运行中按对应数字键 1-9 + 0 + - + = SHALL 触发该槽功能。
6. WHEN 用户长按某个快捷槽 1 秒, THE Hotkey_Profile SHALL 弹出"修改 / 清除"菜单，从中可重新绑定。
7. THE Hotkey_Profile SHALL 持久化所有方案与快捷条到 Config_Store，文件格式与 Cheat_Manager 共用。
8. IF 当前游戏窗口不是前台窗口, THEN THE Hotkey_Profile SHALL 不响应任何热键（与 jingu-cheat-overlay R8.3 一致）。

### Requirement 23: 配置持久化与导入导出

**User Story:** 作为修改器用户，我希望所有功能开关、数值与热键都能持久化保存，并支持导出导入与多个配置档切换。

#### Acceptance Criteria

1. THE Config_Store SHALL 把全部 Cheat_Module 的状态（开关 / 数值 / 选择项）以及 Hotkey_Profile 序列化为单个 UTF-8 JSON 文件 `<插件目录>/JinguCheat.Cheats.json`。
2. WHEN 任意 Cheat_Module 的状态发生变化, THE Config_Store SHALL 在 500ms 内（debounce 节流）将变化写入磁盘，避免每次开关都引发 IO。
3. WHEN 插件启动, THE Config_Store SHALL 读取配置文件并将每条状态分发给对应模块；IF 文件不存在或 JSON 解析失败，THEN THE Config_Store SHALL 使用每个模块的默认值并在日志中记录原因。
4. WHEN 用户点击"导出配置", THE Config_Store SHALL 把当前 JSON 复制到用户选定的本地路径。
5. WHEN 用户点击"导入配置", THE Config_Store SHALL 从用户选定文件读取 JSON、校验 schema（含版本号字段 schemaVersion），通过后覆盖当前配置并触发各模块重新加载。
6. THE Config_Store SHALL 支持最多 5 个命名 Profile（Profile1..Profile5），切换 Profile SHALL 在 100ms 内将所有模块状态切换到位。
7. IF 配置 schemaVersion 与插件期望不匹配, THEN THE Config_Store SHALL 尝试按映射表迁移；迁移失败 SHALL 备份原配置到 `<插件目录>/JinguCheat.Cheats.<时间戳>.bak.json` 并使用默认值启动。
8. THE Config_Store SHALL 提供"重置全部配置"按钮，点击后弹出二次确认，确认后清空全部模块状态并恢复默认值。

### Requirement 24: 安全、稳定性与版本兼容

**User Story:** 作为修改器维护者，我希望修改器在游戏更新或反射失败时不会让游戏崩溃，并能在故障时自我降级。

#### Acceptance Criteria

1. WHEN 插件启动, THE Cheat_Manager SHALL 计算 `Assembly-CSharp.dll` 的 SHA-256 hash 并与 Config_Store 中记录的"已知兼容 hash 列表"比对；IF 不匹配，THEN THE Cheat_Manager SHALL 在 Web_UI 顶部显示警告横幅"游戏版本可能不兼容，部分功能或将失效"，但 SHALL 不阻止插件继续运行。
2. WHEN Game_Bridge 在反射查找类型 / 字段 / 方法时返回 null, THE Game_Bridge SHALL 在日志中记录"反射定位失败：<完整名称>"并把对应符号在内部缓存中标记为不可用，后续调用 SHALL 立即返回空值而不重复反射。
3. THE Game_Bridge SHALL 提供 health-check 接口，列出所有已注册符号的可用性；UI 在每个 Cheat_Module 顶部 SHALL 显示该模块依赖符号的可用率（如 "12 / 14 可用"），低于 80% SHALL 自动禁用该模块。
4. IF 任意 Cheat_Module 的写操作连续抛出 3 次异常, THEN THE Cheat_Manager SHALL 自动禁用该模块并在 UI 顶部 toast 提示"<模块名> 已自动禁用，请查看日志"。
5. THE Cheat_Manager SHALL 把所有日志写入 `<插件目录>/Logs/JinguCheat.Cheats.<日期>.log`，日志按日期切分，保留最近 7 天，超过 7 天的自动删除。
6. WHILE 修改器正在执行批量操作（如"全部物品满"）, THE Cheat_Manager SHALL 在 Web_UI 显示进度条（百分比 + 当前处理项），用户可点击"取消"中断；中断 SHALL 不回滚已完成的部分。
7. THE Cheat_Manager SHALL 提供"全模块紧急关闭"按钮（默认热键 Shift + Home），按下后 1 秒内对所有启用的 Cheat_Module 调用 Revert 接口，恢复 SaveData 与 Role 字段到加载前状态。
8. WHEN `MainThreadDispatcher.Schedule` 队列长度超过 200, THE Cheat_Manager SHALL 拒绝新的写操作请求并提示"修改器繁忙，请稍后再试"，避免主线程积压导致游戏卡顿。
9. IF 同时启用了相互冲突的功能（如 Player_Module.LockHp 与 Combat_Module.PlayerInvincible 同时开启）, THEN THE Cheat_Manager SHALL 在 UI 中以信息样式提示用户"功能 A 与 功能 B 重复，建议关闭其中一个"，但 SHALL 不强制关闭任意一方。
