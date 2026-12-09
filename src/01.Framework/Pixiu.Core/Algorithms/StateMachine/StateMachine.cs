using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Pixiu.Algorithms.StateMachine;

/// <summary>
/// 状态生命周期回调委托（进入状态 <c>OnEnter</c> / 离开状态 <c>OnExit</c>），使用 <see langword="ref"/> 传递上下文以避免值类型装箱。
/// </summary>
/// <typeparam name="TContext">业务上下文类型（支持结构体或引用类型，如 ECS 组件上下文、怪物对象或 Orleans Grain 状态）。</typeparam>
public delegate void StateAction<TContext>(ref TContext context);

/// <summary>
/// 状态帧更新回调委托（<c>OnUpdate</c>），随仿真 Tick 驱动状态内部逻辑。
/// </summary>
/// <typeparam name="TContext">业务上下文类型。</typeparam>
/// <param name="context">当前业务上下文引用。</param>
/// <param name="deltaSeconds">本帧经过的时间间隔（秒）。</param>
public delegate void StateUpdateAction<TContext>(ref TContext context, float deltaSeconds);

/// <summary>
/// 状态转移条件守卫委托（返回 <see langword="true"/> 时允许执行该转移）。
/// </summary>
/// <typeparam name="TContext">业务上下文类型。</typeparam>
public delegate bool TransitionGuard<TContext>(ref TContext context);

/// <summary>
/// 状态切换事件观察者委托，可用于调试日志、技能埋点或网络状态同步广播。
/// </summary>
public delegate void TransitionObserver<TState, TEvent, TContext>(
    ref TContext context,
    TState fromState,
    TState toState,
    TEvent triggerEvent,
    bool hasEvent)
    where TState : unmanaged, Enum
    where TEvent : unmanaged, Enum;

/// <summary>
/// 状态机实例的轻量序列化快照（用于 Orleans Grain 持久化、断线恢复或战斗回放断点还原）。
/// </summary>
/// <typeparam name="TState">状态枚举类型。</typeparam>
/// <param name="CurrentState">当前所处状态。</param>
/// <param name="PreviousState">上一个所处状态。</param>
/// <param name="StateElapsedSeconds">当前状态已持续停留的累计时长（秒）。</param>
/// <param name="TransitionCount">自启动以来的累计状态切换次数。</param>
public readonly record struct FsmSnapshot<TState>(
    TState CurrentState,
    TState PreviousState,
    float StateElapsedSeconds,
    int TransitionCount)
    where TState : unmanaged, Enum;

internal static class EnumFastConvert
{
    /// <summary>
    /// 零装箱、100% NativeAOT 兼容地将任意底层整数宽度的枚举值转换为 <see cref="int"/>。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32<TEnum>(TEnum value) where TEnum : unmanaged, Enum
    {
        var size = Unsafe.SizeOf<TEnum>();
        if (size == 1) return Unsafe.As<TEnum, byte>(ref value);
        if (size == 2) return Unsafe.As<TEnum, ushort>(ref value);
        if (size == 4) return Unsafe.As<TEnum, int>(ref value);
        return (int)Unsafe.As<TEnum, long>(ref value);
    }
}

