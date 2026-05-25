/* ============================================================
 * cheat-ipc.js — Web UI 端 IPC 客户端
 *
 * 职责：封装 CefSharp 注册的 native 对象 `cheatBridge`，向上层
 * panel 代码提供：
 *   1) call(moduleName, op, args)        请求 / 响应配对（Promise）
 *   2) on(topic, handler) / off(...)     事件订阅 dispatcher（含 '*' 通配）
 *   3) CheatIpc.create() 静态工厂        await BindObjectAsync 后启动 60Hz 轮询
 *   4) requestBatchCancel() / dispose()  便捷方法
 *
 * 设计要点（详见 design.md §9.3 / §9.4）：
 *   - cheatBridge.sendRequest 同步返回 "OK" / 错误码字符串，
 *     非 "OK" 立即 reject，避免占用 pendingCalls；错误对象统一
 *     携带 code='send-failed' + detail=<原始返回值>，让 UI 既能按
 *     大类 switch，又能拿到具体短码（"ring-full" / "no-mmf:..."）。
 *   - 响应帧 body JSON 里被 CheatBridge.cs 注入了顶层 correlationId
 *     字段（C# 侧从 16 字节 frame header 解出），JS 侧据此查
 *     pendingCalls 并 resolve / reject。响应结构：
 *       { correlationId, ok: true,  data: ... }
 *       { correlationId, ok: false, error: { code, message } }
 *   - 事件帧 body 是 { topic, payload }（CheatEventStream 输出格式）。
 *     额外提供 '*' 通配订阅，handler 收到 { topic, payload } 完整对象，
 *     主要给调试用。
 *   - 共享段标志位 1Hz 轮询 → 派发到内置 topic：
 *       __flags__         每次都广播原始 flags 对象
 *       __bridge-state__  available 翻转时广播 { from, to, lastError }
 *       __emergency__     emergency 由 false→true 时广播 { lastError }
 *   - cheatBridge 不存在（裸浏览器调试）时整体降级：所有 call() 直接
 *     reject('no-mmf:no-cef')，subscribe(__flags__) 也会收到
 *     { available: false } 让 UI 显示等待态，前端开发不阻塞。
 *
 * 不依赖任何第三方库；ES6 class + Promise + Map/Set，
 * CefSharp 内置 Chromium 完全支持。
 * ============================================================ */
