using Moq;
using ShimmerChatBuiltin.SubAgent.Sessions;
using ShimmerChatLib.Interface;

namespace ShimmerChatBuiltin.Tests.SubAgent;

/// <summary>
/// 运行监视登记表：阶段推进、心跳 / 停滞判定、终态保留与「漏写终态」的显式暴露。
/// <para>
/// 这是纯内存状态（不落盘），因此测试只按 RunId 断言自己的条目——
/// 其它测试可能同时在登记运行，不能假设登记表是空的。
/// </para>
/// </summary>
public class SubAgentActivityRegistryTests
{
    private static SubAgentActivitySnapshot Single(
        Guid runId, DateTime? now = null)
        => SubAgentActivityRegistry.Snapshot(now ?? DateTime.Now).Single(a => a.RunId == runId);

    private static bool Exists(Guid runId, DateTime? now = null)
        => SubAgentActivityRegistry.Snapshot(now ?? DateTime.Now).Any(a => a.RunId == runId);

    [Fact]
    public void Run_ReportsPhaseRoundToolsPreviewAndMessageCount()
    {
        using var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "researcher", "课题调研", Guid.NewGuid(), messageCount: 3);

        var snapshot = Single(run.RunId);
        snapshot.Phase.Should().Be(SubAgentActivityPhase.Preparing);
        snapshot.Round.Should().Be(0);
        snapshot.MessageCount.Should().Be(3);
        snapshot.SessionId.Should().NotBeNull();
        snapshot.FinishedAt.Should().BeNull();

        run.BeginRound();
        Single(run.RunId).Round.Should().Be(1);
        Single(run.RunId).Phase.Should().Be(SubAgentActivityPhase.WaitingForModel);

        run.ObserveStream("正在整理资料\n第二行不该进入预览");
        var streaming = Single(run.RunId);
        streaming.Phase.Should().Be(SubAgentActivityPhase.Streaming);
        streaming.Preview.Should().Be("正在整理资料");

        run.BeginToolCalls(["web_search", "fetch_page"]);
        var tools = Single(run.RunId);
        tools.Phase.Should().Be(SubAgentActivityPhase.ToolCalls);
        tools.PendingTools.Should().Equal("web_search", "fetch_page");

        run.MessageAppended();
        Single(run.RunId).MessageCount.Should().Be(4);

        run.RoundCompleted();
        Single(run.RunId).Phase.Should().Be(SubAgentActivityPhase.WaitingForModel);
        Single(run.RunId).PendingTools.Should().BeEmpty();

        run.Complete();
        var completed = Single(run.RunId);
        completed.Phase.Should().Be(SubAgentActivityPhase.Completed);
        completed.IsTerminal.Should().BeTrue();
        completed.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public void TerminalState_IgnoresFurtherProgress()
    {
        using var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "writer", "写稿", null, messageCount: 0);

        run.Fail("LOOP_FAILED");
        run.BeginRound();
        run.ObserveStream("late text");

        var snapshot = Single(run.RunId);
        snapshot.Phase.Should().Be(SubAgentActivityPhase.Failed);
        snapshot.ErrorCode.Should().Be("LOOP_FAILED");
        snapshot.Round.Should().Be(0);
        snapshot.Preview.Should().BeNull();
    }

    [Fact]
    public void Suspend_IsTerminalButDistinguishesWaitingFromFailure()
    {
        using var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "interviewer", "等待回答", Guid.NewGuid(), messageCount: 2);

        run.Suspend();

        var snapshot = Single(run.RunId);
        snapshot.Phase.Should().Be(SubAgentActivityPhase.WaitingForInput);
        snapshot.IsTerminal.Should().BeTrue();
        snapshot.ErrorCode.Should().BeNull();
    }

    [Fact]
    public void FinishedRun_IsKeptBrieflyThenEvicted()
    {
        var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "researcher", "收尾", Guid.NewGuid(), messageCount: 0);

        run.Complete();

        // 保留期内仍然可见：面板据此展示「刚刚完成」而不必翻列表。
        Exists(run.RunId).Should().BeTrue();

        var later = DateTime.Now + SubAgentActivityRegistry.TerminalRetention + TimeSpan.FromSeconds(1);
        Exists(run.RunId, later).Should().BeFalse();
    }

    [Fact]
    public void Stale_IsDerivedFromHeartbeatAgeNotFromPhase()
    {
        using var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "researcher", "长任务", Guid.NewGuid(), messageCount: 0);

        run.BeginRound();
        var snapshot = Single(run.RunId);

        snapshot.IsStale(DateTime.Now).Should().BeFalse();
        snapshot.IsStale(DateTime.Now + SubAgentActivityRegistry.StaleAfter + TimeSpan.FromSeconds(1))
            .Should().BeTrue();

        // 结束的运行不再「停滞」：它已经明确结束了
        run.Complete();
        Single(run.RunId).IsStale(DateTime.Now + TimeSpan.FromMinutes(5)).Should().BeFalse();
    }

    [Fact]
    public void Dispose_WithoutTerminal_MarksAbandonedAndLogs()
    {
        var debug = new Mock<IDebugOutputService>();
        var run = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "researcher", "漏写终态", Guid.NewGuid(), messageCount: 0, debug.Object);

        run.BeginRound();
        run.Dispose();

        var snapshot = Single(run.RunId);
        snapshot.Phase.Should().Be(SubAgentActivityPhase.Abandoned);
        snapshot.IsTerminal.Should().BeTrue();
        snapshot.ErrorCode.Should().Be("SUBAGENT_ACTIVITY_ABANDONED");

        // 漏写终态是控制流缺陷：必须留下排障痕迹，不能只在界面上表现成「已取消」
        debug.Verify(d => d.Write("SubAgentActivity", "Lifecycle", It.Is<string>(s => s.Contains("abandoned"))),
            Times.Once);
    }

    [Fact]
    public void Snapshot_ListsActiveRunsBeforeFinishedOnes()
    {
        var active = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "active", "运行中", Guid.NewGuid(), messageCount: 0);
        var finished = SubAgentActivityRegistry.Begin(
            Guid.NewGuid(), "finished", "已结束", Guid.NewGuid(), messageCount: 0);
        finished.Complete();

        try
        {
            var snapshot = SubAgentActivityRegistry.Snapshot(DateTime.Now);
            var activeIndex = snapshot.ToList().FindIndex(a => a.RunId == active.RunId);
            var finishedIndex = snapshot.ToList().FindIndex(a => a.RunId == finished.RunId);

            activeIndex.Should().BeGreaterOrEqualTo(0);
            finishedIndex.Should().BeGreaterOrEqualTo(0);
            activeIndex.Should().BeLessThan(finishedIndex);
        }
        finally
        {
            active.Dispose();
        }
    }
}