/// <summary>
/// 不可变、线程安全共享的有限状态机 / 层次状态机（FSM / HFSM）定义表（Flyweight 享元模式，100% NativeAOT 零反射）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>全服上万只同类型怪物、NPC 或副本场景共享同一份 <see cref="FsmDefinition{TState, TEvent, TContext}"/>，极大降低内存与 GC 压力。</item>
///   <item>对常见稠密枚举值（<c>0..255</c>）自动启用纯数组 <c>O(1)</c> 直接下标查表，稀疏大枚举自动回落至 <see cref="FrozenDictionary{TKey, TValue}"/>。</item>
///   <item>原生支持层次状态机（HFSM）：子状态未处理的事件自动沿父链向上冒泡，切换状态时自动计算最近公共祖先（LCA）并按严格顺序执行退出与进入回调。</item>
/// </list>
/// </remarks>
/// <typeparam name="TState">状态枚举类型。</typeparam>
/// <typeparam name="TEvent">触发事件枚举类型。</typeparam>
/// <typeparam name="TContext">业务上下文类型（结构体或类均可）。</typeparam>
public sealed class FsmDefinition<TState, TEvent, TContext>
    where TState : unmanaged, Enum
    where TEvent : unmanaged, Enum
{
    internal readonly struct TransitionRule(int targetStateIndex, TransitionGuard<TContext>? guard, bool allowSelf)
    {
        public readonly int TargetStateIndex = targetStateIndex;
        public readonly TransitionGuard<TContext>? Guard = guard;
        public readonly bool AllowSelf = allowSelf;
    }

    internal sealed class StateDescriptor
    {
        public TState State;
        public int Index;
        public int ParentIndex = -1;
        public int[] AncestorsFromRoot = [];
        public StateAction<TContext>? OnEnter;
        public StateUpdateAction<TContext>? OnUpdate;
        public StateAction<TContext>? OnExit;
        public TransitionRule[]?[] TransitionsByEvent = [];
    }

    private const int FastLookupLimit = 256;

    internal readonly StateDescriptor[] States;
    internal readonly TransitionRule[]?[] AnyTransitionsByEvent;
    internal readonly int InitialStateIndex;
    internal readonly TransitionObserver<TState, TEvent, TContext>? GlobalObserver;

    private readonly int[]? _fastStateMap;
    private readonly FrozenDictionary<int, int>? _sparseStateMap;
    private readonly int[]? _fastEventMap;
    private readonly FrozenDictionary<int, int>? _sparseEventMap;

    /// <summary>状态机默认初始状态。</summary>
    public TState InitialState => States[InitialStateIndex].State;

    /// <summary>已编译的状态总数。</summary>
    public int StateCount => States.Length;

    /// <summary>已编译的触发事件总数。</summary>
    public int EventCount => AnyTransitionsByEvent.Length;

    internal FsmDefinition(
        StateDescriptor[] states,
        TransitionRule[]?[] anyTransitionsByEvent,
        int initialStateIndex,
        Dictionary<int, int> stateMap,
        Dictionary<int, int> eventMap,
        TransitionObserver<TState, TEvent, TContext>? globalObserver)
    {
        States = states;
        AnyTransitionsByEvent = anyTransitionsByEvent;
        InitialStateIndex = initialStateIndex;
        GlobalObserver = globalObserver;

        BuildIndexLookup(stateMap, out _fastStateMap, out _sparseStateMap);
        BuildIndexLookup(eventMap, out _fastEventMap, out _sparseEventMap);
    }

    /// <summary>
    /// 基于当前共享定义表创建一个极轻量的独立状态机实例（尚未自动执行初始状态 <c>OnEnter</c>，首次使用前可调用 <see cref="FsmInstance{TState, TEvent, TContext}.Start"/>）。
    /// </summary>
    public FsmInstance<TState, TEvent, TContext> CreateInstance() => new(this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ResolveStateIndex(TState state)
    {
        var raw = EnumFastConvert.ToInt32(state);
        var fast = _fastStateMap;
        if (fast is not null)
        {
            return (uint)raw < (uint)fast.Length ? fast[raw] : -1;
        }

        return _sparseStateMap!.TryGetValue(raw, out var idx) ? idx : -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ResolveEventIndex(TEvent evt)
    {
        var raw = EnumFastConvert.ToInt32(evt);
        var fast = _fastEventMap;
        if (fast is not null)
        {
            return (uint)raw < (uint)fast.Length ? fast[raw] : -1;
        }

        return _sparseEventMap!.TryGetValue(raw, out var idx) ? idx : -1;
    }

    private static void BuildIndexLookup(
        Dictionary<int, int> map,
        out int[]? fastArray,
        out FrozenDictionary<int, int>? sparseDict)
    {
        if (map.Count == 0)
        {
            fastArray = [];
            sparseDict = null;
            return;
        }

        var min = int.MaxValue;
        var max = int.MinValue;
        foreach (var k in map.Keys)
        {
            if (k < min) min = k;
            if (k > max) max = k;
        }

        if (min >= 0 && max < FastLookupLimit)
        {
            var arr = new int[max + 1];
            Array.Fill(arr, -1);
            foreach (var (k, v) in map)
            {
                arr[k] = v;
            }
            fastArray = arr;
            sparseDict = null;
        }
        else
        {
            fastArray = null;
            sparseDict = map.ToFrozenDictionary();
        }
    }
}

/// <summary>
/// 链式状态机定义构建器，用于在初始化阶段声明状态、层次父子关系、生命周期回调与事件转移规则。
/// </summary>
/// <typeparam name="TState">状态枚举类型。</typeparam>
/// <typeparam name="TEvent">触发事件枚举类型。</typeparam>
/// <typeparam name="TContext">业务上下文类型。</typeparam>
public sealed class FsmBuilder<TState, TEvent, TContext>
    where TState : unmanaged, Enum
    where TEvent : unmanaged, Enum
{
    internal sealed class MutableState
    {
        public TState State;
        public bool HasParent;
        public TState ParentState;
        public StateAction<TContext>? OnEnter;
        public StateUpdateAction<TContext>? OnUpdate;
        public StateAction<TContext>? OnExit;
        public readonly List<(TEvent Evt, TState Target, TransitionGuard<TContext>? Guard)> Transitions = [];
    }

    private readonly Dictionary<int, MutableState> _states = new();
    private readonly List<(TEvent Evt, TState Target, TransitionGuard<TContext>? Guard, bool AllowSelf)> _anyTransitions = [];
    private TransitionObserver<TState, TEvent, TContext>? _globalObserver;

    /// <summary>
    /// 获取或创建指定状态的流式配置句柄。
    /// </summary>
    public StateConfigurator State(TState state) => new(this, GetOrCreateState(state));

    /// <summary>
    /// 注册全局通配事件转移（任意状态未显式拦截该事件时生效，常用于 <c>Died -&gt; Dead</c> 或强制重置流程）。
    /// </summary>
    /// <param name="evt">触发事件。</param>
    /// <param name="target">目标状态。</param>
    /// <param name="guard">可选转移前置守卫条件。</param>
    /// <param name="allowSelfTransition">若当前已在 <paramref name="target"/> 状态，是否允许再次自转移（默认 <see langword="false"/> 防重复触发）。</param>
    public FsmBuilder<TState, TEvent, TContext> PermitAny(
        TEvent evt,
        TState target,
        TransitionGuard<TContext>? guard = null,
        bool allowSelfTransition = false)
    {
        GetOrCreateState(target);
        _anyTransitions.Add((evt, target, guard, allowSelfTransition));
        return this;
    }

    /// <summary>
    /// 注册全局状态切换观察者（如用于日志追踪、状态同步通知或单元测试审计）。
    /// </summary>
    public FsmBuilder<TState, TEvent, TContext> OnTransitioned(TransitionObserver<TState, TEvent, TContext> observer)
    {
        _globalObserver = observer;
        return this;
    }

    /// <summary>
    /// 校验层次父链无环并编译生成不可变共享 <see cref="FsmDefinition{TState, TEvent, TContext}"/>。
    /// </summary>
    /// <param name="initialState">状态机初始状态。</param>
    public FsmDefinition<TState, TEvent, TContext> Build(TState initialState)
    {
        GetOrCreateState(initialState);

        // 1. 分配稠密状态索引
        var stateMap = new Dictionary<int, int>(_states.Count);
        var descriptors = new FsmDefinition<TState, TEvent, TContext>.StateDescriptor[_states.Count];
        var sIdx = 0;
        foreach (var (rawKey, ms) in _states)
        {
            stateMap[rawKey] = sIdx;
            descriptors[sIdx] = new FsmDefinition<TState, TEvent, TContext>.StateDescriptor
            {
                State = ms.State,
                Index = sIdx,
                OnEnter = ms.OnEnter,
                OnUpdate = ms.OnUpdate,
                OnExit = ms.OnExit,
            };
            sIdx++;
        }

        // 2. 收集全部事件并分配稠密事件索引
        var eventMap = new Dictionary<int, int>();
        void RegisterEvent(TEvent e)
        {
            var raw = EnumFastConvert.ToInt32(e);
            if (!eventMap.ContainsKey(raw))
            {
                eventMap[raw] = eventMap.Count;
            }
        }

        foreach (var ms in _states.Values)
        {
            foreach (var (evt, _, _) in ms.Transitions) RegisterEvent(evt);
        }
        foreach (var (evt, _, _, _) in _anyTransitions) RegisterEvent(evt);

        var eventCount = eventMap.Count;

        // 3. 解析父状态链接并检测循环父链
        foreach (var (rawKey, ms) in _states)
        {
            var idx = stateMap[rawKey];
            if (ms.HasParent)
            {
                var parentRaw = EnumFastConvert.ToInt32(ms.ParentState);
                if (!stateMap.TryGetValue(parentRaw, out var pIdx))
                {
                    throw new InvalidOperationException($"Parent state '{ms.ParentState}' of '{ms.State}' is not registered.");
                }
                descriptors[idx].ParentIndex = pIdx;
            }
        }

        var chainBuf = new List<int>(8);
        for (var i = 0; i < descriptors.Length; i++)
        {
            chainBuf.Clear();
            var curr = i;
            var guardSteps = 0;
            while (curr >= 0)
            {
                if (++guardSteps > descriptors.Length)
                {
                    throw new InvalidOperationException($"Cyclic HFSM parent hierarchy detected involving state '{descriptors[i].State}'.");
                }
                chainBuf.Add(curr);
                curr = descriptors[curr].ParentIndex;
            }
            chainBuf.Reverse(); // 变为 [Root, ..., Parent, Self]
            descriptors[i].AncestorsFromRoot = chainBuf.ToArray();
        }

        // 4. 编译每个状态的 O(1) 事件转移表
        foreach (var (rawKey, ms) in _states)
        {
            var idx = stateMap[rawKey];
            var table = new FsmDefinition<TState, TEvent, TContext>.TransitionRule[]?[eventCount];
            if (ms.Transitions.Count > 0)
            {
                var grouped = new Dictionary<int, List<FsmDefinition<TState, TEvent, TContext>.TransitionRule>>();
                foreach (var (evt, target, guard) in ms.Transitions)
                {
                    var eIdx = eventMap[EnumFastConvert.ToInt32(evt)];
                    var tIdx = stateMap[EnumFastConvert.ToInt32(target)];
                    if (!grouped.TryGetValue(eIdx, out var list))
                    {
                        list = [];
                        grouped[eIdx] = list;
                    }
                    list.Add(new FsmDefinition<TState, TEvent, TContext>.TransitionRule(tIdx, guard, allowSelf: true));
                }
                foreach (var (eIdx, list) in grouped)
                {
                    table[eIdx] = list.ToArray();
                }
            }
            descriptors[idx].TransitionsByEvent = table;
        }

        // 5. 编译全局通配转移表
        var anyTable = new FsmDefinition<TState, TEvent, TContext>.TransitionRule[]?[eventCount];
        if (_anyTransitions.Count > 0)
        {
            var grouped = new Dictionary<int, List<FsmDefinition<TState, TEvent, TContext>.TransitionRule>>();
            foreach (var (evt, target, guard, allowSelf) in _anyTransitions)
            {
                var eIdx = eventMap[EnumFastConvert.ToInt32(evt)];
                var tIdx = stateMap[EnumFastConvert.ToInt32(target)];
                if (!grouped.TryGetValue(eIdx, out var list))
                {
                    list = [];
                    grouped[eIdx] = list;
                }
                list.Add(new FsmDefinition<TState, TEvent, TContext>.TransitionRule(tIdx, guard, allowSelf));
            }
            foreach (var (eIdx, list) in grouped)
            {
                anyTable[eIdx] = list.ToArray();
            }
        }

        var initIdx = stateMap[EnumFastConvert.ToInt32(initialState)];
        return new FsmDefinition<TState, TEvent, TContext>(descriptors, anyTable, initIdx, stateMap, eventMap, _globalObserver);
    }

    private MutableState GetOrCreateState(TState state)
    {
        var key = EnumFastConvert.ToInt32(state);
        if (!_states.TryGetValue(key, out var ms))
        {
            ms = new MutableState { State = state };
            _states[key] = ms;
        }
        return ms;
    }

    /// <summary>
    /// 单个状态的流式配置句柄。
    /// </summary>
    public readonly struct StateConfigurator
    {
        private readonly FsmBuilder<TState, TEvent, TContext> _builder;
        private readonly MutableState _state;

        internal StateConfigurator(FsmBuilder<TState, TEvent, TContext> builder, MutableState state)
        {
            _builder = builder;
            _state = state;
        }

        /// <summary>声明当前状态的 HFSM 父状态（子状态未处理的事件会自动向父状态冒泡）。</summary>
        public StateConfigurator WithParent(TState parentState)
        {
            _builder.GetOrCreateState(parentState);
            _state.HasParent = true;
            _state.ParentState = parentState;
            return this;
        }

        /// <summary>注册进入当前状态时触发的回调。</summary>
        public StateConfigurator OnEnter(StateAction<TContext> action)
        {
            _state.OnEnter = action;
            return this;
        }

        /// <summary>注册当前状态激活期间每帧触发的更新回调。</summary>
        public StateConfigurator OnUpdate(StateUpdateAction<TContext> action)
        {
            _state.OnUpdate = action;
            return this;
        }

        /// <summary>注册离开当前状态时触发的清理回调。</summary>
        public StateConfigurator OnExit(StateAction<TContext> action)
        {
            _state.OnExit = action;
            return this;
        }

        /// <summary>注册当前状态下响应指定事件向目标状态的转移规则（支持多条带守卫条件的分支规则，按注册顺序依次求值）。</summary>
        public StateConfigurator Permit(TEvent evt, TState target, TransitionGuard<TContext>? guard = null)
        {
            _builder.GetOrCreateState(target);
            _state.Transitions.Add((evt, target, guard));
            return this;
        }
    }
}

/// <summary>
/// 极轻量、热路径零堆分配的有限状态机 / 层次状态机运行实例（可嵌入 ECS 实体组件、战斗 AI 或 Orleans Grain）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>支持自动累计当前状态停留时长（<see cref="StateElapsedSeconds"/>），无需业务额外维护计时器。</item>
///   <item>内置重入队列与最大链式跳转次数保护（默认上限 16），杜绝回调内互调导致的栈溢出或无限死循环。</item>
///   <item>支持 <see cref="IsInState"/> 层次归属判定（例如处于 <c>Attack</c> 子状态时，<c>IsInState(InCombat)</c> 同样返回 <see langword="true"/>）。</item>
/// </list>
/// </remarks>
public sealed class FsmInstance<TState, TEvent, TContext>
    where TState : unmanaged, Enum
    where TEvent : unmanaged, Enum
{
    private const int MaxChainedTransitions = 16;

    private readonly FsmDefinition<TState, TEvent, TContext> _definition;
    private int _currentIndex;
    private int _previousIndex;
    private float _stateElapsedSeconds;
    private int _transitionCount;
    private bool _isStarted;
    private bool _isTransitioning;

    // 零堆分配单槽重入缓冲（支持 OnEnter/OnExit 内安全触发下一次跳转，避免递归重入破坏生命周期时序）
    private bool _hasPendingTransition;
    private int _pendingTargetIndex;
    private TEvent _pendingEvent;
    private bool _pendingHasEvent;

    /// <summary>绑定的共享不可变状态机定义表。</summary>
    public FsmDefinition<TState, TEvent, TContext> Definition => _definition;

    /// <summary>当前所处叶子状态。</summary>
    public TState CurrentState => _definition.States[_currentIndex].State;

    /// <summary>上一次切换前的状态。</summary>
    public TState PreviousState => _definition.States[_previousIndex].State;

    /// <summary>当前状态已持续停留的累计时间（秒），每次切换状态自动清零。</summary>
    public float StateElapsedSeconds => _stateElapsedSeconds;

    /// <summary>累计已完成的状态切换次数。</summary>
    public int TransitionCount => _transitionCount;

    /// <summary>指示状态机是否已调用 <see cref="Start"/> 完成初始进入。</summary>
    public bool IsStarted => _isStarted;

    /// <summary>基于共享定义表初始化状态机运行实例。</summary>
    public FsmInstance(FsmDefinition<TState, TEvent, TContext> definition)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _currentIndex = definition.InitialStateIndex;
        _previousIndex = definition.InitialStateIndex;
    }

    /// <summary>
    /// 启动状态机并按自顶向下顺序触发初始状态链（所有祖先直至初始叶子状态）的 <c>OnEnter</c> 回调。
    /// </summary>
    public void Start(ref TContext context)
    {
        if (_isStarted) return;
        _isStarted = true;
        _currentIndex = _definition.InitialStateIndex;
        _previousIndex = _currentIndex;
        _stateElapsedSeconds = 0f;

        var ancestors = _definition.States[_currentIndex].AncestorsFromRoot;
        _isTransitioning = true;
        try
        {
            for (var i = 0; i < ancestors.Length; i++)
            {
                _definition.States[ancestors[i]].OnEnter?.Invoke(ref context);
            }
        }
        finally
        {
            _isTransitioning = false;
        }

        DrainPendingTransitions(ref context);
    }

    /// <summary>
    /// 推进当前活跃状态链（自顶向下从根父状态到当前叶子状态）执行一帧 <c>OnUpdate</c> 更新，并自动累加停留时长。
    /// 若某父状态在 <c>OnUpdate</c> 中触发了状态切换，本帧立即停止执行旧子状态的过时更新。
    /// </summary>
    /// <param name="context">业务上下文引用。</param>
    /// <param name="deltaSeconds">本帧增量时间（秒）。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(ref TContext context, float deltaSeconds)
    {
        if (!_isStarted)
        {
            Start(ref context);
        }

        _stateElapsedSeconds += deltaSeconds;
        var versionBefore = _transitionCount;
        var ancestors = _definition.States[_currentIndex].AncestorsFromRoot;

        for (var i = 0; i < ancestors.Length; i++)
        {
            var update = _definition.States[ancestors[i]].OnUpdate;
            if (update is not null)
            {
                update(ref context, deltaSeconds);
                if (_transitionCount != versionBefore)
                {
                    // 状态已在当前回调中发生切换，中止旧状态链的剩余更新
                    return;
                }
            }
        }
    }

    /// <summary>
    /// 向状态机投递一个触发事件：先沿当前状态至根祖先链逐层冒泡匹配转移规则，未命中时再匹配全局 <c>PermitAny</c> 规则。
    /// </summary>
    /// <returns>成功匹配并触发（或排队）状态转移返回 <see langword="true"/>；无匹配规则或守卫条件不满足返回 <see langword="false"/>。</returns>
    public bool Fire(ref TContext context, TEvent evt)
    {
        if (!_isStarted)
        {
            Start(ref context);
        }

        var evtIdx = _definition.ResolveEventIndex(evt);
        if (evtIdx < 0) return false;

        // 1. 沿当前叶子状态 -> 父状态链向上冒泡查找匹配转移
        var curr = _currentIndex;
        while (curr >= 0)
        {
            var rules = _definition.States[curr].TransitionsByEvent[evtIdx];
            if (rules is not null)
            {
                for (var i = 0; i < rules.Length; i++)
                {
                    ref readonly var rule = ref rules[i];
                    if (rule.Guard is null || rule.Guard(ref context))
                    {
                        RequestTransition(ref context, rule.TargetStateIndex, evt, hasEvent: true);
                        return true;
                    }
                }
            }
            curr = _definition.States[curr].ParentIndex;
        }

        // 2. 回落匹配全局通配转移（PermitAny）
        var anyRules = _definition.AnyTransitionsByEvent[evtIdx];
        if (anyRules is not null)
        {
            for (var i = 0; i < anyRules.Length; i++)
            {
                ref readonly var rule = ref anyRules[i];
                if (!rule.AllowSelf && rule.TargetStateIndex == _currentIndex) continue;
                if (rule.Guard is null || rule.Guard(ref context))
                {
                    RequestTransition(ref context, rule.TargetStateIndex, evt, hasEvent: true);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 强制将状态机切换至指定目标状态（无视事件表，但仍严格按 LCA 顺序执行 <c>OnExit</c> 与 <c>OnEnter</c>）。
    /// </summary>
    /// <param name="context">业务上下文引用。</param>
    /// <param name="targetState">目标状态。</param>
    /// <param name="allowSelfTransition">目标与当前相同时是否重新触发退出与进入（默认 <see langword="false"/>）。</param>
    /// <returns>实际发生了切换返回 <see langword="true"/>。</returns>
    public bool ForceChange(ref TContext context, TState targetState, bool allowSelfTransition = false)
    {
        if (!_isStarted)
        {
            Start(ref context);
        }

        var targetIdx = _definition.ResolveStateIndex(targetState);
        if (targetIdx < 0)
        {
            throw new ArgumentException($"State '{targetState}' is not registered in this FSM definition.", nameof(targetState));
        }

        if (!allowSelfTransition && targetIdx == _currentIndex) return false;
        RequestTransition(ref context, targetIdx, default, hasEvent: false);
        return true;
    }

    /// <summary>
    /// 判断当前状态是否等于 <paramref name="state"/> 或为其 HFSM 子状态（例如处于 <c>Attack</c> 时查询 <c>InCombat</c> 返回 <see langword="true"/>）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsInState(TState state)
    {
        var targetIdx = _definition.ResolveStateIndex(state);
        if (targetIdx < 0) return false;
        if (_currentIndex == targetIdx) return true;

        var ancestors = _definition.States[_currentIndex].AncestorsFromRoot;
        for (var i = 0; i < ancestors.Length - 1; i++)
        {
            if (ancestors[i] == targetIdx) return true;
        }
        return false;
    }

    /// <summary>导出当前状态机快照，供持久化或战斗回放记录使用。</summary>
    public FsmSnapshot<TState> CaptureSnapshot() =>
        new(CurrentState, PreviousState, _stateElapsedSeconds, _transitionCount);

    /// <summary>
    /// 从持久化或回放快照静默恢复状态机内部游标（不触发 <c>OnExit</c>/<c>OnEnter</c> 副作用）。
    /// </summary>
    public void RestoreSnapshot(FsmSnapshot<TState> snapshot)
    {
        var currIdx = _definition.ResolveStateIndex(snapshot.CurrentState);
        var prevIdx = _definition.ResolveStateIndex(snapshot.PreviousState);
        if (currIdx < 0)
        {
            throw new ArgumentException($"Snapshot state '{snapshot.CurrentState}' is not registered.", nameof(snapshot));
        }

        _currentIndex = currIdx;
        _previousIndex = prevIdx >= 0 ? prevIdx : currIdx;
        _stateElapsedSeconds = snapshot.StateElapsedSeconds;
        _transitionCount = snapshot.TransitionCount;
        _isStarted = true;
        _hasPendingTransition = false;
    }

    private void RequestTransition(ref TContext context, int targetIndex, TEvent triggerEvent, bool hasEvent)
    {
        if (_isTransitioning)
        {
            // 处于 OnExit/OnEnter 重入期间：暂存为待执行跳转，待当前跳转彻底收尾后按迭代环路执行
            _hasPendingTransition = true;
            _pendingTargetIndex = targetIndex;
            _pendingEvent = triggerEvent;
            _pendingHasEvent = hasEvent;
            return;
        }

        ExecuteTransitionCore(ref context, targetIndex, triggerEvent, hasEvent);
        DrainPendingTransitions(ref context);
    }

    private void DrainPendingTransitions(ref TContext context)
    {
        var chainSteps = 0;
        while (_hasPendingTransition)
        {
            if (++chainSteps > MaxChainedTransitions)
            {
                _hasPendingTransition = false;
                throw new InvalidOperationException(
                    $"FSM exceeded maximum chained re-entrant transitions ({MaxChainedTransitions}), possible infinite state loop at '{CurrentState}'.");
            }

            _hasPendingTransition = false;
            var target = _pendingTargetIndex;
            var evt = _pendingEvent;
            var hasEvt = _pendingHasEvent;
            ExecuteTransitionCore(ref context, target, evt, hasEvt);
        }
    }

    private void ExecuteTransitionCore(ref TContext context, int targetIndex, TEvent triggerEvent, bool hasEvent)
    {
        var fromIndex = _currentIndex;
        var fromAncestors = _definition.States[fromIndex].AncestorsFromRoot;
        var toAncestors = _definition.States[targetIndex].AncestorsFromRoot;

        // 计算最近公共祖先（LCA）深度：自转移时 LCA 退回父级以保证自身退出并重新进入
        var lcaDepth = 0;
        if (fromIndex == targetIndex)
        {
            lcaDepth = fromAncestors.Length - 1;
        }
        else
        {
            var minLen = Math.Min(fromAncestors.Length, toAncestors.Length);
            while (lcaDepth < minLen && fromAncestors[lcaDepth] == toAncestors[lcaDepth])
            {
                lcaDepth++;
            }
        }

        _isTransitioning = true;
        try
        {
            // 1. 自底向上退出旧状态直到 LCA 之下
            for (var i = fromAncestors.Length - 1; i >= lcaDepth; i--)
            {
                _definition.States[fromAncestors[i]].OnExit?.Invoke(ref context);
            }

            // 2. 更新当前游标与计时
            _previousIndex = fromIndex;
            _currentIndex = targetIndex;
            _stateElapsedSeconds = 0f;
            _transitionCount++;

            // 3. 自顶向下进入新状态直到目标叶子节点
            for (var i = lcaDepth; i < toAncestors.Length; i++)
            {
                _definition.States[toAncestors[i]].OnEnter?.Invoke(ref context);
            }

            // 4. 通知全局观察者
            _definition.GlobalObserver?.Invoke(
                ref context,
                _definition.States[fromIndex].State,
                _definition.States[targetIndex].State,
                triggerEvent,
                hasEvent);
        }
        finally
        {
            _isTransitioning = false;
        }
    }
}
