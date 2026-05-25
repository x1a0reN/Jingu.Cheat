# Cheat Features 端到端冒烟脚本

> 对应 `.kiro/specs/cheat-features/tasks.md` §14.7、design.md §Testing Strategy 端到端冒烟。
>
> 每个里程碑发版前完整跑一轮，用真实游戏验证关键路径。覆盖 R1.1-R1.8 / R2.1-R2.5 / R5.2 / R11.3 / R15.1 / R18.1 / R23.6 / R24.7。

## 准备

- Windows 10/11 x64
- 已部署 `JinguCheat.Overlay` 全部产物到游戏目录（参见 `docs/Packaging.md`）
- 干净的存档槽位 1 个（避免污染日常存档）
- 桌面准备一份 Profile JSON 文件用于第 9 步导入

冒烟过程中持续观察：
- `JinGu_Data/Plugins/JinguCheat/Logs/*.log` 不出现 `Exception` 或 `[Trip]` 字样
- 存档目录 `JinGu_Data/SaveData/` 没有体积异常增长
- 任务栏 / 任务管理器中 JinGu.exe CPU 占用稳定在原来基线（不应飙升）

## 11 步脚本

### 1. Boot → Menu 切换 / UI 模块裁剪

1. 启动 `JinGu.exe`
2. 在主菜单 Overlay 应当显示
3. 验证 Web UI 状态：仅以下模块面板**可用**（其他模块按钮置灰，标 `is-session-forbidden`）
   - `hotkey`、`save-manager`、`config`、`reflection-console`、`gm-console`
4. 验证 `__bridge-state__` 事件触发后顶栏指示器从"等待"切换到"已连接"

✅ R1.1 / R1.2

### 2. 进入 Field：所有 Field 模块启用

1. 主菜单点击"新建存档"，进入游戏世界
2. 等待存档完成读档（约 1-2 秒）
3. 验证 Web UI：除 `combat` / `combat-buff` / `quickbar` / `minigame` 外的全部模块面板**可用**
4. 检查日志，应有 `session-changed from=Menu to=Field` 一行

✅ R1.2

### 3. 玩家面板：LockHp 验证

1. 切到"角色" Tab
2. 打开"锁定 HP" toggle
3. 让玩家被攻击（小怪一次普攻即可）
4. 观察血条：HP 数值应在每个 200ms tick 内被回写到上限
5. 关闭 toggle，再次被攻击，HP 应正常下降
6. 检查日志无 Exception

✅ R2.1 / R2.6

### 4. 物品面板：搜索 + 发放

1. 切到"物品" Tab
2. 在物品操作卡：在 itemId 输入框填入"金疮药"对应的 ID（参见 `DBLoad.Item`，常见为 `2001`）
3. 点"发放"按钮
4. 打开游戏背包，应出现 1 个金疮药
5. 在右侧搜索框输 "丹"，验证返回的 inventory.search 结果含丹方相关物品
6. 测试"全发物品"按钮（弹原生 confirm，确认后批量发放）：观察 `batch-progress` 事件流横条进度变化

✅ R5.2 / R5.3

### 5. 任务面板：完成单个任务 / 主线

1. 切到"游戏" Tab → 任务卡
2. 点"完成主线"按钮（弹 confirm，确认）
3. 进入游戏内任务 UI 验证主线全部标"已完成"
4. 没有抛异常 / 弹错误 toast

✅ R11.3

### 6. 进入战斗：Combat 模块启用 + PlayerInvincible

1. 在野外触发战斗
2. 验证 Web UI：`combat`、`combat-buff`、`quickbar` 面板从禁用切到可用，`time` / `npc` / `task` 等切到 `is-session-forbidden`（受 R1.3 控制）
3. 切到"战斗" Tab → 战斗开关卡
4. 打开"玩家无敌" toggle
5. 让敌方攻击玩家：HP 不下降
6. 关闭 toggle，敌方攻击：HP 正常下降

✅ R15.1 / R1.3

### 7. 战斗结束：自动回滚

1. 击败敌方或者使用"立即胜利"（如果有 `combat.instant-win` 按钮）
2. 战斗结束界面出现，回到 Field
3. 验证：
   - Web UI 中战斗 Tab 全部 toggle 视觉归零
   - `combat` 模块的所有写过的 Role 字段被还原（无残留 buff / damage 异常）
