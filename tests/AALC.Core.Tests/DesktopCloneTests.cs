using AALC.Platform.Windows.DesktopClone;
using AALC.Runtime.Mail;
using AALC.Vision;
using DesktopClone;
using Xunit;

namespace AALC.Core.Tests;

public sealed class FramePreviewTests
{
    [Fact]
    public void PreviewFitsTheMessageLimitAndDecodes()
    {
        var pixels = new byte[1280 * 720 * 4];
        new Random(7).NextBytes(pixels);
        var frame = new PixelFrame(new(9, 1280, 720, 0, 0), pixels);
        var encoded = FramePreview.Encode(frame, 2_000_000)!;
        var decoded = FramePreview.Decode(9, encoded);
        Assert.Equal(800, decoded.Identity.Width);
        Assert.Equal(450, decoded.Identity.Height);
        Assert.Null(FramePreview.Encode(frame, 10));
    }
}

public sealed class LimbusCloneTests
{
    [Fact]
    public void RunResultSurvivesTheCloneBoundary()
    {
        var result = new RunResult(RunOutcome.Completed, "完成", 42, 1234.5);
        Assert.Equal(CloneRunOutcome.Completed, LimbusClone.ToClone(result).Outcome);
        Assert.Equal(result, LimbusClone.FromClone(LimbusClone.ToClone(result)));
    }

    [Fact]
    public void ControllerResultsWithoutPayloadKeepOutcomeAndReason() =>
        Assert.Equal(new RunResult(RunOutcome.Cancelled, "桌面分身已注销", 0, 0), LimbusClone.FromClone(new(CloneRunOutcome.Cancelled, "桌面分身已注销")));

    [Fact]
    public void EventsRoundTripAndLongDetailIsTruncated()
    {
        var item = new RunEvent("run", 7, "daily", "home", "click", null, 12, new string('x', 20_000));
        var received = new List<RunEvent>();
        var observer = new LimbusCloneObserver(received.Add, (_, _) => { }, _ => { }, _ => { });
        observer.OnEvent(LimbusClone.EncodeEvent(item));
        observer.OnEvent("not json");
        var only = Assert.Single(received);
        Assert.Equal(item with { Detail = null }, only with { Detail = null });
        Assert.True(only.Detail!.Length <= 8 * 1024 + 1);
    }

    [Fact]
    public void MirrorQueueMessagesReachTheHandler()
    {
        string? path = null;
        var observer = new LimbusCloneObserver(_ => { }, (_, _) => { }, value => path = value, _ => { });
        observer.OnMessage(LimbusClone.MirrorQueueMessage, @"D:\queue.json");
        observer.OnMessage("unknown", "ignored");
        Assert.Equal(@"D:\queue.json", path);
    }
}
