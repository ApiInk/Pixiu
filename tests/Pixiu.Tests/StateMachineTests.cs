using Pixiu.Algorithms.StateMachine;
using Xunit;

namespace Pixiu.Gateway.Tests;

/// <summary>
/// 零 GC 享元有限状态机 / 层次状态机（FSM / HFSM）单元测试套件。
/// </summary>
public sealed class StateMachineTests
{
    private enum BossState : byte
    {
        Alive = 0,
        Idle = 1,
        InCombat = 2,
        Chase = 3,
        Attack = 4,
        EnrageCast = 5,
        Return = 6,
        Dead = 7,
    }

    private enum BossEvent : byte
    {
        SpotTarget = 0,
        InRange = 1,
        TrySpecial = 2,
        LeashExpired = 3,
        ReachedHome = 4,
        Died = 5,
    }

    private sealed class BossContext
    {
        public float HpRatio = 1.0f;
        public float CombatTime;
        public readonly List<string> Trace = [];
    }

    private enum SparseState
    {
        Init = 1000,
        StepA = 2000,
        StepB = 3000,
    }

    private enum SparseEvent
    {
        Next = 5001,
        Back = 5002,
    }

    [Fact]
    public void Hfsm_BossAiScenario_LcaOrder_EventBubbling_Guards_AnyTransition_AndSnapshot()
    {
        var builder = new FsmBuilder<BossState, BossEvent, BossContext>();

        builder.State(BossState.Alive)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:Alive"))
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:Alive"));

        builder.State(BossState.Idle)
            .WithParent(BossState.Alive)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:Idle"))
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:Idle"))
            .Permit(BossEvent.SpotTarget, BossState.Chase);

        builder.State(BossState.InCombat)
            .WithParent(BossState.Alive)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:InCombat"))
            .OnUpdate((ref BossContext ctx, float dt) => ctx.CombatTime += dt)
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:InCombat"))
            .Permit(BossEvent.LeashExpired, BossState.Return);

        builder.State(BossState.Chase)
            .WithParent(BossState.InCombat)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:Chase"))
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:Chase"))
            .Permit(BossEvent.InRange, BossState.Attack);

        builder.State(BossState.Attack)
            .WithParent(BossState.InCombat)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:Attack"))
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:Attack"))
            .Permit(BossEvent.TrySpecial, BossState.EnrageCast, (ref BossContext ctx) => ctx.HpRatio <= 0.3f);

        builder.State(BossState.EnrageCast)
            .WithParent(BossState.InCombat)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:EnrageCast"))
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:EnrageCast"));

        builder.State(BossState.Return)
            .WithParent(BossState.Alive)
            .OnEnter((ref BossContext ctx) => { ctx.HpRatio = 1.0f; ctx.Trace.Add("Enter:Return"); })
            .OnExit((ref BossContext ctx) => ctx.Trace.Add("Exit:Return"))
            .Permit(BossEvent.ReachedHome, BossState.Idle);

        builder.State(BossState.Dead)
            .OnEnter((ref BossContext ctx) => ctx.Trace.Add("Enter:Dead"));

        builder.PermitAny(BossEvent.Died, BossState.Dead);

        var def = builder.Build(BossState.Idle);
        var fsm = def.CreateInstance();
        var ctx = new BossContext();

        // 1. 启动：按根到叶进入 Alive -> Idle
        fsm.Start(ref ctx);
        Assert.Equal(["Enter:Alive", "Enter:Idle"], ctx.Trace);
        Assert.True(fsm.IsInState(BossState.Idle));
        Assert.True(fsm.IsInState(BossState.Alive));
        Assert.False(fsm.IsInState(BossState.InCombat));

        // 2. Idle -> Chase：共同祖先 Alive 保持激活，仅退出 Idle，进入 InCombat -> Chase
        ctx.Trace.Clear();
        Assert.True(fsm.Fire(ref ctx, BossEvent.SpotTarget));
        Assert.Equal(["Exit:Idle", "Enter:InCombat", "Enter:Chase"], ctx.Trace);
        Assert.True(fsm.IsInState(BossState.InCombat));
        Assert.True(fsm.IsInState(BossState.Alive));

        // 3. 父状态 InCombat.OnUpdate 随帧执行并累计停留时间
        fsm.Update(ref ctx, 0.25f);
        fsm.Update(ref ctx, 0.25f);
        Assert.InRange(ctx.CombatTime, 0.499f, 0.501f);
        Assert.InRange(fsm.StateElapsedSeconds, 0.499f, 0.501f);

        // 4. Chase -> Attack：同属 InCombat，仅退出 Chase、进入 Attack（InCombat 不重复进出）
        ctx.Trace.Clear();
        Assert.True(fsm.Fire(ref ctx, BossEvent.InRange));
        Assert.Equal(["Exit:Chase", "Enter:Attack"], ctx.Trace);
        Assert.Equal(0f, fsm.StateElapsedSeconds);

        // 5. 守卫条件：血量 80% 无法触发狂暴大招；血量降至 25% 后放行
        ctx.HpRatio = 0.8f;
        Assert.False(fsm.Fire(ref ctx, BossEvent.TrySpecial));
        Assert.Equal(BossState.Attack, fsm.CurrentState);

        ctx.HpRatio = 0.25f;
        Assert.True(fsm.Fire(ref ctx, BossEvent.TrySpecial));
        Assert.Equal(BossState.EnrageCast, fsm.CurrentState);

        // 6. 事件冒泡：EnrageCast 未注册 LeashExpired，自动冒泡给父状态 InCombat -> Return
        ctx.Trace.Clear();
        Assert.True(fsm.Fire(ref ctx, BossEvent.LeashExpired));
        Assert.Equal(["Exit:EnrageCast", "Exit:InCombat", "Enter:Return"], ctx.Trace);
        Assert.Equal(1.0f, ctx.HpRatio);

        // 7. 快照导出与静默恢复（不触发 OnEnter/OnExit）
        fsm.Update(ref ctx, 1.5f);
        var snap = fsm.CaptureSnapshot();
        var restored = def.CreateInstance();
        var dummyCtx = new BossContext();
        restored.RestoreSnapshot(snap);
        Assert.Equal(BossState.Return, restored.CurrentState);
        Assert.Equal(BossState.EnrageCast, restored.PreviousState);
        Assert.InRange(restored.StateElapsedSeconds, 1.49f, 1.51f);
        Assert.Empty(dummyCtx.Trace);

        // 8. 全局 PermitAny：任意状态收到 Died 退出 Return -> Alive，进入 Dead；重复发 Died 不自转移
        ctx.Trace.Clear();
        Assert.True(fsm.Fire(ref ctx, BossEvent.Died));
        Assert.Equal(["Exit:Return", "Exit:Alive", "Enter:Dead"], ctx.Trace);
        Assert.False(fsm.Fire(ref ctx, BossEvent.Died));
    }