(function () {
  'use strict';

  // ---------- 错误码 ----------
  // 与 design.md §9.5 / CheatResponse.Error 在 C# 侧统一约定的短码集合。
  // 服务端响应错误时直接透传到 err.code；客户端本地错误（发送失败 / 超时
  // / 桥不可用）则在 send-failed / timeout / no-mmf 三个大类下，把原始
  // 短码塞进 err.detail，UI 既能按大类 switch，也能精确分类。
  const ErrorCodes = Object.freeze({
    MODULE_NOT_FOUND:    'MODULE_NOT_FOUND',
    OP_NOT_FOUND:        'OP_NOT_FOUND',
    BAD_REQUEST:         'BAD_REQUEST',
    REFLECTION_MISSING:  'REFLECTION_MISSING',
    UNSUPPORTED_TYPE:    'UNSUPPORTED_TYPE',
    BUSY:                'BUSY',
    SESSION_FORBIDDEN:   'SESSION_FORBIDDEN',
    EMERGENCY_DISABLED:  'EMERGENCY_DISABLED',
    WINDOW_NOT_FOUND:    'WINDOW_NOT_FOUND',
    COMBAT_FORBIDDEN:    'COMBAT_FORBIDDEN',
    NO_MMF:              'no-mmf',
    RING_FULL:           'ring-full',
    SEND_FAILED:         'send-failed',
    TIMEOUT:             'timeout',
  });

  /**
   * IPC 调用失败时抛出的异常。携带短错误码 (code) 与人类可读 message，
   * 客户端本地错误另带 detail 透传原始返回值。
   */
  class CheatError extends Error {
    constructor(code, message, detail) {
      super(message || code || 'CheatError');
      this.name = 'CheatError';
      this.code = code || 'UNKNOWN';
      if (detail !== undefined) this.detail = detail;
    }
  }

  // ---------- 内部常量 ----------
  const POLL_INTERVAL_MS = 16;       // 60Hz 主轮询（response + event ring），与 CefSharp WindowlessFrameRate 对齐
  const FLAGS_INTERVAL_MS = 1000;    // 1Hz 共享标志位轮询
  const DEFAULT_TIMEOUT_MS = 5000;   // call() 默认 5s 超时
  const MAX_FRAMES_PER_PUMP = 64;    // 每 tick 单 ring 最多 drain 多少帧
  const FLAGS_TOPIC = '__flags__';
  const BRIDGE_STATE_TOPIC = '__bridge-state__';
  const EMERGENCY_TOPIC = '__emergency__';
  const WILDCARD_TOPIC = '*';

  /**
   * 把 cheatBridge.sendRequest 同步返回的字符串映射为 CheatError。
   * "OK"            → null（成功）
   * "no-mmf:..."   → CheatError(code='no-mmf', detail=<原始返回值>)
   * "ring-full..." → CheatError(code='ring-full', detail=<原始返回值>)
   * 其他            → CheatError(code='send-failed', detail=<原始返回值>)
   *
   * 之所以统一用 send-failed 大类：UI 在 catch 阶段先 switch err.code
   * 处理 send-failed/timeout/no-mmf 等本地异常，再按 detail 决定是否
   * 弹"环 ring 满"/"游戏未启动"/"参数错误"等具体提示。
   */
  function mapSendError(reply) {
    if (!reply || reply === 'OK') return null;
    if (typeof reply === 'string') {
      if (reply.indexOf('no-mmf') === 0) {
        return new CheatError(ErrorCodes.NO_MMF, 'Cheat IPC shared segment is not available', reply);
      }
      if (reply.indexOf('ring-full') === 0) {
        return new CheatError(ErrorCodes.RING_FULL, 'Cheat IPC request ring is full', reply);
      }
    }
    return new CheatError(ErrorCodes.SEND_FAILED, 'sendRequest failed: ' + reply, reply);
  }

  /**
   * CheatIpc — 封装 cheatBridge 的客户端类。挂在 window.CheatIpc 上。
   *
   * 推荐用法：
   *   const ipc = await CheatIpc.create();
   *   ipc.on('toast', payload => ...);
   *   const data = await ipc.call('player', 'set-hp', { value: 9999 });
   *
   * 同一进程通常只需要一个实例，多实例彼此独立轮询。
   */
  class CheatIpc {
    constructor() {
      // CefSharp 把 C# 对象绑到 window.cheatBridge。在 ChromiumWebBrowser 启动时，
      // bridge 可能尚未注入，需要在 start() 里 await BindObjectAsync。
      // 在普通浏览器（无 CefSharp）打开 HTML 调试时，bridge 永远是 undefined，
      // 此时整体降级为 no-mmf:no-cef，UI 仍能正常渲染。
      this._bridge = null;
      this._available = false;

      // 请求 / 响应配对。correlationId 用 uint32 范围内自增，循环复用；
      // 同一时刻 pendingCalls 容量受 ring buffer 实际容量限制，远小于 2^32。
      this._nextCorrelationId = 1;
      this._pendingCalls = new Map();          // correlationId -> { resolve, reject, timeoutId }

      // 事件订阅表。每个 topic 一个 Set，分发时遍历；'*' 订阅者收到完整 { topic, payload }。
      this._subscribers = new Map();           // topic -> Set<handler>

      // 轮询定时器句柄
      this._pollTimer = null;
      this._flagsTimer = null;
      this._lastFlags = null;                  // 上次 flags 对象，用于检测翻转

      // 启动状态保护：start() 多次调用幂等。
      this._starting = null;
      this._started = false;
    }

    /**
     * 静态工厂：等待 CefSharp.BindObjectAsync('cheatBridge') 完成后返回实例。
     * 不在 CefSharp 环境时返回的实例进入降级模式，所有 call() 直接 reject
     * 'no-mmf:no-cef'，但 on() / __flags__ 仍正常工作。
     */
    static async create() {
      const ipc = new CheatIpc();
      await ipc.start();
      return ipc;
    }

    /**
     * 启动轮询。await BindObjectAsync 解析 CefSharp 注入的 cheatBridge，
     * 然后定时 drain response / event ring。
     *
     * 多次调用 start() 复用同一 Promise；start() 期间 stop() 被调用会让 Promise
     * 解析后立即清理资源（保证不留 leak 的 setInterval）。
     */
    start() {
      if (this._started) return Promise.resolve();
      if (this._starting) return this._starting;

      this._starting = (async () => {
        await this._bindBridge();
        if (this._started) return;             // 启动期间被 stop() 撤销
        this._started = true;

        // 主轮询：response + event ring 都在同一 tick drain，避免响应排到事件之后。
        this._pollTimer = setInterval(() => this._pump(), POLL_INTERVAL_MS);
        // 共享标志位单独轮询：1Hz，状态翻转时广播 __bridge-state__/__emergency__。
        this._flagsTimer = setInterval(() => this._pollFlags(), FLAGS_INTERVAL_MS);
        // 立刻发一次 flags，让 UI 拿到初始可用性。
        this._pollFlags();
      })();

      return this._starting;
    }

    /** 停止所有轮询，清理 pendingCalls（全部 reject 为 no-mmf）。允许之后再 start()。 */
    stop() {
      this._started = false;
      this._starting = null;
      if (this._pollTimer)  { clearInterval(this._pollTimer);  this._pollTimer = null; }
      if (this._flagsTimer) { clearInterval(this._flagsTimer); this._flagsTimer = null; }

      // 把所有在途调用 reject 掉，避免 UI 卡 Promise。
      const stopErr = new CheatError(ErrorCodes.NO_MMF, 'CheatIpc disposed', 'no-mmf:disposed');
      this._pendingCalls.forEach(p => {
        if (p.timeoutId) clearTimeout(p.timeoutId);
        try { p.reject(stopErr); } catch (_) {}
      });
      this._pendingCalls.clear();
      this._lastFlags = null;
    }

    /** dispose 是 stop 的别名，与 design.md §13.1 用语一致。 */
    dispose() { this.stop(); }

    /**
     * 发起一次请求 → 等响应。
     *
     * @param {string} moduleName 目标模块 Id（与 ICheatModule.Id 一致）
     * @param {string} op         模块操作名
     * @param {object} [args]     参数对象，会 JSON.stringify。可加 _timeout: ms 覆盖默认 5s 超时
     * @returns {Promise<*>}      resolve = response.data；reject = CheatError
     */
    call(moduleName, op, args) {
      args = args || {};
      const timeoutMs = (typeof args._timeout === 'number' && args._timeout > 0)
        ? args._timeout
        : DEFAULT_TIMEOUT_MS;

      // 只拦截 CefSharp 对象本身缺失的情况。MMF 可用性不能在前端用旧 flags
      // 一票否决；sendRequest 内部会主动 TryEnsureOpen，避免"刚恢复但 UI 仍提示
      // Bridge 不可用"的尴尬死锁。
      if (!this._bridge) {
        return Promise.reject(new CheatError(
          ErrorCodes.NO_MMF,
          'cheatBridge not available',
          'no-mmf:no-cef'
        ));
      }

      // _timeout 不参与帧体序列化，剥掉再发。剥的是浅拷贝，不污染调用方对象。
      let argsForFrame = args;
      if ('_timeout' in args) {
        argsForFrame = Object.assign({}, args);
        delete argsForFrame._timeout;
      }

      let argsJson;
      try {
        argsJson = JSON.stringify(argsForFrame);
      } catch (e) {
        return Promise.reject(new CheatError(
          ErrorCodes.BAD_REQUEST, 'args not JSON-serializable: ' + e.message
        ));
      }

      const correlationId = this._allocCorrelationId();

      return new Promise((resolve, reject) => {
        // 注册超时定时器：超时后自动从 pendingCalls 移除并 reject Error('timeout')。
        const timeoutId = setTimeout(() => {
          if (this._pendingCalls.delete(correlationId)) {
            reject(new CheatError(
              ErrorCodes.TIMEOUT,
              'request timeout after ' + timeoutMs + 'ms (' + moduleName + '.' + op + ')'
            ));
          }
        }, timeoutMs);

        this._pendingCalls.set(correlationId, { resolve, reject, timeoutId });

        // sendRequest 在 CefSharp 内部仍是 Promise（即使 isAsync:false 的同步方法），
        // 统一 Promise.resolve 兼容两端。
        Promise.resolve()
          .then(() => this._bridge.sendRequest(moduleName, op, argsJson, correlationId))
          .then(reply => {
            const sendErr = mapSendError(reply);
            if (sendErr) {
              if (sendErr.code === ErrorCodes.NO_MMF) {
                this._markBridgeUnavailable(sendErr.detail || sendErr.message || 'no-mmf');
              }
              // 写 ring 失败：立刻清理 pending，避免空跑超时。
              const p = this._pendingCalls.get(correlationId);
              if (p) {
                clearTimeout(p.timeoutId);
                this._pendingCalls.delete(correlationId);
              }
              reject(sendErr);
            } else {
              this._markBridgeAvailable();
            }
            // sendReply === "OK"：等响应，后面在 _drainResponses 里 resolve。
          })
          .catch(err => {
            this._markBridgeUnavailable('send-failed:exception');
            // CefSharp 通信异常（极少见）：清理 pending。
            const p = this._pendingCalls.get(correlationId);
            if (p) {
              clearTimeout(p.timeoutId);
              this._pendingCalls.delete(correlationId);
            }
            reject(new CheatError(
              ErrorCodes.SEND_FAILED,
              'sendRequest threw: ' + (err && err.message ? err.message : String(err)),
              'send-failed:exception'
            ));
          });
      });
    }

    /**
     * 订阅事件。
     *
     * @param {string} topic 事件 topic（CheatEventStream.Topic* 常量之一，
     *                       内置 __flags__ / __bridge-state__ / __emergency__，
     *                       或 '*' 订阅所有事件流）
     * @param {function} handler 接收 payload；'*' 订阅者收到 { topic, payload }
     * @returns {function():void} 取消订阅函数
     */
    on(topic, handler) {
      if (typeof topic !== 'string' || !topic) throw new TypeError('topic must be non-empty string');
      if (typeof handler !== 'function') throw new TypeError('handler must be function');

      let set = this._subscribers.get(topic);
      if (!set) {
        set = new Set();
        this._subscribers.set(topic, set);
      }
      set.add(handler);

      return () => this.off(topic, handler);
    }

    /** 取消订阅。handler 不存在时静默忽略。 */
    off(topic, handler) {
      const set = this._subscribers.get(topic);
      if (!set) return;
      set.delete(handler);
      if (set.size === 0) this._subscribers.delete(topic);
    }

    /** subscribe 是 on 的别名，保留旧调用兼容。 */
    subscribe(topic, handler) { return this.on(topic, handler); }

    /**
     * 请求批量操作取消（design.md §11 R24.4）。返回 Promise 立即解析为
     * true (写入成功) / false (no-mmf)，不参与 correlationId 配对，
     * 因为这是直接写共享段的标志位，不走 ring。
     */
    async requestBatchCancel() {
      if (!this._bridge) return false;
      const reply = await this._bridge.requestBatchCancel();
      if (reply === 'OK') {
        this._markBridgeAvailable();
        return true;
      }
      this._markBridgeUnavailable(reply || 'no-mmf');
      return false;
    }

    /** 当前共享标志位是否标记 bridge available。供 UI 直接读。 */
    get available() { return this._available; }

    // ===== 私有 =====

    /** sendRequest 成功说明 MMF 已经连上，立即修正前端状态，不等下一秒 flags。 */
    _markBridgeAvailable() {
      if (this._available) return;

      const prev = this._lastFlags;
      const flags = Object.assign(
        {
          available: true,
          emergency: false,
          batchInProgress: false,
          batchPercent: 0,
          lastError: ''
        },
        prev || {},
        { available: true, lastError: '' }
      );

      this._available = true;
      this._lastFlags = flags;
      this._dispatch(FLAGS_TOPIC, flags);
      this._dispatch(BRIDGE_STATE_TOPIC, {
        from: prev ? !!prev.available : false,
        to: true,
        lastError: ''
      });
    }

    /** 发送路径发现 MMF 丢失时立即同步状态，避免 UI 继续显示已连接。 */
    _markBridgeUnavailable(lastError) {
      if (!this._available && this._lastFlags && this._lastFlags.available === false) return;

      const prev = this._lastFlags;
      const flags = Object.assign(
        {
          available: false,
          emergency: false,
          batchInProgress: false,
          batchPercent: 0,
          lastError: lastError || ''
        },
        prev || {},
        { available: false, lastError: lastError || '' }
      );

      this._available = false;
      this._lastFlags = flags;
      this._dispatch(FLAGS_TOPIC, flags);
      this._dispatch(BRIDGE_STATE_TOPIC, {
        from: prev ? !!prev.available : true,
        to: false,
        lastError: lastError || ''
      });
    }

    /**
     * 分配 correlationId。0 留给事件帧（design.md §9.3），用户调用从 1 开始。
     * 撞上现有 pending 的极少见情况下（理论上需要 2^32 个并发请求）跳过。
     */
    _allocCorrelationId() {
      // eslint-disable-next-line no-constant-condition
      while (true) {
        let id = this._nextCorrelationId;
        // uint32 范围内循环；越过 0xFFFFFFFF 后回到 1（0 保留给事件）。
        this._nextCorrelationId = (id + 1) >>> 0;
        if (this._nextCorrelationId === 0) this._nextCorrelationId = 1;
        if (id !== 0 && !this._pendingCalls.has(id)) return id;
      }
    }

    /** 解析 CefSharp 注入的 cheatBridge。失败 → _available = false，整体降级。 */
    async _bindBridge() {
      try {
        if (typeof window.CefSharp !== 'undefined' &&
            typeof window.CefSharp.BindObjectAsync === 'function') {
          await window.CefSharp.BindObjectAsync('cheatBridge');
        }
      } catch (_) {
        // BindObjectAsync 在某些 CefSharp 版本上 bridge 已经预绑定时会 throw，
        // 此时 window.cheatBridge 通常仍可用，继续往下查。
      }

      if (typeof window.cheatBridge !== 'undefined' && window.cheatBridge !== null) {
        this._bridge = window.cheatBridge;
        // 这里仅代表 CefSharp 对象已绑定，不代表游戏侧 CheatControl MMF 已创建。
        // 真正可用性由 getSharedFlags 或 sendRequest 成功来确认。
        this._available = false;
      } else {
        this._bridge = null;
        this._available = false;
      }
    }

    /** 主轮询 tick：drain 响应 ring + 事件 ring。 */
    async _pump() {
      if (!this._bridge) return;
      try {
        await this._drainResponses();
        await this._drainEvents();
      } catch (e) {
        // 极少触发：CefSharp 通信异常。在 console 留痕，避免循环里抛断 setInterval。
        // eslint-disable-next-line no-console
        console.warn('[CheatIpc] pump error:', e);
      }
    }

    /**
     * 反复调 pollResponse 直到返回空串。
     *
     * 帧 JSON 形如：
     *   { "correlationId": 42, "ok": true,  "data": ... }
     *   { "correlationId": 42, "ok": false, "error": { "code": "...", "message": "..." } }
     */
    async _drainResponses() {
      for (let i = 0; i < MAX_FRAMES_PER_PUMP; i++) {
        const json = await this._bridge.pollResponse();
        if (!json) return;
        let frame;
        try { frame = JSON.parse(json); }
        catch (e) {
          // eslint-disable-next-line no-console
          console.warn('[CheatIpc] response JSON parse failed:', e && e.message);
          continue;
        }

        const cid = frame.correlationId;
        if (typeof cid !== 'number') continue;

        const pending = this._pendingCalls.get(cid);
        if (!pending) continue; // 可能已超时被回收
        clearTimeout(pending.timeoutId);
        this._pendingCalls.delete(cid);

        if (frame.ok === true) {
          pending.resolve(frame.data);
        } else {
          const err = frame.error || {};
          pending.reject(new CheatError(
            err.code || 'UNKNOWN',
            err.message || ''
          ));
        }
      }
    }

    /**
     * 反复调 pollEvent 直到返回空串。
     *
     * 帧 JSON 形如：{ "topic": "session-changed", "payload": { ... } }
     * payload 直接交给订阅者；'*' 订阅者收到 { topic, payload } 完整对象。
     * topic 未订阅则丢弃（不报错，符合事件流"软丢失"语义）。
     */
    async _drainEvents() {
      for (let i = 0; i < MAX_FRAMES_PER_PUMP; i++) {
        const json = await this._bridge.pollEvent();
        if (!json) return;
        let frame;
        try { frame = JSON.parse(json); }
        catch (e) {
          // eslint-disable-next-line no-console
          console.warn('[CheatIpc] event JSON parse failed:', e && e.message);
          continue;
        }

        const topic = frame.topic;
        if (typeof topic !== 'string' || !topic) continue;
        this._dispatch(topic, frame.payload, frame);
      }
    }

    /**
     * 共享标志位轮询。
     * 每次都广播 __flags__；available 翻转时额外广播 __bridge-state__；
     * emergency 由 false→true 时额外广播 __emergency__（让 UI 一键归零）。
     */
    async _pollFlags() {
      let flags;

      if (!this._bridge) {
        flags = { available: false, emergency: false, batchInProgress: false, batchPercent: 0, lastError: 'no-cef' };
      } else {
        let json;
        try {
          json = await this._bridge.getSharedFlags();
        } catch (e) {
          // eslint-disable-next-line no-console
          console.warn('[CheatIpc] getSharedFlags error:', e);
          return;
        }
        if (!json) return;
        try { flags = JSON.parse(json); }
        catch (e) {
          // eslint-disable-next-line no-console
          console.warn('[CheatIpc] flags JSON parse failed:', e && e.message);
          return;
        }
        if (!flags || typeof flags !== 'object') return;
      }

      // 同步 _available 字段供 ipc.available 读取。
      const prev = this._lastFlags;
      const wasAvailable = prev ? !!prev.available : null;
      const wasEmergency = prev ? !!prev.emergency : false;
      const nowAvailable = !!flags.available;
      const nowEmergency = !!flags.emergency;

      this._available = nowAvailable;
      this._lastFlags = flags;

      // 1) 始终派发 __flags__，让进度条等组件吃到 batchPercent。
      this._dispatch(FLAGS_TOPIC, flags);

      // 2) available 翻转：第一次拿到也广播一次（prev=null），后续仅状态变更广播。
      if (prev === null || wasAvailable !== nowAvailable) {
        this._dispatch(BRIDGE_STATE_TOPIC, {
          from: wasAvailable,
          to: nowAvailable,
          lastError: flags.lastError || ''
        });
      }

      // 3) emergency 边沿触发（只在 false→true 那一刻派发，避免重复归零）。
      if (!wasEmergency && nowEmergency) {
        this._dispatch(EMERGENCY_TOPIC, { lastError: flags.lastError || '' });
      }
    }

    /**
     * 把 (topic, payload) 派发给所有订阅者。任一 handler throw 不影响其他人。
     * '*' 订阅者收到 fullEvent（含 topic / payload），仅事件流 drain 时传入；
     * __flags__ 等内部 topic 不广播给 '*'，避免高频泛滥。
     */
    _dispatch(topic, payload, fullEvent) {
      const set = this._subscribers.get(topic);
      if (set && set.size > 0) {
        // 拷贝一份再遍历，避免 handler 在内部 unsubscribe 时改动 Set 触发 iterator 异常。
        const handlers = Array.from(set);
        for (let i = 0; i < handlers.length; i++) {
          try { handlers[i](payload); }
          catch (e) {
            // eslint-disable-next-line no-console
            console.error('[CheatIpc] subscriber error topic=' + topic, e);
          }
        }
      }
      // 仅外部事件流（fullEvent 非 undefined）才广播给 '*' 订阅者。
      if (fullEvent !== undefined) {
        const wild = this._subscribers.get(WILDCARD_TOPIC);
        if (wild && wild.size > 0) {
          const handlers = Array.from(wild);
          for (let i = 0; i < handlers.length; i++) {
            try { handlers[i](fullEvent); }
            catch (e) {
              // eslint-disable-next-line no-console
              console.error('[CheatIpc] wildcard subscriber error topic=' + topic, e);
            }
          }
        }
      }
    }
  }

  // 暴露错误码常量与异常类作为 class 静态属性，方便 `CheatIpc.ErrorCodes.NO_MMF` 这种用法。
  CheatIpc.ErrorCodes = ErrorCodes;
  CheatIpc.CheatError = CheatError;

  // 挂到 window（必须先于 Overlay.js 加载）
  window.CheatIpc = CheatIpc;
  window.CheatError = CheatError;
})();
