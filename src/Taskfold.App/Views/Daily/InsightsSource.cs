using System;
using System.Linq;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// The one way the app reads Insights, Momentum and the celebrations: from the recorded activity (the Mac's ledger fold), never from
/// the current task rows. On a signed-in account the ledger is the server's (read by the host after each sync); in the on-device
/// workspace it is the per-device history the host appends on every task write.
/// </summary>
public static class InsightsSource
{
    public static InsightsReading Read(AppHost host, MomentumGoals goals, DateTimeOffset now)
        => InsightsReading.FromActivity(host.UserId, host.Rows(TaskActivity.Table), host.Rows(TaskActivity.EpochTable), goals,
            host.Rows("projects").Select(p => p.Id()).ToList(), now);
}