    [Fact]
    public void Fsm_ReentrancyQueueing_InfiniteLoopGuard_CycleDetection_AndSparseEnums()
    {
        // 1. 稀疏大枚举 + OnEnter 内重入跳转有序迭代执行（绝不破坏生命周期先后顺序）
        FsmInstance<SparseState, SparseEvent, List<string>>? fsmRef = null;
        var builder = new FsmBuilder<SparseState, SparseEvent, List<string>>();

        builder.State(SparseState.Init)
            .OnEnter((ref List<string> log) => log.Add("Init:Enter"))
            .OnExit((ref List<string> log) => log.Add("Init:Exit"))
            .Permit(SparseEvent.Next, SparseState.StepA);

        builder.State(SparseState.StepA)
            .OnEnter((ref List<string> log) =>
            {
                log.Add("StepA:Enter:Start");
                fsmRef!.Fire(ref log, SparseEvent.Next); // 重入触发跳向 StepB
                log.Add("StepA:Enter:End");
            })
            .OnExit((ref List<string> log) => log.Add("StepA:Exit"))
            .Permit(SparseEvent.Next, SparseState.StepB);

        builder.State(SparseState.StepB)
            .OnEnter((ref List<string> log) => log.Add("StepB:Enter"));

        var def = builder.Build(SparseState.Init);
        fsmRef = def.CreateInstance();
        var log = new List<string>();
        fsmRef.Start(ref log);
        log.Clear();

        Assert.True(fsmRef.Fire(ref log, SparseEvent.Next));
        Assert.Equal(SparseState.StepB, fsmRef.CurrentState);
        // StepA:Enter 完整结束后才执行 StepA:Exit -> StepB:Enter
        Assert.Equal(["Init:Exit", "StepA:Enter:Start", "StepA:Enter:End", "StepA:Exit", "StepB:Enter"], log);

        // 2. 无限乒乓死循环守卫（抛出明确异常而非 StackOverflowException）
        FsmInstance<SparseState, SparseEvent, int>? loopFsm = null;
        var loopBuilder = new FsmBuilder<SparseState, SparseEvent, int>();
        loopBuilder.State(SparseState.StepA)
            .OnEnter((ref int c) => { c++; loopFsm!.Fire(ref c, SparseEvent.Next); })
            .Permit(SparseEvent.Next, SparseState.StepB);
        loopBuilder.State(SparseState.StepB)
            .OnEnter((ref int c) => { c++; loopFsm!.Fire(ref c, SparseEvent.Back); })
            .Permit(SparseEvent.Back, SparseState.StepA);

        var loopDef = loopBuilder.Build(SparseState.StepA);
        loopFsm = loopDef.CreateInstance();
        var counter = 0;
        Assert.Throws<InvalidOperationException>(() => loopFsm.Start(ref counter));

        // 3. 构建期循环父链检测
        var cyclicBuilder = new FsmBuilder<BossState, BossEvent, int>();
        cyclicBuilder.State(BossState.Chase).WithParent(BossState.Attack);
        cyclicBuilder.State(BossState.Attack).WithParent(BossState.Chase);
        Assert.Throws<InvalidOperationException>(() => cyclicBuilder.Build(BossState.Chase));
    }
}