4. 日志中应有 `session-changed from=Combat to=Field`

✅ R1.3 / R15.10

### 8. 炼丹：LianDanBestQuality

1. 在游戏内进入炼丹小游戏窗口
2. 验证 Web UI：`minigame` 面板从禁用切到可用
3. 打开"炼丹最高品质" toggle
4. 在游戏内点击炼丹流程的"开始"
5. 验证产出丹药品质达到最高
6. 关闭炼丹窗口，回到 Field：`minigame` 面板再次禁用

✅ R18.1

### 9. Profile 切换 / 导出导入 round-trip

1. 切到"关于" Tab → Profile 卡
2. 当前激活 `default`，已有若干开关打开
3. 点"切换"按钮选择 `Profile1`（如不存在则创建）
4. 验证：
   - `profile-changed` 事件触发，所有开关重新拉取（panel-binder 自动 read-back）
   - 之前 default 的开关全恢复 false（新 profile 是干净状态）
5. 在 `Profile1` 上随便打开几个 toggle，比如 `time.freeze-toggle`
6. 点"导出"，把 JSON 保存到桌面
7. 切换回 `default`，再点"导入"加载刚才的 JSON
8. 验证：导入后激活的 profile 名字 + 各 toggle 状态与导出时**完全一致**
9. 检查日志无 Exception

✅ R23.6

### 10. 紧急关闭：Shift+Home

1. 打开多个开关（player.lock-hp / combat.toggle-no-cooldown / time.freeze-toggle / ...）
2. 在游戏世界按 `Shift+Home`
3. 验证：
   - 所有开关 toggle 在 1 秒内**视觉归零**
   - Web UI 顶栏出现"已紧急停用"banner（warning 级）
   - 游戏内角色血条 / 状态恢复正常（数值不再被 Tick 写回）
4. 检查日志：每个模块输出一条 `Revert` 日志，无异常
5. 重启 overlay（关闭并重新进入游戏）后 emergencyFlag 应清掉，开关可以再次打开

✅ R24.7

### 11. 关游戏：干净退出 + 存档完整

1. 关闭游戏（标准 Quit 流程）
2. 检查日志末尾应包含：
   - `CheatManager.Dispose` 一行
   - 每个模块各一条 `Revert` 日志
   - 没有 `Exception` 出现
3. 用 Notepad 打开 `JinGu_Data/SaveData/<最近存档>.sav`（或对应文件），文件大小与启动 overlay 之前**对比无显著变化**
4. 重新启动游戏，进入第 1 步使用的存档：
   - 角色 HP / MP / 物品数量与冒烟前**一致**
   - 没有出现"存档损坏"提示

✅ R1.7 / R1.8 / R24.4 / R24.7

## 不通过怎么办

- 命中第 3 / 6 / 8 步的"开关无效"现象：先看对应模块的 `RequiredSymbols` 反射符号在游戏当前版本是否仍然存在。`HealthReport` 显示降级时模块会自动禁用 toggle，避免错误写入。
- 命中第 7 / 11 步的"存档污染"：紧急情况下用 `JinGu_Data/JinguCheat/SaveBackup/` 下的最新备份恢复（`save-manager` 模块的备份策略，详见 design.md §M21）。
- 命中第 10 步"未在 1 秒内归零"：检查 `EmergencyDisable.Trigger` 实际触发模块数 / 单模块 Revert 耗时，可能是某个 Module.OnRevert 内有 IO 阻塞。

## 自动化覆盖范围

11 步中代码侧可自动化的部分：
- 步骤 1 / 2 / 6 / 7 部分：`tests/JinguCheat.Overlay.Tests/IntegrationFlowTests.cs`
- 步骤 9：`tests/JinguCheat.Overlay.Tests/ProfileManagerTests.cs`
- 步骤 10：`tests/JinguCheat.Overlay.Tests/EmergencyDisableTests.cs` + `IntegrationFlowTests.Emergency_*`
- 步骤 3 / 4 / 5 / 8：依赖真实 SaveData / DBLoad，不在自动化范围

游戏内行为（动画 / 音效 / UI 渲染）必须人工验证。
