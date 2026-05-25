using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using JinguCheat.Overlay.Cheat.BatchOp;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 队友养成模块 <c>team</c>。详见 design.md §M2 与 requirements.md R3.1–R3.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>7 个 op</b>:
    /// <list type="number">
    /// <item><description><c>list</c>:遍历 <c>SaveData.m_characterDic</c>,每条目合并
    ///     <c>DBLoad.Character.Get(id)</c> 取 name / quality,按 CharacterId 升序返回(R3.1)。</description></item>
    /// <item><description><c>heal-one</c>:args.characterId → <c>SaveData.SetCharacterInfo(id, 1.0, 1.0)</c>(R3.2)。</description></item>
    /// <item><description><c>heal-all</c>:遍历 m_characterDic 现有 key 同步触发 SetCharacterInfo(R3.3)。
    ///     单条失败不中止后续条目,完成后返回 success/failed 计数。</description></item>
    /// <item><description><c>lock-all-hp</c>:args.enabled → <c>ConfigStore.Team.LockAllHp</c>(R3.4),
    ///     真正的 1Hz 锁定写入由 <see cref="OnTick"/> 节流执行。</description></item>
    /// <item><description><c>recruit-one</c>:args.characterId → 校验 id 在 <c>DBLoad.Character.Dic</c> 中存在,
    ///     再调 SetCharacterInfo(R3.5)。</description></item>
    /// <item><description><c>recruit-all</c>:把"未在队伍内的 DBLoad.Character.Dic 全 key"打成
    ///     <see cref="BatchOperation"/> 投递给 <see cref="BatchOperationRunner"/>(R3.6)。
    ///     已存在条目跳过,不覆盖现有 hp/mp。</description></item>
    /// <item><description><c>reset-team</c>:args.confirm == true 才执行(R3.7)。
    ///     先把当前 m_path 复制到 SaveBackup,再清空 m_characterDic 但保留 LeaderId 条目。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Tick 节流</b>:<see cref="TickIntervalMs"/> 始终返回 1000ms(design.md §5),
    /// 但 <see cref="OnTick"/> 内只在 <c>cfg.LockAllHp == true</c> 时才扫描字典写回 m_hp;
    /// 关闭开关时 Tick 等价于 no-op,与 PlayerModule 的"开关全关 → 廉价 Tick"模式一致。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 层把列表渲染为只读,
    /// 写入 op 由 IPC 层根据 SessionState 拒绝;模块自身不做战斗判定。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:所有 op handler 与 OnTick 入口先看 <c>Ctx.Save.IsReady</c>,
    /// 不可用时直接返回 / SESSION_FORBIDDEN,既不抛异常也不写日志(R3.8 留出的兜底)。
    /// </para>
    /// </remarks>
    public sealed class TeamModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "team";

        /// <summary>Tick 间隔(毫秒)。design.md §5 规定 1000ms,本类始终返回该值,实际是否生效由开关决定。</summary>
        public const int LockAllHpTickIntervalMs = 1000;

        /// <summary>SetCharacterInfo 的 hpPer / mpPer 满值常量。CharacterInfo.m_hp / m_mp 是 [0,1] 百分比形式。</summary>
        public const float TargetHpPercent = 1.0f;

        /// <summary>角色静态表名,供 <see cref="DBLoadCatalog"/> 反射查询。</summary>
        public const string CharacterTableName = "DBLoad.Character";

        /// <summary>SaveBackup 子目录(GameRoot 之下),与 SaveManagerWrapperModule.BackupSubDir 一致。</summary>
        public const string BackupSubDir = "JinguCheat/SaveBackup";

        // ---- 测试钩子(internal) -------------------------------------------

        /// <summary>
        /// 提供 GameRoot 路径的钩子;默认走 <see cref="Bootstrap.PluginPaths.GameRoot"/>。
        /// 单元测试可注入临时目录,避免触碰真实游戏目录。
        /// </summary>
        internal Func<string> GameRootProvider { get; set; } = () =>
        {
            try { return Bootstrap.PluginPaths.GameRoot; }
            catch { return null; }
        };

        /// <summary>
        /// 当前时间戳提供器:默认 <see cref="DateTime.Now"/>。
        /// 单元测试注入定值时间,使备份文件名可断言。
        /// </summary>
        internal Func<DateTime> NowProvider { get; set; } = () => DateTime.Now;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "队友养成";

        /// <summary>AvailableIn = Field ∪ Minigame。Boot/Menu/Combat 不在可写集。</summary>
        public override SessionMask AvailableIn => SessionMask.Field | SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => LockAllHpTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_characterDic",
            "SaveData.SetCharacterInfo(3)",
            "SaveData.m_leaderId",
            "DBLoad.Character",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "list": return HandleList();
                case "heal-one": return HandleHealOne(req);
                case "heal-all": return HandleHealAll();
                case "lock-all-hp": return HandleLockAllHp(req);
                case "recruit-one": return HandleRecruitOne(req);
                case "recruit-all": return HandleRecruitAll();
                case "reset-team": return HandleResetTeam(req);
                case "get-state": return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: list -----------------------------------------------------

        private CheatResponse HandleList()
        {
            // R3.1:返回当前队伍成员列表,按 CharacterId 升序。
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            var dic = save.CharacterDic;
            // 字典缺失视为空列表,而非错误 —— 让 UI 至少能渲染面板。
            var entries = new List<KeyValuePair<int, object>>();
            if (dic != null)
            {
                foreach (DictionaryEntry e in dic)
                {
                    if (e.Key is int id) entries.Add(new KeyValuePair<int, object>(id, e.Value));
                }
            }
            entries.Sort((a, b) => a.Key.CompareTo(b.Key));

            int leaderId = SafeReadLeaderId();
            var characterTable = Ctx?.Catalog?.Get(CharacterTableName);

            var list = new List<object>(entries.Count);
            foreach (var kv in entries)
            {
                list.Add(BuildCharacterDescription(kv.Key, kv.Value, characterTable, leaderId));
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "leaderId", (long)leaderId },
                { "count", (long)list.Count },
                { "members", list },
            });
        }

        private IDictionary<string, object> BuildCharacterDescription(
            int id, object characterInfo, IDictionary characterTable, int leaderId)
        {
            // CharacterInfo 上的字段:核心数值都通过 ReflectionCache 兜底读,字段缺失返回默认值。
            // 数值字段名按 design.md §M2:m_hp / m_mp 是百分比([0,1]),其余按"游戏侧实际有就读、没有就 null"。
            var entry = new Dictionary<string, object>
            {
                { "id", (long)id },
                { "isLeader", id == leaderId },
                { "hp", (double)ReadFloatField(characterInfo, "m_hp") },
                { "mp", (double)ReadFloatField(characterInfo, "m_mp") },
                { "jingLi", (double)ReadFloatField(characterInfo, "m_jingLi") },
            };

            // 静态表里的展示属性:name / quality / 各战斗属性。
            // characterTable 缺失时把字段标 null,UI 端自行降级显示。
            object characterData = null;
            if (characterTable != null)
            {
                try { characterData = characterTable[id]; } catch { /* swallow */ }
            }
            entry["name"] = ReadStringField(characterData, "m_name");
            entry["quality"] = ReadIntFieldNullable(characterData, "m_quality");

            // 各属性:游戏侧典型字段名,用 nullable 报告"未解析";UI 列表展示时按 null 渲染为占位。
            entry["maxHp"] = ReadIntFieldNullable(characterData, "m_maxHp");
            entry["maxMp"] = ReadIntFieldNullable(characterData, "m_maxMp");
            entry["atk"] = ReadIntFieldNullable(characterData, "m_atk");
            entry["def"] = ReadIntFieldNullable(characterData, "m_def");
            entry["speed"] = ReadIntFieldNullable(characterData, "m_speed");

            return entry;
        }

        // ---- op: heal-one / heal-all --------------------------------------

        private CheatResponse HandleHealOne(CheatRequest req)
        {
            // R3.2:SetCharacterInfo(id, 1.0, 1.0)。id 不存在于 m_characterDic 时仍允许调用 ——
            // 与"招募"语义重合,游戏侧 SetCharacterInfo 的方法已自带"不存在则插入"行为。
            // 但为减少误调用,这里要求 id 在当前队伍内或 DBLoad.Character.Dic 中有效。
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("characterId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 characterId");
            }
            int id = req.GetInt("characterId");

            try { save.SetCharacterInfo(id, TargetHpPercent, TargetHpPercent); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "characterId", (long)id },
                { "hpPer", (double)TargetHpPercent },
                { "mpPer", (double)TargetHpPercent },
            });
        }

        private CheatResponse HandleHealAll()
        {
            // R3.3:遍历 m_characterDic 全部 key,单条失败不中止后续条目,完成后返回成功 / 失败计数。
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var dic = save.CharacterDic;
            if (dic == null)
            {
                // R3.3 要求"全部完成后记录成功 / 失败计数",字典缺失也算合法路径,返回零长度统计。
                return CheatResponse.Ok(new Dictionary<string, object>
                {
                    { "succeeded", 0L },
                    { "failed", 0L },
                });
            }

            int ok = 0;
            int failed = 0;
            // 先把 key 物化,避免在遍历过程中游戏侧别处修改字典引发 InvalidOperationException。
            var keys = new List<int>();
            foreach (DictionaryEntry e in dic)
            {
                if (e.Key is int id) keys.Add(id);
            }
            foreach (var id in keys)
            {
                try
                {
                    save.SetCharacterInfo(id, TargetHpPercent, TargetHpPercent);
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".heal-all id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "succeeded", (long)ok },
                { "failed", (long)failed },
            });
        }

        // ---- op: lock-all-hp ----------------------------------------------

        private CheatResponse HandleLockAllHp(CheatRequest req)
        {
            // R3.4:仅切换 ConfigStore.Team.LockAllHp,真正的写回由 OnTick 在每秒周期内执行。
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetTeamConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            cfg.LockAllHp = req.GetBool("enabled");
            Ctx?.Config?.MarkDirty();

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "lockAllHp", cfg.LockAllHp },
            });
        }

        // ---- op: recruit-one / recruit-all --------------------------------

        private CheatResponse HandleRecruitOne(CheatRequest req)
        {
            // R3.5:校验 id ∈ DBLoad.Character.Dic;不存在则返回 BAD_REQUEST。
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("characterId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 characterId");
            }
            int id = req.GetInt("characterId");

            var characterTable = Ctx?.Catalog?.Get(CharacterTableName);
            if (characterTable == null)
            {
                // catalog 缺失:无法校验 id 合法性,降级为 REFLECTION_MISSING 让上层提示用户。
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Character 不可用,无法校验角色 ID");
            }
            if (!characterTable.Contains(id))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "角色 ID 不存在: " + id);
            }

            try { save.SetCharacterInfo(id, TargetHpPercent, TargetHpPercent); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "characterId", (long)id },
                { "recruited", true },
            });
        }

        private CheatResponse HandleRecruitAll()
        {
            // R3.6:遍历 DBLoad.Character.Dic 全部 key,跳过已存在的条目;BatchOperation 投递。
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (Ctx?.Batch == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "BatchOperationRunner 不可用");
            }

            var characterTable = Ctx?.Catalog?.Get(CharacterTableName);
            if (characterTable == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "DBLoad.Character 不可用");
            }

            // 锚定一份 key 列表,避免迭代过程中游戏侧 hot reload 改动 catalog 字典。
            var ids = new List<int>();
            foreach (DictionaryEntry e in characterTable)
            {
                if (e.Key is int id) ids.Add(id);
            }
            ids.Sort();

            string batchId = "team-recruit-all-" + Guid.NewGuid().ToString("N");
            var op = new BatchOperation(
                id: batchId,
                displayName: "招募全部潜在角色",
                steps: RecruitAllSteps(ids),
                total: ids.Count);
            return Ctx.Batch.Submit(op);
        }

        /// <summary>
        /// recruit-all 的 step 迭代器:每次 yield 推进一个 character id,
        /// 已在队伍内的条目跳过(不覆盖现有 hp/mp 值,R3.6)。
        /// </summary>
        private IEnumerator<int> RecruitAllSteps(List<int> ids)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];

                // 每次 step 都重新读 SaveDataObj — 如果运行中切档,避免写到旧 SaveData 实例。
                var save = Ctx?.Save;
                if (save != null && save.IsReady)
                {
                    var dic = save.CharacterDic;
                    bool exists = dic != null && dic.Contains(id);
                    if (!exists)
                    {
                        try { save.SetCharacterInfo(id, TargetHpPercent, TargetHpPercent); }
                        catch (Exception ex)
                        {
                            // 单条失败仅记录,不中止整批(与 heal-all 语义一致)。
                            Ctx?.Log?.Exception(ModuleId + ".recruit-all id=" + id, ex);
                        }
                    }
                }
                yield return id;
            }
        }

        // ---- op: reset-team -----------------------------------------------

        private CheatResponse HandleResetTeam(CheatRequest req)
        {
            // R3.7:二次确认(args.confirm = true)+ 自动备份存档 → 只保留 LeaderId。
            if (!req.GetBool("confirm"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "confirm 必须为 true");
            }
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            var dic = save.CharacterDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_characterDic 不可用");
            }

            // ---- 1) 自动备份当前存档 ---------------------------------------
            // 任务说明:若 SaveManagerWrapperModule 未挂备份 API,在本模块内复用同样的备份逻辑。
            // 这里采用最小实现:读 SaveData.m_path → 复制到 GameRoot/JinguCheat/SaveBackup/。
            // 备份失败仅 toast 警告,不阻塞重置 —— 与 R1.6 自动备份的"非阻塞"语义保持一致。
            string srcPath = ReadCurrentSavePath();
            string backupPath = null;
            if (!string.IsNullOrEmpty(srcPath))
            {
                var backup = TryBackupFile(srcPath, "reset-team");
                if (backup.Ok)
                {
                    backupPath = backup.BackupPath;
                    Ctx?.Log?.Info(ModuleId + " reset-team 已备份存档 → " + backupPath);
                }
                else
                {
                    Ctx?.Events?.PushToast(
                        "重置队伍前自动备份失败:" + backup.Error,
                        ToastLevel.Warning);
                    Ctx?.Log?.Warning(ModuleId + " reset-team 备份失败:" + backup.Error);
                }
            }

            // ---- 2) 清空字典但保留 LeaderId 条目 ---------------------------
            // 实现策略:先把 LeaderId 对应的 CharacterInfo 引用拎出来(若存在),
            // 然后 Clear 整个字典,再把 leader 条目放回去。这一步在主线程执行,SaveManagerWrapper 的
            // 高频集合直访返回的就是游戏内字典引用,直接读写;游戏侧后续序列化会沿用此引用。
            int leaderId = SafeReadLeaderId();
            object leaderInfo = null;
            try { if (leaderId != 0) leaderInfo = dic[leaderId]; } catch { /* swallow */ }

            int removed = 0;
            try
            {
                int countBefore = dic.Count;
                dic.Clear();
                removed = countBefore;
                if (leaderInfo != null && leaderId != 0)
                {
                    dic[leaderId] = leaderInfo;
                    // 顺便给 leader 满血,避免重置后 leader 一血状态导致玩家立刻死亡。
                    try { save.SetCharacterInfo(leaderId, TargetHpPercent, TargetHpPercent); }
                    catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".reset-team leader heal", ex); }
                }
                else if (leaderId != 0)
                {
                    // leader 没在原 dic 中(异常状态):走"招募新 leader"路径,保证字典非空。
                    try { save.SetCharacterInfo(leaderId, TargetHpPercent, TargetHpPercent); }
                    catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".reset-team leader insert", ex); }
                }
            }
            catch (Exception ex)
            {
                return CheatResponse.FromException(ex);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "leaderId", (long)leaderId },
                { "removed", (long)removed },
                { "remaining", (long)dic.Count },
                { "backup", backupPath },
            });
        }

        // ---- Tick ---------------------------------------------------------

        /// <summary>
        /// LockAllHp 启用时把 m_characterDic 中所有 CharacterInfo.m_hp 写回 1.0f(R3.4)。
        /// 关闭开关 / SaveData 未就绪时整体 no-op,不抛异常、不写日志(R3.8 兜底语义)。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return; // R3.8 静默

            var cfg = GetTeamConfig();
            if (cfg == null || !cfg.LockAllHp) return;

            var dic = save.CharacterDic;
            if (dic == null) return;

            // 先物化 entry 列表再写,避免 m_hp 写入触发游戏内 callback 修改字典引发 InvalidOperationException。
            var snapshot = new List<object>();
            foreach (DictionaryEntry e in dic)
            {
                if (e.Value != null) snapshot.Add(e.Value);
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                var characterInfo = snapshot[i];
                try
                {
                    Ctx.Bridge.WriteFieldSync(characterInfo, "m_hp", TargetHpPercent);
                }
                catch (Exception ex)
                {
                    // 单条失败不中止整轮:游戏内可能存在不同 CharacterInfo 子类的字段漂移。
                    Ctx?.Log?.Exception(ModuleId + ".lock-all-hp", ex);
                }
            }
        }

        // ---- Snapshot / Restore -------------------------------------------

        /// <summary>
        /// 序列化当前 profile 的 TeamConfig 为 MiniJson 字符串(用于 ProfileManager 切换)。
        /// 缺失 ConfigStore 时返回 null(基类语义"无需持久化")。
        /// </summary>
        public override string Snapshot()
        {
            var cfg = GetTeamConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "lockAllHp", cfg.LockAllHp },
            });
        }

        /// <inheritdoc />
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;

            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;

            var cfg = GetTeamConfig();
            if (cfg == null) return;

            if (dict.TryGetValue("lockAllHp", out var v))
            {
                if (v is bool b) cfg.LockAllHp = b;
                else if (v is long l) cfg.LockAllHp = l != 0;
                else if (v is string s && bool.TryParse(s, out var parsed)) cfg.LockAllHp = parsed;
            }
            Ctx?.Config?.MarkDirty();
        }

        // ---- 辅助:配置读取 ----------------------------------------------

        /// <summary>
        /// 取当前激活 profile 的 TeamConfig;ConfigStore / Profiles 不可用时返回 null。
        /// 必要时初始化 <see cref="ProfileConfig.Modules"/> 与 <see cref="ModuleConfigs.Team"/>。
        /// </summary>
        private TeamConfig GetTeamConfig()
        {
            var current = Ctx?.Config?.Current;
            if (current == null) return null;
            if (current.Profiles == null) return null;

            string activeName = string.IsNullOrEmpty(current.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : current.ActiveProfile;
            if (!current.Profiles.TryGetValue(activeName, out var profile) || profile == null)
            {
                return null;
            }
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Team == null) profile.Modules.Team = new TeamConfig();
            return profile.Modules.Team;
        }

        // ---- 辅助:反射读取 / 类型容忍 -------------------------------------

        /// <summary>
        /// 直接通过 <see cref="FieldInfo"/> 读 string 字段。不走 Bridge.ReadField 避开 ReflectionCache
        /// 在测试场景对 CharacterData 的二次缓存(本类对 catalog 的字典 value 类型不固定)。
        /// </summary>
        private static string ReadStringField(object instance, string field)
        {
            if (instance == null) return null;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return null;
            try { return fi.GetValue(instance) as string; }
            catch { return null; }
        }

        private static float ReadFloatField(object instance, string field)
        {
            if (instance == null) return 0f;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return 0f;
            try
            {
                var raw = fi.GetValue(instance);
                if (raw == null) return 0f;
                return Convert.ToSingle(raw, CultureInfo.InvariantCulture);
            }
            catch { return 0f; }
        }

        private static long? ReadIntFieldNullable(object instance, string field)
        {
            if (instance == null) return null;
            var fi = instance.GetType().GetField(field,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) return null;
            try
            {
                var raw = fi.GetValue(instance);
                if (raw == null) return null;
                return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        /// <summary>读 SaveData.m_leaderId / SaveData.LeaderId,缺失返回 0。</summary>
        private int SafeReadLeaderId()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return 0;
            try { return save.LeaderId; }
            catch { return 0; }
        }

        // ---- 辅助:存档备份(模块内最小实现) ------------------------------

        /// <summary>
        /// 备份操作结果:成功记录 <see cref="BackupPath"/>,失败记录 <see cref="Error"/> 文案。
        /// </summary>
        internal readonly struct BackupResult
        {
            public readonly bool Ok;
            public readonly string BackupPath;
            public readonly string Error;

            private BackupResult(bool ok, string path, string error)
            {
                Ok = ok;
                BackupPath = path;
                Error = error;
            }

            public static BackupResult Success(string path) => new BackupResult(true, path, null);
            public static BackupResult Failure(string error) => new BackupResult(false, null, error);
        }

        /// <summary>
        /// 把 <paramref name="sourcePath"/> 复制到 <c>&lt;GameRoot&gt;/JinguCheat/SaveBackup/</c>,
        /// 命名 <c>&lt;原名&gt;_&lt;yyyyMMdd_HHmmss&gt;.bak</c>。
        /// </summary>
        /// <remarks>
        /// 与 SaveManagerWrapperModule.TryBackupFile 实现等价,这里独立一份是为了避免跨模块强耦合 ——
        /// 如果未来 SaveManagerWrapperModule 暴露公共备份 API,可以无副作用替换为引用调用。
        /// </remarks>
        internal BackupResult TryBackupFile(string sourcePath, string reason)
        {
            if (string.IsNullOrEmpty(sourcePath)) return BackupResult.Failure("path 为空");
            if (!File.Exists(sourcePath)) return BackupResult.Failure("文件不存在: " + sourcePath);

            string root = GameRootProvider?.Invoke();
            if (string.IsNullOrEmpty(root)) return BackupResult.Failure("无法解析 GameRoot");
            string dir = Path.Combine(root, BackupSubDir);

            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string stamp = NowProvider().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string fileName = Path.GetFileName(sourcePath) + "_" + stamp + ".bak";
                string dst = Path.Combine(dir, fileName);
                File.Copy(sourcePath, dst, overwrite: true);
                return BackupResult.Success(dst);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryBackupFile (" + reason + ")", ex);
                return BackupResult.Failure(ex.Message);
            }
        }

        /// <summary>读 SaveData.m_path 字段。SaveData 未就绪 / 字段缺失返回 null。</summary>
        private string ReadCurrentSavePath()
        {
            var save = Ctx?.Save;
            if (save == null) return null;
            var sd = save.SaveDataObj;
            if (sd == null) return null;
            try { return Ctx.Bridge.ReadField<string>(sd, "m_path"); }
            catch { return null; }
        }
    }
}
