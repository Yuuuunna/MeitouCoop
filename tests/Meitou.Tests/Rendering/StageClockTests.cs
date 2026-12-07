using Meitou.Game.Rendering.Profiling;

namespace Meitou.Tests.Rendering;

[Collection("StageClock")]
public class StageClockTests
{
    /// <summary>
    /// Waiting for background tick-ahead work after the world pass finishes laps onto <see cref="StageClock.Sim"/> rather than leaking into
    /// <see cref="StageClock.UiWorldEnd"/> or <see cref="StageClock.Ui"/>.
    /// </summary>
    [Fact]
    public void Tick_ahead_wait_laps_onto_sim_instead_of_ui()
    {
        StageClock.Start();
        try
        {
            StageClock.Lap(StageClock.Post, gpuTimestamp: false);
            Thread.Sleep(30);
            StageClock.Lap(StageClock.Sim, "tick-ahead wait", gpuTimestamp: false);
            StageClock.UiPart(StageClock.UiWorldEnd);
            StageClock.BeginSubmission();
            StageClock.EndFrame();

            Assert.True(StageClock.Ms[StageClock.Sim] >= 20, $"Expected Sim >= 20 ms, got {StageClock.Ms[StageClock.Sim]:F2}");
            Assert.True(StageClock.UiPartMs[StageClock.UiWorldEnd] < StageClock.Ms[StageClock.Sim] / 2,
                $"UiWorldEnd absorbed wait: {StageClock.UiPartMs[StageClock.UiWorldEnd]:F2} ms");
            Assert.True(StageClock.Ms[StageClock.Ui] < StageClock.Ms[StageClock.Sim] / 2,
                $"Ui absorbed wait: {StageClock.Ms[StageClock.Ui]:F2} ms");
        }
        finally
        {
            StageClock.Active = false;
        }
    }
}
